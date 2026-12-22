using FriendShapedMultiplayer.Messages;
using FriendShapedMultiplayer.Session;
using FriendShapedMultiplayer.Transport;

namespace FriendShapedMultiplayer.Replication;

/// <summary>
///     One player's pose as the host passes it on, stamped with when the player sent it.
/// </summary>
[NetSerializable]
internal partial struct PoseEntry
{
    public PeerId Player;
    public double Time;
    public NetBodyState Pose;
}

[NetMessage(25, Delivery = Delivery.Unreliable)]
internal partial struct PlayerPoseMessage
{
    public double Time;
    public NetBodyState Pose;
}

[NetMessage(26, Delivery = Delivery.Unreliable, From = MessageAuthority.HostOnly)]
internal partial struct PlayerPosesMessage
{
    public List<PoseEntry> Poses;
}

/// <summary>
///     Shares each player's own pose (where they stand and which way they look) with everyone else. Each player is the
///     authority on their own pose: they send it to the host, the host passes everyone's on, and every machine draws
///     the others smoothly, slightly in the past.
/// </summary>
/// <remarks>
///     A pose is a <see cref="BodyState" />: position, rotation (e.g. the look direction, yaw and pitch together) and
///     velocity (so interpolation follows the motion). Create one per game, <see cref="Bind" /> it to each session,
///     set the local pose and call <see cref="Update" /> every physics tick.
/// </remarks>
public sealed class PlayerPoseReplicator : IDisposable
{
    private readonly Dictionary<PeerId, Remote> _remotes = new();
    private readonly List<IDisposable> _subscriptions = new();
    private BodyState? _localPose;
    private double _nextSendAt;
    private NetSession? _session;

    /// <param name="settings">Send rate, interpolation delay and extrapolation limit.</param>
    /// <param name="timeline">
    ///     Decides how far in the past each player is drawn. Pass the same one to the <see cref="BodyReplicator" /> so
    ///     carried bodies stay in their carrier's hands; a private one if null.
    /// </param>
    public PlayerPoseReplicator(ReplicationSettings? settings = null, RemoteTimeline? timeline = null)
    {
        Settings = settings ?? new ReplicationSettings();
        Timeline = timeline ?? new RemoteTimeline();
    }

    public ReplicationSettings Settings { get; }

    public RemoteTimeline Timeline { get; }

    /// <summary>
    ///     Other players we have a pose for.
    /// </summary>
    public IEnumerable<PeerId> RemotePlayers => _remotes.Keys;

    private bool IsActive => _session is { State: SessionState.Hosting or SessionState.Joined };

    public void Dispose()
    {
        Bind(null);
    }

    public void Bind(NetSession? session)
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions.Clear();
        if (_session != null)
        {
            _session.PeerLeft -= OnPeerLeft;
            _session.Left -= OnSessionLeft;
        }

        _session = session;
        _remotes.Clear();
        Timeline.Clear();
        _nextSendAt = 0;
        if (session != null)
        {
            session.PeerLeft += OnPeerLeft;
            session.Left += OnSessionLeft;
            _subscriptions.Add(session.Messages.On<PlayerPoseMessage>(OnPose));
            _subscriptions.Add(session.Messages.On<PlayerPosesMessage>(OnPoses));
        }
    }

    /// <summary>
    ///     The local player's pose right now. Set it every tick before <see cref="Update" />.
    /// </summary>
    public void SetLocalPose(BodyState pose)
    {
        _localPose = pose;
    }

    /// <summary>
    ///     Where to draw another player this frame.
    /// </summary>
    /// <returns>False if nothing has arrived for them yet.</returns>
    public bool TrySample(PeerId player, out BodyState pose)
    {
        pose = default;
        if (!IsActive || !_remotes.TryGetValue(player, out var remote))
        {
            return false;
        }

        var lag = Timeline.GetLag(player) ?? 0;
        var sample = remote.Buffer.Sample(_session!.Time - lag - Settings.InterpolationDelay);
        if (sample is not { } state)
        {
            return false;
        }

        pose = state;
        return true;
    }

    /// <summary>
    ///     Sends the local pose (and, when hosting, everyone's) when due. Call once per physics tick.
    /// </summary>
    public void Update()
    {
        if (!IsActive)
        {
            return;
        }

        var now = _session!.Time;
        Timeline.Advance(now);

        if (now < _nextSendAt)
        {
            return;
        }

        _nextSendAt = Math.Max(_nextSendAt + 1 / Settings.SendRate, now);
        if (!_session.IsHost)
        {
            if (_localPose is { } localPose)
            {
                _session.Send(PeerId.Host, new PlayerPoseMessage
                {
                    Time = now, Pose = new NetBodyState(default, localPose)
                });
            }

            return;
        }

        // Everyone else's poses go out whether or not the host has a player of its own
        var everyone = _remotes
            .Where(r => r.Value.Latest != null)
            .Select(r => new PoseEntry { Player = r.Key, Time = r.Value.Latest!.Value.Time, Pose = r.Value.Latest.Value.Pose })
            .ToList();
        if (_localPose is { } hostPose)
        {
            everyone.Insert(0, new PoseEntry { Player = PeerId.Host, Time = now, Pose = new NetBodyState(default, hostPose) });
        }

        foreach (var player in _session.Roster.Where(p => !p.Peer.IsHost))
        {
            // Nobody needs their own pose back
            var poses = everyone.Where(e => e.Player != player.Peer).ToList();
            if (poses.Count > 0)
            {
                _session.Send(player.Peer, new PlayerPosesMessage { Poses = poses });
            }
        }
    }

    private void OnPose(PeerId sender, in PlayerPoseMessage message)
    {
        if (_session is { IsHost: true })
        {
            Receive(sender, message.Time, message.Pose);
        }
    }

    private void OnPoses(PeerId sender, in PlayerPosesMessage message)
    {
        foreach (var entry in message.Poses)
        {
            // A pose can arrive after its player's departure was announced (it's unreliable, so it can overtake);
            // without the roster check it would bring them back as a ghost that never leaves
            if (entry.Player != _session?.LocalPeer && _session?.GetRosterEntry(entry.Player) != null)
            {
                Receive(entry.Player, entry.Time, entry.Pose);
            }
        }
    }

    private void Receive(PeerId player, double time, NetBodyState pose)
    {
        if (!_remotes.TryGetValue(player, out var remote))
        {
            remote = new Remote(Settings);
            _remotes[player] = remote;
        }

        if (!remote.Buffer.Add(time, pose.State))
        {
            return;
        }

        remote.Latest = (time, pose);
        Timeline.Observe(player, time, _session!.Time);
    }

    private void OnPeerLeft(RosterEntry entry, DisconnectReason reason)
    {
        _remotes.Remove(entry.Peer);
        Timeline.Forget(entry.Peer);
    }

    private void OnSessionLeft(DisconnectReason reason, string? message)
    {
        _remotes.Clear();
        Timeline.Clear();
    }

    private sealed class Remote
    {
        public Remote(ReplicationSettings settings)
        {
            Buffer = new SnapshotBuffer(1.0, settings.MaxExtrapolation);
        }

        public SnapshotBuffer Buffer { get; }
        public (double Time, NetBodyState Pose)? Latest { get; set; }
    }
}
