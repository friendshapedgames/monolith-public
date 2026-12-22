using FriendShapedMultiplayer.Messages;
using FriendShapedMultiplayer.Transport;

namespace FriendShapedMultiplayer.Session;

public enum SessionState
{
    Idle,
    Hosting,

    /// <summary>
    ///     Connecting to the host, or connected and waiting for its welcome.
    /// </summary>
    Joining,
    Joined
}

public sealed record SessionOptions
{
    /// <summary>
    ///     Bump when messages change incompatibly. A client with a different number is turned away.
    /// </summary>
    public int ProtocolVersion { get; init; } = 1;

    /// <summary>
    ///     Usually the game's version string. A client with a different build is turned away; empty skips the check.
    /// </summary>
    public string BuildId { get; init; } = string.Empty;

    /// <summary>
    ///     How long a connected client has to complete the handshake.
    /// </summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     After telling a client it's being removed, how long the host waits for it to leave on its own before
    ///     disconnecting it.
    /// </summary>
    public TimeSpan RemovalGracePeriod { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     Each client may post at most this many chat messages per <see cref="ChatRateWindow" />; extras are dropped.
    /// </summary>
    public int ChatRateLimit { get; init; } = 5;

    public TimeSpan ChatRateWindow { get; init; } = TimeSpan.FromSeconds(5);
}

/// <param name="From">Who posted it.</param>
/// <param name="DisplayName">Their name when it arrived.</param>
/// <param name="Text">The message.</param>
public readonly record struct ChatLine(PeerId From, string DisplayName, string Text);

public delegate void SessionLeftHandler(DisconnectReason reason, string? message);

public delegate void RosterEntryHandler(RosterEntry entry);

public delegate void PeerLeftHandler(RosterEntry entry, DisconnectReason reason);

public delegate void ChatHandler(ChatLine line);

/// <summary>
///     A multiplayer session on top of a transport: handshake, roster, pings and the shared clock, chat, and the host's
///     admin tools (kick, ban, mute).
/// </summary>
/// <remarks>
///     <para>
///         Call <see cref="Poll" /> once per frame. Every event is raised from inside it, on the calling thread.
///     </para>
///     <para>
///         Game messages go through <see cref="Messages" /> (to register handlers) and <see cref="Send{T}" /> /
///         <see cref="SendToAll{T}" />, which only reach players who have finished joining. Until a client is
///         welcomed, the host ignores everything it sends except its hello.
///     </para>
/// </remarks>
public sealed class NetSession : IDisposable
{
    public const int MaxDisplayNameLength = 32;
    public const int MaxChatLength = 500;
    public const int MaxEndMessageLength = 200;

    private const int ClockSampleCount = 8;

    private readonly Queue<(double Rtt, double Offset)> _clockSamples = new();
    private readonly List<IDisposable> _subscriptions = new();
    private readonly LocalIdentity _identity;
    private readonly HashSet<PlatformUserId> _muted = new();
    private readonly SessionOptions _options;

    // Host: every connection, joined or not. Client: just the host.
    private readonly Dictionary<PeerId, PeerRecord> _peers = new();
    private readonly Dictionary<PeerId, RosterEntry> _roster = new();
    private readonly TimeProvider _time;
    private readonly ITransport _transport;
    private readonly long _createdAt;

    private double _clockOffset;
    private (DisconnectReason Reason, string? Message)? _pendingLeft;
    private (DisconnectReason Reason, string? Message)? _endedByHost;
    private double _hostStartedAt;

    /// <param name="transport">Carries the traffic. The session owns it from here on and disposes it.</param>
    /// <param name="identity">Who the local player is.</param>
    /// <param name="options">Versions, timeouts and limits.</param>
    /// <param name="bans">Where the host keeps bans; in-memory if null.</param>
    /// <param name="time">The clock to use; the system clock if null.</param>
    public NetSession(ITransport transport, LocalIdentity identity, SessionOptions? options = null,
        IBanStore? bans = null, TimeProvider? time = null)
    {
        _transport = transport;
        _identity = identity;
        _options = options ?? new SessionOptions();
        _time = time ?? TimeProvider.System;
        _createdAt = _time.GetTimestamp();
        Bans = bans ?? new InMemoryBanStore();

        Messages = new MessageHub(transport) { Gate = AllowMessage };
        _transport.PeerConnected += OnPeerConnected;
        _transport.PeerDisconnected += OnPeerDisconnected;

        _subscriptions.Add(Messages.On<HelloMessage>(OnHello));
        _subscriptions.Add(Messages.On<WelcomeMessage>(OnWelcome));
        _subscriptions.Add(Messages.On<SessionEndedMessage>(OnSessionEnded));
        _subscriptions.Add(Messages.On<PeerJoinedMessage>(OnPeerJoinedMessage));
        _subscriptions.Add(Messages.On<PeerLeftMessage>(OnPeerLeftMessage));
        _subscriptions.Add(Messages.On<PingMessage>(OnPing));
        _subscriptions.Add(Messages.On<PongMessage>(OnPong));
        _subscriptions.Add(Messages.On<ChatRequestMessage>(OnChatRequest));
        _subscriptions.Add(Messages.On<ChatBroadcastMessage>(OnChatBroadcast));
    }

    public SessionState State { get; private set; } = SessionState.Idle;

    public bool IsHost => State == SessionState.Hosting;

    /// <summary>
    ///     Our id in the session: <see cref="PeerId.Host" /> when hosting, the host's choice once joined, else null.
    /// </summary>
    public PeerId? LocalPeer { get; private set; }

    /// <summary>
    ///     Everyone who has joined, host included, ordered by id.
    /// </summary>
    public IReadOnlyList<RosterEntry> Roster => _roster.Values.OrderBy(e => e.Peer).ToList();

    public MessageHub Messages { get; }

    public IBanStore Bans { get; }

    /// <summary>
    ///     Seconds on the host's clock, counted from when it started hosting. Clients estimate it from pings, so it
    ///     agrees across machines to within a few milliseconds. Use it to timestamp anything that needs ordering
    ///     across machines.
    /// </summary>
    public double Time => IsHost ? LocalSeconds - _hostStartedAt : LocalSeconds + _clockOffset;

    private double LocalSeconds => _time.GetElapsedTime(_createdAt).TotalSeconds;

    /// <summary>
    ///     Ends the session without raising <see cref="Left" />, and disposes the transport (the session owns it).
    /// </summary>
    public void Dispose()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _transport.PeerConnected -= OnPeerConnected;
        _transport.PeerDisconnected -= OnPeerDisconnected;
        Messages.Dispose();
        _transport.Dispose();
        ResetToIdle();
    }

    /// <summary>
    ///     The local session finished joining: hosting started, or the host welcomed us.
    /// </summary>
    public event Action? Joined;

    /// <summary>
    ///     The local session ended. <paramref name="message" /> is the host's explanation, if it gave one.
    /// </summary>
    public event SessionLeftHandler? Left;

    public event RosterEntryHandler? PeerJoined;
    public event PeerLeftHandler? PeerLeft;
    public event ChatHandler? ChatReceived;

    /// <summary>
    ///     Starts hosting. The transport may throw if it can't listen (for example, the port is taken).
    /// </summary>
    public void Host(HostOptions options)
    {
        RequireIdle();
        _transport.StartHost(options);
        State = SessionState.Hosting;
        LocalPeer = PeerId.Host;
        _hostStartedAt = LocalSeconds;
        _roster[PeerId.Host] = new RosterEntry
        {
            Peer = PeerId.Host, User = _identity.User, DisplayName = CleanName(_identity.DisplayName)
        };
        Joined?.Invoke();
    }

    public void Join(ConnectTarget target)
    {
        RequireIdle();
        _endedByHost = null;
        _clockSamples.Clear();
        State = SessionState.Joining;
        _transport.Connect(target);
    }

    /// <summary>
    ///     Leaves the session; hosting ends it for everyone. <see cref="Left" /> follows on the next <see cref="Poll" />.
    /// </summary>
    public void Leave()
    {
        if (State == SessionState.Idle)
        {
            return;
        }

        if (IsHost)
        {
            _transport.Shutdown();
            ResetToIdle();
            _pendingLeft = (DisconnectReason.Requested, null);
            return;
        }

        // Left is raised when the transport reports the disconnect
        _transport.Disconnect(PeerId.Host, DisconnectReason.Requested);
    }

    public void Poll()
    {
        if (_pendingLeft is { } pendingLeft)
        {
            _pendingLeft = null;
            Left?.Invoke(pendingLeft.Reason, pendingLeft.Message);
        }

        _transport.Poll();

        var now = LocalSeconds;
        foreach (var (peer, record) in _peers.ToList())
        {
            if (record.RemoveAt is { } removeAt && now >= removeAt)
            {
                record.RemoveAt = null;
                _transport.Disconnect(peer, record.RemovalReason);
            }

            if (IsHost && record.Entry == null && !record.IsBeingRemoved &&
                now - record.ConnectedAt > _options.HandshakeTimeout.TotalSeconds)
            {
                RemovePeer(peer, DisconnectReason.HandshakeTimeout, string.Empty);
            }

            // A client's only record is the host's, created once the transport connects
            if (State == SessionState.Joining && now - record.ConnectedAt > _options.HandshakeTimeout.TotalSeconds)
            {
                _endedByHost = (DisconnectReason.HandshakeTimeout, null);
                _transport.Disconnect(PeerId.Host, DisconnectReason.HandshakeTimeout);
            }

            var canPing = IsHost ? record.Entry != null && !record.IsBeingRemoved : State == SessionState.Joined;
            if (canPing && now >= record.NextPingAt)
            {
                record.NextPingAt = now + _options.PingInterval.TotalSeconds;
                Messages.Send(peer, new PingMessage { SentAt = now });
            }
        }
    }

    public RosterEntry? GetRosterEntry(PeerId peer)
    {
        return _roster.TryGetValue(peer, out var entry) ? entry : null;
    }

    /// <summary>
    ///     Smoothed round trip time to <paramref name="peer" />, or null before the first ping comes back. Clients only
    ///     know their own time to the host.
    /// </summary>
    public TimeSpan? GetRoundTripTime(PeerId peer)
    {
        return _peers.TryGetValue(peer, out var record) && record.RoundTripTime is { } rtt
            ? TimeSpan.FromSeconds(rtt)
            : null;
    }

    /// <summary>
    ///     Sends a game message to one player who has joined.
    /// </summary>
    /// <returns>False if they haven't joined (or have left).</returns>
    /// <param name="to">Recipient.</param>
    /// <param name="message">The message to send.</param>
    public bool Send<T>(PeerId to, in T message) where T : INetMessage<T>
    {
        return IsJoinedConnection(to) && Messages.Send(to, message);
    }

    /// <summary>
    ///     Sends a game message to every connected player who has joined: all clients when hosting, the host when a
    ///     client.
    /// </summary>
    /// <param name="message">The message to send.</param>
    /// <param name="except">A player to skip, usually the one whose request this message answers.</param>
    /// <returns>How many players it was sent to.</returns>
    public int SendToAll<T>(in T message, PeerId? except = null) where T : INetMessage<T>
    {
        var sent = 0;
        foreach (var peer in _peers.Keys)
        {
            if (peer != except && IsJoinedConnection(peer) && Messages.Send(peer, message))
            {
                sent++;
            }
        }

        return sent;
    }

    /// <summary>
    ///     Posts a chat message. Clients ask the host, which may drop it (muted, or sending too fast).
    /// </summary>
    public void SendChat(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (text.Length > MaxChatLength)
        {
            text = text[..MaxChatLength];
        }

        if (IsHost)
        {
            PostChat(PeerId.Host, text);
        }
        else if (State == SessionState.Joined)
        {
            Messages.Send(PeerId.Host, new ChatRequestMessage { Text = text });
        }
    }

    /// <summary>
    ///     Host only: removes a player. They can rejoin.
    /// </summary>
    /// <param name="peer">Who to remove.</param>
    /// <param name="message">Shown to them, possibly empty.</param>
    public void Kick(PeerId peer, string message = "")
    {
        RequireHost();
        if (!peer.IsHost && _roster.ContainsKey(peer))
        {
            RemovePeer(peer, DisconnectReason.Kicked, message);
        }
    }

    /// <summary>
    ///     Host only: removes a player and bans their platform identity.
    /// </summary>
    /// <param name="peer">Who to ban.</param>
    /// <param name="message">Shown to them and kept with the ban, possibly empty.</param>
    public void Ban(PeerId peer, string message = "")
    {
        RequireHost();
        if (peer.IsHost || !_roster.TryGetValue(peer, out var entry))
        {
            return;
        }

        Bans.Add(new BanEntry(entry.User, entry.DisplayName, message, _time.GetUtcNow()));
        RemovePeer(peer, DisconnectReason.Banned, message);
    }

    /// <summary>
    ///     Host only: drops this player's chat messages instead of passing them on. Lasts until the host leaves, even
    ///     if the player rejoins.
    /// </summary>
    /// <param name="peer">Who to mute or unmute.</param>
    /// <param name="muted">True to mute, false to unmute.</param>
    public void SetMuted(PeerId peer, bool muted)
    {
        RequireHost();
        if (peer.IsHost || !_roster.TryGetValue(peer, out var entry))
        {
            return;
        }

        if (muted)
        {
            _muted.Add(entry.User);
        }
        else
        {
            _muted.Remove(entry.User);
        }
    }

    public bool IsMuted(PeerId peer)
    {
        return _roster.TryGetValue(peer, out var entry) && _muted.Contains(entry.User);
    }

    private bool AllowMessage(PeerId sender, ushort messageId)
    {
        if (!IsHost)
        {
            // A client is only ever connected to the host
            return true;
        }

        if (!_peers.TryGetValue(sender, out var record) || record.IsBeingRemoved)
        {
            return false;
        }

        return record.Entry != null ? messageId != HelloMessage.MessageId : messageId == HelloMessage.MessageId;
    }

    private bool IsJoinedConnection(PeerId peer)
    {
        if (!_peers.TryGetValue(peer, out var record) || record.IsBeingRemoved)
        {
            return false;
        }

        return IsHost ? record.Entry != null : State == SessionState.Joined;
    }

    private void OnPeerConnected(PeerId peer)
    {
        if (IsHost)
        {
            // Waits here until its hello arrives (or the handshake times out)
            _peers[peer] = new PeerRecord { ConnectedAt = LocalSeconds };
            return;
        }

        if (State == SessionState.Joining && peer.IsHost)
        {
            _peers[peer] = new PeerRecord { ConnectedAt = LocalSeconds };
            Messages.Send(PeerId.Host, new HelloMessage
            {
                ProtocolVersion = _options.ProtocolVersion,
                BuildId = _options.BuildId,
                User = _identity.User,
                DisplayName = CleanName(_identity.DisplayName)
            });
        }
    }

    private void OnPeerDisconnected(PeerId peer, DisconnectReason reason)
    {
        if (IsHost)
        {
            if (!_peers.Remove(peer, out var record))
            {
                return;
            }

            // Removals by the host have already been announced
            if (!record.IsBeingRemoved && _roster.Remove(peer, out var entry))
            {
                SendToAll(new PeerLeftMessage { Peer = peer, Reason = reason });
                PeerLeft?.Invoke(entry, reason);
            }

            return;
        }

        if (!peer.IsHost || State == SessionState.Idle)
        {
            return;
        }

        // Our own Disconnect reports "Requested"; prefer what the host told us first, if it told us anything
        var ended = _endedByHost ?? (reason, null);
        ResetToIdle();
        Left?.Invoke(ended.Reason, ended.Message);
    }

    private void OnHello(PeerId sender, in HelloMessage hello)
    {
        if (!IsHost || !_peers.TryGetValue(sender, out var record) || record.Entry != null)
        {
            return;
        }

        if (hello.ProtocolVersion != _options.ProtocolVersion ||
            (_options.BuildId.Length > 0 && hello.BuildId != _options.BuildId))
        {
            RemovePeer(sender, DisconnectReason.VersionMismatch,
                $"The host is running build {_options.BuildId} (protocol {_options.ProtocolVersion})");
            return;
        }

        var user = hello.User;
        if (_transport.GetVerifiedUser(sender) is { } verified && verified != user)
        {
            RemovePeer(sender, DisconnectReason.IdentityMismatch, string.Empty);
            return;
        }

        if (Bans.IsBanned(user))
        {
            var ban = Bans.Entries.FirstOrDefault(b => b.User == user);
            RemovePeer(sender, DisconnectReason.Banned, ban?.Reason ?? string.Empty);
            return;
        }

        if (_roster.Values.Any(e => e.User == user))
        {
            RemovePeer(sender, DisconnectReason.DuplicateUser, string.Empty);
            return;
        }

        var entry = new RosterEntry { Peer = sender, User = hello.User, DisplayName = UniqueName(hello.DisplayName) };
        record.Entry = entry;
        _roster[sender] = entry;

        Messages.Send(sender, new WelcomeMessage { YourPeer = sender, Roster = Roster.ToList(), HostTime = Time });
        SendToAll(new PeerJoinedMessage { Entry = entry }, sender);
        PeerJoined?.Invoke(entry);
    }

    private void OnWelcome(PeerId sender, in WelcomeMessage welcome)
    {
        if (State != SessionState.Joining)
        {
            return;
        }

        LocalPeer = welcome.YourPeer;
        _roster.Clear();
        foreach (var entry in welcome.Roster)
        {
            _roster[entry.Peer] = entry;
        }

        // Rough until the first pong refines it: assumes the welcome took no time to arrive
        _clockOffset = welcome.HostTime - LocalSeconds;
        State = SessionState.Joined;
        Joined?.Invoke();
    }

    private void OnSessionEnded(PeerId sender, in SessionEndedMessage ended)
    {
        if (IsHost || State == SessionState.Idle)
        {
            return;
        }

        // Leave right away rather than waiting for the host to cut us off
        _endedByHost = (ended.Reason, ended.Message.Length > 0 ? ended.Message : null);
        _transport.Disconnect(PeerId.Host, ended.Reason);
    }

    private void OnPeerJoinedMessage(PeerId sender, in PeerJoinedMessage joined)
    {
        if (State != SessionState.Joined)
        {
            return;
        }

        _roster[joined.Entry.Peer] = joined.Entry;
        PeerJoined?.Invoke(joined.Entry);
    }

    private void OnPeerLeftMessage(PeerId sender, in PeerLeftMessage left)
    {
        if (State == SessionState.Joined && _roster.Remove(left.Peer, out var entry))
        {
            PeerLeft?.Invoke(entry, left.Reason);
        }
    }

    private void OnPing(PeerId sender, in PingMessage ping)
    {
        Messages.Send(sender, new PongMessage { EchoSentAt = ping.SentAt, ResponderTime = Time });
    }

    private void OnPong(PeerId sender, in PongMessage pong)
    {
        if (!_peers.TryGetValue(sender, out var record))
        {
            return;
        }

        var now = LocalSeconds;
        var rtt = now - pong.EchoSentAt;
        if (rtt < 0)
        {
            return;
        }

        record.RoundTripTime = record.RoundTripTime is { } previous ? previous + (rtt - previous) * 0.25 : rtt;

        if (!IsHost && sender.IsHost)
        {
            // The host's answer is half a round trip old by now. Trust the quickest recent round trip most, since
            // it had the least time to be delayed one way more than the other.
            _clockSamples.Enqueue((rtt, pong.ResponderTime + rtt / 2 - now));
            while (_clockSamples.Count > ClockSampleCount)
            {
                _clockSamples.Dequeue();
            }

            _clockOffset = _clockSamples.MinBy(s => s.Rtt).Offset;
        }
    }

    private void OnChatRequest(PeerId sender, in ChatRequestMessage request)
    {
        if (!IsHost || !_peers.TryGetValue(sender, out var record) || record.Entry is not { } entry ||
            _muted.Contains(entry.User))
        {
            return;
        }

        var now = LocalSeconds;
        while (record.RecentChats.Count > 0 && now - record.RecentChats.Peek() >= _options.ChatRateWindow.TotalSeconds)
        {
            record.RecentChats.Dequeue();
        }

        if (record.RecentChats.Count >= _options.ChatRateLimit)
        {
            return;
        }

        var text = request.Text.Trim();
        if (text.Length == 0)
        {
            return;
        }

        record.RecentChats.Enqueue(now);
        PostChat(sender, text);
    }

    private void OnChatBroadcast(PeerId sender, in ChatBroadcastMessage broadcast)
    {
        if (State != SessionState.Joined)
        {
            return;
        }

        var name = GetRosterEntry(broadcast.From)?.DisplayName ?? "?";
        ChatReceived?.Invoke(new ChatLine(broadcast.From, name, broadcast.Text));
    }

    private void PostChat(PeerId from, string text)
    {
        SendToAll(new ChatBroadcastMessage { From = from, Text = text });
        var name = GetRosterEntry(from)?.DisplayName ?? "?";
        ChatReceived?.Invoke(new ChatLine(from, name, text));
    }

    /// <summary>
    ///     Host side of every removal: tells the client why, forgets it, and tells everyone else. The client is expected
    ///     to disconnect itself; after the grace period the host does it.
    /// </summary>
    private void RemovePeer(PeerId peer, DisconnectReason reason, string message)
    {
        if (!_peers.TryGetValue(peer, out var record) || record.IsBeingRemoved)
        {
            return;
        }

        if (message.Length > MaxEndMessageLength)
        {
            message = message[..MaxEndMessageLength];
        }

        Messages.Send(peer, new SessionEndedMessage { Reason = reason, Message = message });
        record.IsBeingRemoved = true;
        record.RemovalReason = reason;
        record.RemoveAt = LocalSeconds + _options.RemovalGracePeriod.TotalSeconds;

        if (_roster.Remove(peer, out var entry))
        {
            SendToAll(new PeerLeftMessage { Peer = peer, Reason = reason });
            PeerLeft?.Invoke(entry, reason);
        }
    }

    private string UniqueName(string requested)
    {
        var baseName = CleanName(requested);
        var name = baseName;
        for (var suffix = 2; _roster.Values.Any(e => e.DisplayName == name); suffix++)
        {
            name = $"{baseName} {suffix}";
        }

        return name;
    }

    private static string CleanName(string name)
    {
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length > MaxDisplayNameLength)
        {
            name = name[..MaxDisplayNameLength].TrimEnd();
        }

        return name.Length > 0 ? name : "Player";
    }

    private void ResetToIdle()
    {
        _peers.Clear();
        _roster.Clear();
        // Mutes last until the host leaves; hosting again starts with nobody muted
        _muted.Clear();
        LocalPeer = null;
        State = SessionState.Idle;
    }

    private void RequireIdle()
    {
        if (State != SessionState.Idle)
        {
            throw new InvalidOperationException($"Session is already {State}; call Leave first");
        }
    }

    private void RequireHost()
    {
        if (!IsHost)
        {
            throw new InvalidOperationException("Only the host can do this");
        }
    }

    private sealed class PeerRecord
    {
        public double ConnectedAt { get; init; }

        /// <summary>
        ///     Host only: set once the hello is accepted.
        /// </summary>
        public RosterEntry? Entry { get; set; }

        public bool IsBeingRemoved { get; set; }
        public DisconnectReason RemovalReason { get; set; }

        /// <summary>
        ///     When the host stops waiting for a removed client to leave; null once it has acted.
        /// </summary>
        public double? RemoveAt { get; set; }

        public double NextPingAt { get; set; }
        public double? RoundTripTime { get; set; }
        public Queue<double> RecentChats { get; } = new();
    }
}
