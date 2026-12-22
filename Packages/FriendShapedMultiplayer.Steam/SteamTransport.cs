using System.Buffers.Binary;
using System.Runtime.InteropServices;
using FriendShapedMultiplayer.Transport;
using Steamworks;

namespace FriendShapedMultiplayer.Steam;

public sealed record SteamTransportOptions
{
    /// <summary>
    ///     How many lanes a connection has. Each lane orders its own reliable messages, so a big message on one lane
    ///     doesn't hold up another (voice, for example).
    /// </summary>
    public byte Lanes { get; init; } = 4;

    /// <summary>
    ///     Like a port number for P2P: host and clients must agree on it.
    /// </summary>
    public int VirtualPort { get; init; }

    /// <summary>
    ///     How long a client waits for the connection to be established before giving up.
    /// </summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    ///     How long without hearing from the other side before Steam drops the connection.
    /// </summary>
    public TimeSpan DisconnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     After shutting down, how long a host keeps its listen socket open. Closing it ends every connection accepted
    ///     on it abruptly, which would cut off the goodbyes still being flushed.
    /// </summary>
    public TimeSpan ListenSocketCloseDelay { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
///     Connect to the host who is this Steam user.
/// </summary>
public sealed record SteamTarget(ulong SteamId) : ConnectTarget;

/// <summary>
///     <see cref="ITransport" /> over <c>SteamNetworkingSockets</c> P2P connections. Traffic goes through Valve's relays,
///     so nobody's IP is exposed and NAT isn't a problem, and Steam authenticates who is on the other end.
/// </summary>
/// <remarks>
///     <para>
///         Steam does the connection work: handshakes, keepalives, timeouts, and delivering a close reason. Our
///         <see cref="DisconnectReason" /> rides in Steam's app range of end reasons (1000 + reason). The only thing
///         added on top is a one-byte header, so <see cref="Delivery.UnreliableSequenced" /> can carry a sequence
///         number (Steam has no "latest only" mode).
///     </para>
///     <para>
///         Steam must be initialized, and <c>SteamAPI.RunCallbacks</c> called each frame (<see cref="SteamPlatform" />
///         does both). Connection changes arrive in that callback and are queued, so events still only come from
///         <see cref="Poll" />.
///     </para>
/// </remarks>
public sealed class SteamTransport : ITransport
{
    private const int AppEndReasonBase = (int)ESteamNetConnectionEnd.k_ESteamNetConnectionEnd_App_Min;
    private const int MaxMessagesPerReceive = 64;
    private const int HeaderBytes = 1;
    private const int SequenceBytes = 4;

    // Fields of SteamNetworkingMessage_t written directly into messages Steam allocates for sending
    private static readonly int _connOffset = (int)Marshal.OffsetOf<SteamNetworkingMessage_t>("m_conn");
    private static readonly int _dataOffset = (int)Marshal.OffsetOf<SteamNetworkingMessage_t>("m_pData");
    private static readonly int _flagsOffset = (int)Marshal.OffsetOf<SteamNetworkingMessage_t>("m_nFlags");
    private static readonly int _laneOffset = (int)Marshal.OffsetOf<SteamNetworkingMessage_t>("m_idxLane");

    private readonly Dictionary<PeerId, Remote> _byPeer = new();
    private readonly Dictionary<uint, Remote> _byConnection = new();
    private readonly Queue<(PeerId Peer, DisconnectReason Reason)> _localDisconnects = new();
    private readonly SteamTransportOptions _options;
    private readonly IntPtr[] _receiveBuffer = new IntPtr[MaxMessagesPerReceive];
    private readonly HashSet<PeerId> _reported = new();
    private readonly IntPtr[] _sendBatch = new IntPtr[1];
    private readonly long[] _sendResult = new long[1];
    private readonly Queue<SteamNetConnectionStatusChangedCallback_t> _statusChanges = new();

    // Held in a field, or it gets garbage collected and stops firing
    private readonly Callback<SteamNetConnectionStatusChangedCallback_t> _statusCallback;

    private HostOptions? _hostOptions;
    private HSteamListenSocket _listenSocket = HSteamListenSocket.Invalid;
    private (HSteamListenSocket Socket, DateTime CloseAt)? _listenSocketToClose;
    private ushort _nextClientId = 1;
    private HSteamNetPollGroup _pollGroup = HSteamNetPollGroup.Invalid;
    private byte[] _sendBuffer = new byte[1024];

    public SteamTransport(SteamTransportOptions? options = null)
    {
        _options = options ?? new SteamTransportOptions();
        _statusCallback = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnStatusChanged);
    }

    public TransportState State { get; private set; } = TransportState.Idle;

    public bool IsHost => State == TransportState.Hosting;

    public IReadOnlyCollection<PeerId> ConnectedPeers => _reported;

    public event PeerConnectedHandler? PeerConnected;
    public event PeerDisconnectedHandler? PeerDisconnected;
    public event PayloadReceivedHandler? PayloadReceived;

    public void StartHost(HostOptions options)
    {
        RequireIdle();
        CloseDeferredListenSocket();
        var config = ConnectionConfig();
        _listenSocket = SteamNetworkingSockets.CreateListenSocketP2P(_options.VirtualPort, config.Length, config);
        if (_listenSocket == HSteamListenSocket.Invalid)
        {
            throw new InvalidOperationException("Steam couldn't open a P2P listen socket");
        }

        _pollGroup = SteamNetworkingSockets.CreatePollGroup();
        _hostOptions = options;
        State = TransportState.Hosting;
    }

    public void Connect(ConnectTarget target)
    {
        if (target is not SteamTarget steamTarget)
        {
            throw new ArgumentException($"{nameof(SteamTransport)} can't connect to a {target.GetType().Name}",
                nameof(target));
        }

        RequireIdle();
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID64(steamTarget.SteamId);
        var config = ConnectionConfig();
        var connection = SteamNetworkingSockets.ConnectP2P(ref identity, _options.VirtualPort, config.Length, config);
        if (connection == HSteamNetConnection.Invalid)
        {
            // Reported from Poll like any other failure
            _localDisconnects.Enqueue((PeerId.Host, DisconnectReason.ConnectionFailed));
            return;
        }

        State = TransportState.Connecting;
        _pollGroup = SteamNetworkingSockets.CreatePollGroup();
        SteamNetworkingSockets.SetConnectionPollGroup(connection, _pollGroup);
        Track(new Remote(connection, PeerId.Host, steamTarget.SteamId));
    }

    public void Disconnect(PeerId peer, DisconnectReason reason)
    {
        if (!_byPeer.TryGetValue(peer, out var remote))
        {
            return;
        }

        Forget(remote);
        // Linger: Steam keeps the connection open just long enough to deliver what's already queued (a kick message,
        // say), then closes it with our reason
        SteamNetworkingSockets.CloseConnection(remote.Connection, AppEndReasonBase + (int)reason, reason.ToString(),
            true);

        var wasReported = _reported.Remove(peer);
        var isClientLosingHost = !IsHost && peer.IsHost;
        if (isClientLosingHost)
        {
            State = TransportState.Idle;
            DestroyPollGroup();
        }

        if (wasReported || isClientLosingHost)
        {
            _localDisconnects.Enqueue((peer, reason));
        }
    }

    public void Shutdown()
    {
        var wasHost = IsHost;
        var reason = wasHost ? DisconnectReason.Shutdown : DisconnectReason.Requested;
        foreach (var peer in _byPeer.Keys.ToList())
        {
            Disconnect(peer, reason);
        }

        if (_listenSocket != HSteamListenSocket.Invalid)
        {
            _listenSocketToClose = (_listenSocket, DateTime.UtcNow + _options.ListenSocketCloseDelay);
            _listenSocket = HSteamListenSocket.Invalid;
        }

        DestroyPollGroup();
        _hostOptions = null;
        State = TransportState.Idle;
    }

    public bool Send(PeerId peer, ReadOnlySpan<byte> payload, Delivery delivery, byte lane = 0)
    {
        if (!_byPeer.TryGetValue(peer, out var remote) || !_reported.Contains(peer))
        {
            return false;
        }

        if (lane >= _options.Lanes)
        {
            throw new ArgumentOutOfRangeException(nameof(lane), lane,
                $"Only {_options.Lanes} lanes are configured (see {nameof(SteamTransportOptions)})");
        }

        var sequenced = delivery == Delivery.UnreliableSequenced;
        var headerLength = HeaderBytes + (sequenced ? SequenceBytes : 0);
        var length = headerLength + payload.Length;

        // Steam allocates the message and its buffer; SendMessages takes ownership (and frees it, even on failure)
        if (_sendBuffer.Length < length)
        {
            _sendBuffer = new byte[Math.Max(length, _sendBuffer.Length * 2)];
        }

        _sendBuffer[0] = (byte)(sequenced ? PacketType.SequencedData : PacketType.Data);
        if (sequenced)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_sendBuffer.AsSpan(1), remote.NextSequence(lane));
        }

        payload.CopyTo(_sendBuffer.AsSpan(headerLength));
        var message = SteamNetworkingUtils.AllocateMessage(length);
        Marshal.Copy(_sendBuffer, 0, Marshal.ReadIntPtr(message, _dataOffset), length);

        var flags = delivery == Delivery.Reliable
            ? Constants.k_nSteamNetworkingSend_Reliable
            : Constants.k_nSteamNetworkingSend_Unreliable;
        Marshal.WriteInt32(message, _connOffset, (int)remote.Connection.m_HSteamNetConnection);
        Marshal.WriteInt32(message, _flagsOffset, flags);
        Marshal.WriteInt16(message, _laneOffset, lane);

        _sendBatch[0] = message;
        SteamNetworkingSockets.SendMessages(1, _sendBatch, _sendResult, true);

        // Negative results are an EResult; positive ones are the message number
        return _sendResult[0] > 0;
    }

    public void Poll()
    {
        while (_localDisconnects.TryDequeue(out var local))
        {
            PeerDisconnected?.Invoke(local.Peer, local.Reason);
        }

        while (_statusChanges.TryDequeue(out var change))
        {
            HandleStatusChange(change);
        }

        if (_pollGroup != HSteamNetPollGroup.Invalid)
        {
            Receive();
        }

        if (_listenSocketToClose is { } pending && DateTime.UtcNow >= pending.CloseAt)
        {
            CloseDeferredListenSocket();
        }
    }

    public PlatformUserId? GetVerifiedUser(PeerId peer)
    {
        return _byPeer.TryGetValue(peer, out var remote) ? new PlatformUserId(Platform.Steam, remote.SteamId) : null;
    }

    public void Dispose()
    {
        Shutdown();
        // No more polls are coming, so this can't wait; anything still flushing on it may be cut off
        CloseDeferredListenSocket();
        _statusCallback.Dispose();
    }

    private void Receive()
    {
        int count;
        do
        {
            count = SteamNetworkingSockets.ReceiveMessagesOnPollGroup(_pollGroup, _receiveBuffer,
                MaxMessagesPerReceive);
            for (var i = 0; i < count; i++)
            {
                var message = SteamNetworkingMessage_t.FromIntPtr(_receiveBuffer[i]);
                var data = new byte[message.m_cbSize];
                Marshal.Copy(message.m_pData, data, 0, message.m_cbSize);
                SteamNetworkingMessage_t.Release(_receiveBuffer[i]);

                if (_byConnection.TryGetValue(message.m_conn.m_HSteamNetConnection, out var remote) &&
                    _reported.Contains(remote.Peer) && data.Length > 0)
                {
                    HandlePayload(remote, data, (byte)message.m_idxLane);
                }
            }
        } while (count == MaxMessagesPerReceive);
    }

    private void HandlePayload(Remote remote, byte[] data, byte lane)
    {
        switch ((PacketType)data[0])
        {
            case PacketType.Data:
                PayloadReceived?.Invoke(remote.Peer, data.AsSpan(HeaderBytes), lane);
                break;

            case PacketType.SequencedData when data.Length >= HeaderBytes + SequenceBytes:
                var sequence = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(HeaderBytes));
                if (remote.AcceptSequence(lane, sequence))
                {
                    PayloadReceived?.Invoke(remote.Peer, data.AsSpan(HeaderBytes + SequenceBytes), lane);
                }

                break;
        }
    }

    private void HandleStatusChange(SteamNetConnectionStatusChangedCallback_t change)
    {
        var connection = change.m_hConn;
        var info = change.m_info;
        _byConnection.TryGetValue(connection.m_HSteamNetConnection, out var remote);

        switch (info.m_eState)
        {
            // Someone is connecting to our listen socket
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting
                when IsHost && remote == null && info.m_hListenSocket == _listenSocket:
                if (_hostOptions == null || _byConnection.Count >= _hostOptions.MaxClients)
                {
                    SteamNetworkingSockets.CloseConnection(connection,
                        AppEndReasonBase + (int)DisconnectReason.HostFull, "Host full", false);
                    return;
                }

                if (SteamNetworkingSockets.AcceptConnection(connection) != EResult.k_EResultOK)
                {
                    SteamNetworkingSockets.CloseConnection(connection, 0, "Accept failed", false);
                    return;
                }

                SteamNetworkingSockets.SetConnectionPollGroup(connection, _pollGroup);
                Track(new Remote(connection, AllocateClientId(), info.m_identityRemote.GetSteamID64()));
                break;

            // Someone is connecting to a listen socket we've stopped hosting on (it stays open briefly after Shutdown
            // so goodbyes can flush). Turn them away now rather than leaving them waiting out the connect timeout.
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting
                when remote == null && info.m_hListenSocket != HSteamListenSocket.Invalid:
                SteamNetworkingSockets.CloseConnection(connection,
                    AppEndReasonBase + (int)DisconnectReason.Shutdown, "Host stopped hosting", false);
                break;

            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected when remote != null:
                ConfigureLanes(connection);
                if (!IsHost)
                {
                    State = TransportState.Connected;
                }

                if (_reported.Add(remote.Peer))
                {
                    PeerConnected?.Invoke(remote.Peer);
                }

                break;

            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer:
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
                // Steam needs us to close it even though it's already dead, to free the handle
                SteamNetworkingSockets.CloseConnection(connection, 0, null, false);
                if (remote != null)
                {
                    Drop(remote, Translate(info, _reported.Contains(remote.Peer)));
                }

                break;
        }
    }

    private static DisconnectReason Translate(SteamNetConnectionInfo_t info, bool wasConnected)
    {
        var appReason = info.m_eEndReason - AppEndReasonBase;
        if (appReason is >= 0 and <= byte.MaxValue && Enum.IsDefined(typeof(DisconnectReason), (byte)appReason))
        {
            return (DisconnectReason)appReason;
        }

        if (info.m_eState == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer)
        {
            return wasConnected ? DisconnectReason.Requested : DisconnectReason.ConnectionFailed;
        }

        return wasConnected ? DisconnectReason.TimedOut : DisconnectReason.ConnectionFailed;
    }

    /// <summary>
    ///     The other side went away (closed, timed out, unreachable): forget it and report it.
    /// </summary>
    private void Drop(Remote remote, DisconnectReason reason)
    {
        Forget(remote);
        var wasReported = _reported.Remove(remote.Peer);
        var isClientLosingHost = !IsHost && remote.Peer.IsHost;
        if (isClientLosingHost)
        {
            State = TransportState.Idle;
            DestroyPollGroup();
        }

        if (wasReported || isClientLosingHost)
        {
            PeerDisconnected?.Invoke(remote.Peer, reason);
        }
    }

    private void OnStatusChanged(SteamNetConnectionStatusChangedCallback_t change)
    {
        // Raised from SteamAPI.RunCallbacks; handled in Poll so events only ever come from there
        _statusChanges.Enqueue(change);
    }

    private void ConfigureLanes(HSteamNetConnection connection)
    {
        if (_options.Lanes <= 1)
        {
            return;
        }

        // Equal priority and weight: lanes exist to keep one stream's reliable backlog from blocking another, not to
        // rank them
        var priorities = new int[_options.Lanes];
        var weights = Enumerable.Repeat((ushort)1, _options.Lanes).ToArray();
        SteamNetworkingSockets.ConfigureConnectionLanes(connection, _options.Lanes, priorities, weights);
    }

    private SteamNetworkingConfigValue_t[] ConnectionConfig()
    {
        return
        [
            Int32Config(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutInitial,
                (int)_options.ConnectTimeout.TotalMilliseconds),
            Int32Config(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutConnected,
                (int)_options.DisconnectTimeout.TotalMilliseconds)
        ];
    }

    private static SteamNetworkingConfigValue_t Int32Config(ESteamNetworkingConfigValue key, int value)
    {
        return new SteamNetworkingConfigValue_t
        {
            m_eValue = key,
            m_eDataType = ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32,
            m_val = new SteamNetworkingConfigValue_t.OptionValue { m_int32 = value }
        };
    }

    private void CloseDeferredListenSocket()
    {
        if (_listenSocketToClose is { } pending)
        {
            _listenSocketToClose = null;
            SteamNetworkingSockets.CloseListenSocket(pending.Socket);
        }
    }

    private void DestroyPollGroup()
    {
        if (_pollGroup != HSteamNetPollGroup.Invalid)
        {
            SteamNetworkingSockets.DestroyPollGroup(_pollGroup);
            _pollGroup = HSteamNetPollGroup.Invalid;
        }
    }

    private void Track(Remote remote)
    {
        _byConnection[remote.Connection.m_HSteamNetConnection] = remote;
        _byPeer[remote.Peer] = remote;
    }

    private void Forget(Remote remote)
    {
        _byConnection.Remove(remote.Connection.m_HSteamNetConnection);
        _byPeer.Remove(remote.Peer);
    }

    private PeerId AllocateClientId()
    {
        // Ids aren't reused right away, so stray traffic for a departed client can't be mistaken for a new one
        while (true)
        {
            var candidate = new PeerId(_nextClientId);
            _nextClientId = _nextClientId == ushort.MaxValue ? (ushort)1 : (ushort)(_nextClientId + 1);
            if (!_byPeer.ContainsKey(candidate))
            {
                return candidate;
            }
        }
    }

    private void RequireIdle()
    {
        if (State != TransportState.Idle)
        {
            throw new InvalidOperationException($"Transport is already {State}; call Shutdown first");
        }
    }

    private enum PacketType : byte
    {
        Data,

        /// <summary>
        ///     Followed by a 4-byte sequence number, then the payload.
        /// </summary>
        SequencedData
    }

    private sealed class Remote
    {
        private readonly Dictionary<byte, uint> _lastSequenceReceived = new();
        private readonly Dictionary<byte, uint> _lastSequenceSent = new();

        /// <param name="connection">Steam's handle for the connection.</param>
        /// <param name="peer">How we refer to them.</param>
        /// <param name="steamId">Who is on the other end, as Steam authenticated them.</param>
        public Remote(HSteamNetConnection connection, PeerId peer, ulong steamId)
        {
            Connection = connection;
            Peer = peer;
            SteamId = steamId;
        }

        public HSteamNetConnection Connection { get; }
        public PeerId Peer { get; }
        public ulong SteamId { get; }

        public uint NextSequence(byte lane)
        {
            var next = _lastSequenceSent.GetValueOrDefault(lane) + 1;
            _lastSequenceSent[lane] = next;
            return next;
        }

        public bool AcceptSequence(byte lane, uint sequence)
        {
            if (_lastSequenceReceived.TryGetValue(lane, out var last) && sequence <= last)
            {
                return false;
            }

            _lastSequenceReceived[lane] = sequence;
            return true;
        }
    }
}
