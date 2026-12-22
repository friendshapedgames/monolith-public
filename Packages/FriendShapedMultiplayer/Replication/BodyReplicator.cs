using FriendShapedMultiplayer.Session;
using FriendShapedMultiplayer.Transport;

namespace FriendShapedMultiplayer.Replication;

/// <summary>
///     The game's side of one replicated body. In Godot, typically a <c>RigidBody3D</c> script.
/// </summary>
public interface IReplicatedBody
{
    /// <summary>
    ///     The body's current state, as this machine's physics (or follower state) has it.
    /// </summary>
    BodyState GetState();

    /// <summary>
    ///     Move the body to exactly this state, velocities included. Called every update on bodies this machine follows,
    ///     and once when this machine takes over simulating one, so it carries on from where the last simulator left it.
    /// </summary>
    void ApplyState(in BodyState state);

    /// <summary>
    ///     True: this machine's physics moves the body. False: it's a follower, placed by <see cref="ApplyState" /> and
    ///     not simulated (in Godot, <c>Freeze</c> with <c>FreezeMode.Kinematic</c>, so it still shoves simulated
    ///     bodies).
    /// </summary>
    void SetSimulated(bool simulated);
}

public sealed record ReplicationSettings
{
    /// <summary>
    ///     Snapshots per second.
    /// </summary>
    public double SendRate { get; init; } = 20;

    /// <summary>
    ///     How far in the past followers are drawn, in seconds, so there's nearly always a newer snapshot to interpolate
    ///     toward. About two to three send intervals; raise it if the connection drops many packets.
    /// </summary>
    public double InterpolationDelay { get; init; } = 0.1;

    /// <summary>
    ///     When snapshots stop arriving, how long followers keep moving along their last velocity, in seconds.
    /// </summary>
    public double MaxExtrapolation { get; init; } = 0.25;

    /// <summary>
    ///     A body that falls asleep stops being sent; its sleeping state goes out this many times first, in case some
    ///     are lost.
    /// </summary>
    public int SleepResends { get; init; } = 3;

    /// <summary>
    ///     When a body changes hands, how fast its drawing delay moves to the new simulator's, in seconds per second.
    ///     Different players' data arrives with different lag, so a jump would move the body back or forward in time.
    /// </summary>
    public double HandoverDelayChangeRate { get; init; } = 0.25;

    /// <summary>
    ///     Snapshots are split so each message stays under about one packet.
    /// </summary>
    public int MaxPayloadBytes { get; init; } = 1100;
}

public delegate void HolderChangedHandler(NetEntityId entity, PeerId? holder);

/// <summary>
///     Keeps rigid bodies in step across a session. The host simulates every body nobody is holding and sends
///     snapshots; everyone else draws those bodies slightly in the past, interpolating between snapshots. A player
///     can claim a body (to carry it): from then on their machine simulates it and sends its state, and the host
///     passes that on.
/// </summary>
/// <remarks>
///     <para>
///         Create one per game and <see cref="Bind" /> it to each new session; registrations survive across sessions.
///         Without an active session every body is simulated locally, so singleplayer works unchanged.
///     </para>
///     <para>
///         Call <see cref="Update" /> once per physics tick, after the session has been polled.
///     </para>
///     <para>
///         Claims are optimistic: the claimer starts simulating immediately, so carrying feels instant, and hands the
///         body back if the host says someone else got there first.
///     </para>
///     <para>
///         A holder's snapshots keep the holder's timestamps all the way to the other clients, and bodies are drawn
///         using the <see cref="Timeline" />'s lag for whoever simulates them. Shared with the
///         <see cref="PlayerPoseReplicator" />, that draws a carried body at the same moment as its carrier.
///     </para>
/// </remarks>
public sealed class BodyReplicator : IDisposable
{
    // Rough upper bound per body on the wire: 27 bytes of state plus a 5-byte id
    private const int BytesPerBody = 32;

    private readonly Dictionary<NetEntityId, Entry> _entries = new();
    private readonly List<IDisposable> _subscriptions = new();
    private double _nextSendAt;
    private NetSession? _session;

    /// <param name="settings">Send rate, interpolation delay and the other tuning values.</param>
    /// <param name="timeline">
    ///     Decides how far in the past each player's data is drawn. Pass the same one to the
    ///     <see cref="PlayerPoseReplicator" /> so carried bodies stay in their carrier's hands; a private one if null.
    /// </param>
    public BodyReplicator(ReplicationSettings? settings = null, RemoteTimeline? timeline = null)
    {
        Settings = settings ?? new ReplicationSettings();
        Timeline = timeline ?? new RemoteTimeline();
    }

    public ReplicationSettings Settings { get; }

    public RemoteTimeline Timeline { get; }

    private bool IsActive => _session is { State: SessionState.Hosting or SessionState.Joined };

    private bool IsHost => _session is { IsHost: true };

    private int BodiesPerMessage => Math.Max(1, (Settings.MaxPayloadBytes - 16) / BytesPerBody);

    public void Dispose()
    {
        Bind(null);
    }

    /// <summary>
    ///     A body's holder changed: someone picked it up or let go, a claim was refused, or a holder left.
    /// </summary>
    public event HolderChangedHandler? HolderChanged;

    /// <exception cref="InvalidOperationException">The id is already registered.</exception>
    /// <param name="id">The same on every machine.</param>
    /// <param name="body">The game's body.</param>
    public void Register(NetEntityId id, IReplicatedBody body)
    {
        if (!_entries.TryAdd(id, new Entry(body, Settings)))
        {
            throw new InvalidOperationException($"{id} is already registered (two names hashing alike?)");
        }

        UpdateRole(_entries[id]);
    }

    public void Unregister(NetEntityId id)
    {
        _entries.Remove(id);
    }

    public bool TryGetBody(NetEntityId id, out IReplicatedBody body)
    {
        var found = _entries.TryGetValue(id, out var entry);
        body = entry?.Body!;
        return found;
    }

    /// <summary>
    ///     Who holds the body, as far as this machine knows. Null when nobody does (the host simulates it).
    /// </summary>
    public PeerId? GetHolder(NetEntityId id)
    {
        return _entries.TryGetValue(id, out var entry) ? entry.Holder : null;
    }

    /// <summary>
    ///     True if this machine holds the body, or has asked to and hasn't heard back.
    /// </summary>
    public bool IsHeldLocally(NetEntityId id)
    {
        return _entries.TryGetValue(id, out var entry) && IsHeldLocally(entry);
    }

    /// <summary>
    ///     True if this machine's physics moves the body right now.
    /// </summary>
    public bool IsSimulatedLocally(NetEntityId id)
    {
        return _entries.TryGetValue(id, out var entry) && ShouldSimulate(entry);
    }

    /// <summary>
    ///     Switches to a new session (or none). Holders reset; every body is host-simulated in a new session.
    /// </summary>
    public void Bind(NetSession? session)
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions.Clear();
        if (_session != null)
        {
            _session.Joined -= OnSessionJoined;
            _session.Left -= OnSessionLeft;
            _session.PeerJoined -= OnPeerJoined;
            _session.PeerLeft -= OnPeerLeft;
        }

        _session = session;
        if (session != null)
        {
            session.Joined += OnSessionJoined;
            session.Left += OnSessionLeft;
            session.PeerJoined += OnPeerJoined;
            session.PeerLeft += OnPeerLeft;
            _subscriptions.Add(session.Messages.On<BodySnapshotMessage>(OnSnapshot));
            _subscriptions.Add(session.Messages.On<FullBodySnapshotMessage>(OnFullSnapshot));
            _subscriptions.Add(session.Messages.On<ClaimRequestMessage>(OnClaimRequest));
            _subscriptions.Add(session.Messages.On<ReleaseRequestMessage>(OnReleaseRequest));
            _subscriptions.Add(session.Messages.On<HolderChangedMessage>(OnHolderChanged));
        }

        Timeline.Clear();
        ResetAll();
    }

    /// <summary>
    ///     Asks to hold a body. This machine starts simulating it at once; if the host refuses (someone else got it
    ///     first), it goes back to following and <see cref="HolderChanged" /> says who has it.
    /// </summary>
    /// <returns>False if someone else is already known to hold it.</returns>
    public bool TryClaim(NetEntityId id)
    {
        if (!_entries.TryGetValue(id, out var entry))
        {
            return false;
        }

        if (IsHeldLocally(entry))
        {
            return true;
        }

        if (entry.Holder != null)
        {
            return false;
        }

        if (!IsActive)
        {
            // Singleplayer: nobody to ask
            entry.ClaimPending = true;
        }
        else if (IsHost)
        {
            SetHolder(id, entry, PeerId.Host);
            BroadcastHolder(id, entry);
        }
        else
        {
            entry.ClaimPending = true;
            _session!.Send(PeerId.Host, new ClaimRequestMessage { Entity = id });
        }

        UpdateRole(entry);
        return true;
    }

    /// <summary>
    ///     Lets go of a held body. The host carries on simulating it from its current state, velocity included, so a
    ///     body released mid-swing flies on.
    /// </summary>
    public void Release(NetEntityId id)
    {
        if (!_entries.TryGetValue(id, out var entry) || !IsHeldLocally(entry))
        {
            return;
        }

        var wasPending = entry.ClaimPending;
        entry.ClaimPending = false;
        if (!IsActive)
        {
            UpdateRole(entry);
            return;
        }

        var final = NetBodyState.Quantize(entry.Body.GetState());
        if (IsHost)
        {
            SetHolder(id, entry, null);
            BroadcastHolder(id, entry);
            return;
        }

        var now = _session!.Time;
        _session.Send(PeerId.Host, new ReleaseRequestMessage { Time = now, Final = new NetBodyState(id, final) });

        // Follow the host from here, starting exactly where we let go so there's no jump
        entry.Buffer.Clear();
        entry.Buffer.Add(now, final);
        if (!wasPending)
        {
            SetHolder(id, entry, null);
        }

        UpdateRole(entry);
    }

    /// <summary>
    ///     Places followed bodies and sends snapshots when due. Call once per physics tick.
    /// </summary>
    public void Update()
    {
        if (!IsActive)
        {
            return;
        }

        var now = _session!.Time;
        Timeline.Advance(now);
        foreach (var entry in _entries.Values)
        {
            UpdateRole(entry);
            if (!ShouldSimulate(entry) && entry.Buffer.Sample(RenderTime(entry, now)) is { } state)
            {
                entry.Body.ApplyState(state);
            }
        }

        if (now < _nextSendAt)
        {
            return;
        }

        var interval = 1 / Settings.SendRate;
        _nextSendAt = Math.Max(_nextSendAt + interval, now);
        if (IsHost)
        {
            SendHostSnapshots(now);
        }
        else
        {
            SendHeldBodies(now);
        }
    }

    private void SendHostSnapshots(double now)
    {
        var included = new List<NetBodyState>();
        foreach (var (id, entry) in _entries)
        {
            // A client's held body goes out as its holder's own snapshots, passed on as they arrive (OnSnapshot)
            if (entry.Holder is { IsHost: false })
            {
                continue;
            }

            var state = entry.Body.GetState();
            if (state.Sleeping && !entry.WasSleeping)
            {
                entry.SleepResendsLeft = Settings.SleepResends;
            }

            entry.WasSleeping = state.Sleeping;
            if (!state.Sleeping || entry.SleepResendsLeft > 0)
            {
                included.Add(new NetBodyState(id, state));
            }

            if (state.Sleeping && entry.SleepResendsLeft > 0)
            {
                entry.SleepResendsLeft--;
            }
        }

        foreach (var chunk in included.Chunk(BodiesPerMessage))
        {
            _session!.SendToAll(new BodySnapshotMessage { Origin = PeerId.Host, Time = now, Bodies = chunk.ToList() });
        }
    }

    private void SendHeldBodies(double now)
    {
        var bodies = _entries
            .Where(e => IsHeldLocally(e.Value))
            .Select(e => new NetBodyState(e.Key, e.Value.Body.GetState()))
            .ToList();

        var origin = _session!.LocalPeer ?? default;
        foreach (var chunk in bodies.Chunk(BodiesPerMessage))
        {
            _session.Send(PeerId.Host, new BodySnapshotMessage { Origin = origin, Time = now, Bodies = chunk.ToList() });
        }
    }

    private void OnSnapshot(PeerId sender, in BodySnapshotMessage snapshot)
    {
        if (IsHost)
        {
            OnHolderSnapshot(sender, snapshot);
            return;
        }

        // A snapshot can arrive after its origin's departure was announced (it's unreliable, so it can overtake)
        if (_session!.GetRosterEntry(snapshot.Origin) != null)
        {
            Timeline.Observe(snapshot.Origin, snapshot.Time, _session.Time);
        }

        // Clients take the host's word for everything they don't simulate
        foreach (var body in snapshot.Bodies)
        {
            if (_entries.TryGetValue(body.Entity, out var entry) && !ShouldSimulate(entry))
            {
                entry.Buffer.Add(snapshot.Time, body.State);
            }
        }
    }

    /// <summary>
    ///     The host only takes a holder's word for what it holds, and passes that on to everyone else right away with
    ///     the holder's own timestamp, so they can draw it at the same moment as the holder.
    /// </summary>
    private void OnHolderSnapshot(PeerId sender, in BodySnapshotMessage snapshot)
    {
        var accepted = new List<NetBodyState>();
        foreach (var body in snapshot.Bodies)
        {
            if (_entries.TryGetValue(body.Entity, out var entry) && entry.Holder == sender)
            {
                entry.Buffer.Add(snapshot.Time, body.State);
                accepted.Add(body);
            }
        }

        if (accepted.Count == 0)
        {
            return;
        }

        Timeline.Observe(sender, snapshot.Time, _session!.Time);
        _session.SendToAll(new BodySnapshotMessage { Origin = sender, Time = snapshot.Time, Bodies = accepted },
            sender);
    }

    private void OnFullSnapshot(PeerId sender, in FullBodySnapshotMessage snapshot)
    {
        foreach (var body in snapshot.Bodies)
        {
            if (_entries.TryGetValue(body.Entity, out var entry) && !ShouldSimulate(entry))
            {
                entry.Buffer.Add(snapshot.Time, body.State);
            }
        }
    }

    private void OnClaimRequest(PeerId sender, in ClaimRequestMessage request)
    {
        if (!IsHost || !_entries.TryGetValue(request.Entity, out var entry))
        {
            return;
        }

        if (entry.Holder == null)
        {
            SetHolder(request.Entity, entry, sender);
            BroadcastHolder(request.Entity, entry);
        }
        else if (entry.Holder != sender)
        {
            // Refused: tell just the requester who has it
            _session!.Send(sender, HolderMessage(request.Entity, entry));
        }
    }

    private void OnReleaseRequest(PeerId sender, in ReleaseRequestMessage release)
    {
        if (!IsHost || !_entries.TryGetValue(release.Final.Entity, out var entry) || entry.Holder != sender)
        {
            return;
        }

        // The release took a moment to get here, and everyone else draws the holder's snapshots by the holder's clock.
        // Carrying on from where it was let go, but stamped with our later time, would put it behind where those
        // snapshots were heading, and others would see it slow, or even step back. Catch it up first.
        var elapsed = Math.Clamp(_session!.Time - release.Time, 0, Settings.MaxExtrapolation);
        var caughtUp = SnapshotBuffer.Extrapolate(release.Final.State, elapsed);

        SetHolder(release.Final.Entity, entry, null);
        entry.Body.ApplyState(caughtUp);
        BroadcastHolder(release.Final.Entity, entry);
    }

    private void OnHolderChanged(PeerId sender, in HolderChangedMessage changed)
    {
        if (IsHost || !_entries.TryGetValue(changed.State.Entity, out var entry))
        {
            return;
        }

        var local = _session!.LocalPeer;
        var wasPending = entry.ClaimPending;
        entry.ClaimPending = false;

        if (changed.Holder == local && local != null)
        {
            // A grant we no longer want (we let go before it arrived) is ignored; our release is already on its way
            if (wasPending)
            {
                SetHolder(changed.State.Entity, entry, changed.Holder);
            }

            UpdateRole(entry);
            return;
        }

        var wasSimulating = wasPending || entry.Holder == local;
        if (wasSimulating)
        {
            // Refused (or taken back): follow again, starting from where the host says it is
            entry.Buffer.Clear();
            entry.Buffer.Add(changed.Time, changed.State.State);
        }

        SetHolder(changed.State.Entity, entry, changed.Holder);
        UpdateRole(entry);
    }

    private void OnPeerJoined(RosterEntry player)
    {
        if (!IsHost)
        {
            return;
        }

        var now = _session!.Time;
        var bodies = _entries.Select(e => new NetBodyState(e.Key, e.Value.Body.GetState())).ToList();
        foreach (var chunk in bodies.Chunk(BodiesPerMessage))
        {
            _session.Send(player.Peer, new FullBodySnapshotMessage { Time = now, Bodies = chunk.ToList() });
        }

        foreach (var (id, entry) in _entries.Where(e => e.Value.Holder != null))
        {
            _session.Send(player.Peer, HolderMessage(id, entry));
        }
    }

    private void OnPeerLeft(RosterEntry player, DisconnectReason reason)
    {
        Timeline.Forget(player.Peer);
        if (!IsHost)
        {
            return;
        }

        var now = _session!.Time;
        foreach (var (id, entry) in _entries.Where(e => e.Value.Holder == player.Peer).ToList())
        {
            // Take over from the last thing we heard
            var last = entry.Buffer.Sample(now);
            SetHolder(id, entry, null);
            if (last is { } state)
            {
                entry.Body.ApplyState(state);
            }

            BroadcastHolder(id, entry);
        }
    }

    private void OnSessionJoined()
    {
        ResetAll();
    }

    private void OnSessionLeft(DisconnectReason reason, string? message)
    {
        Timeline.Clear();
        ResetAll();
    }

    private void ResetAll()
    {
        _nextSendAt = 0;
        foreach (var (id, entry) in _entries)
        {
            var hadHolder = entry.Holder != null || entry.ClaimPending;
            entry.Holder = null;
            entry.ClaimPending = false;
            entry.Buffer.Clear();
            entry.Lag = null;
            entry.WasSleeping = false;
            UpdateRole(entry);
            if (hadHolder)
            {
                HolderChanged?.Invoke(id, null);
            }
        }
    }

    private void SetHolder(NetEntityId id, Entry entry, PeerId? holder)
    {
        var changed = entry.Holder != holder;
        entry.Holder = holder;
        if (holder == null || holder != _session?.LocalPeer)
        {
            entry.ClaimPending = false;
        }

        // Whatever is buffered came from the previous simulator
        if (changed && IsHost)
        {
            entry.Buffer.Clear();
        }

        UpdateRole(entry);
        if (changed)
        {
            HolderChanged?.Invoke(id, holder);
        }
    }

    private void BroadcastHolder(NetEntityId id, Entry entry)
    {
        _session!.SendToAll(HolderMessage(id, entry));
    }

    private HolderChangedMessage HolderMessage(NetEntityId id, Entry entry)
    {
        return new HolderChangedMessage
        {
            Holder = entry.Holder, Time = _session!.Time, State = new NetBodyState(id, entry.Body.GetState())
        };
    }

    /// <summary>
    ///     The moment a followed body is drawn at. Snapshots are stamped with their simulator's session time but take a
    ///     while to arrive, so drawing at "now minus the delay" alone would run past the newest snapshot whenever
    ///     latency exceeds the delay. Backing off by the simulator's lag (from the <see cref="Timeline" />) keeps the
    ///     delay as real headroom, and matches how that player's own pose is drawn.
    /// </summary>
    /// <remarks>
    ///     Each body eases toward its simulator's lag rather than jumping, so when it changes hands (whose data arrives
    ///     with a different lag) it doesn't skip back or forward in time. Call once per tick per followed body.
    /// </remarks>
    private double RenderTime(Entry entry, double now)
    {
        // Followed bodies are simulated by their holder if it has one (we never follow what we hold), else the host
        var source = entry.Holder ?? PeerId.Host;
        var target = Timeline.GetLag(source);
        double lag;
        if (entry.Lag is not { } current)
        {
            // Just started following: nothing drawn yet to stay continuous with
            lag = target ?? 0;
        }
        else
        {
            var step = Settings.HandoverDelayChangeRate * Math.Max(0, now - entry.LagUpdatedAt);
            lag = target is { } wanted ? current + Math.Clamp(wanted - current, -step, step) : current;
        }

        // Not remembered until it's based on something, so the first real lag is taken as it is
        if (target != null || entry.Lag != null)
        {
            entry.Lag = lag;
            entry.LagUpdatedAt = now;
        }

        return now - lag - Settings.InterpolationDelay;
    }

    private bool IsHeldLocally(Entry entry)
    {
        return entry.ClaimPending || (entry.Holder != null && entry.Holder == _session?.LocalPeer && IsActive);
    }

    private bool ShouldSimulate(Entry entry)
    {
        if (!IsActive || IsHeldLocally(entry))
        {
            return true;
        }

        return IsHost && entry.Holder == null;
    }

    private void UpdateRole(Entry entry)
    {
        var simulate = ShouldSimulate(entry);
        if (entry.IsSimulated != simulate)
        {
            if (!simulate)
            {
                // Following again: start from the current simulator's lag, as RenderTime does on first use
                entry.Lag = null;
            }

            entry.IsSimulated = simulate;
            entry.Body.SetSimulated(simulate);
        }
    }

    private sealed class Entry
    {
        public Entry(IReplicatedBody body, ReplicationSettings settings)
        {
            Body = body;
            Buffer = new SnapshotBuffer(1.0, settings.MaxExtrapolation);
        }

        public IReplicatedBody Body { get; }
        public SnapshotBuffer Buffer { get; }
        public PeerId? Holder { get; set; }

        /// <summary>
        ///     We asked to hold it and haven't heard back (or, outside a session, we're simply holding it).
        /// </summary>
        public bool ClaimPending { get; set; }

        public bool? IsSimulated { get; set; }

        /// <summary>
        ///     How far behind this body is drawn while followed, beyond the interpolation delay. Null until known.
        /// </summary>
        public double? Lag { get; set; }

        public double LagUpdatedAt { get; set; }
        public bool WasSleeping { get; set; }
        public int SleepResendsLeft { get; set; }
    }
}
