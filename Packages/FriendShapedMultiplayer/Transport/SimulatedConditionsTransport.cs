namespace FriendShapedMultiplayer.Transport;

/// <summary>
///     Fake network conditions for testing. Shared and mutable: change it while a session runs and new traffic picks it
///     up.
/// </summary>
public sealed class NetworkConditions
{
    /// <summary>
    ///     Added to this machine's traffic in each direction, so its round trip to anyone grows by twice this.
    /// </summary>
    public TimeSpan Latency { get; set; }

    /// <summary>
    ///     Up to this much extra delay, random per message. Reliable messages still arrive in order.
    /// </summary>
    public TimeSpan Jitter { get; set; }

    /// <summary>
    ///     Chance (0 to 1) that an unreliable message this machine sends is dropped. Reliable messages are never
    ///     dropped. Only outgoing traffic, since incoming payloads don't say whether they were sent reliably.
    /// </summary>
    public double PacketLoss { get; set; }

    public bool IsActive => Latency > TimeSpan.Zero || Jitter > TimeSpan.Zero || PacketLoss > 0;
}

/// <summary>
///     Wraps a real transport and makes this machine's connection worse on purpose: delayed, jittery, lossy, as
///     <see cref="NetworkConditions" /> says. Works over any transport, so lag can be tried with two copies of the game
///     on one machine, over Steam, or in tests.
/// </summary>
/// <remarks>
///     Connects and disconnects are delayed like everything else, so the order of events is unchanged.
/// </remarks>
public sealed class SimulatedConditionsTransport : ITransport
{
    private readonly NetworkConditions _conditions;
    private readonly ITransport _inner;
    private readonly Dictionary<(PeerId, byte), long> _lastReliableIncoming = new();
    private readonly Dictionary<(PeerId, byte), long> _lastReliableOutgoing = new();
    private readonly PriorityQueue<Pending, (long DueAt, long Order)> _queue = new();
    private readonly Random _random;
    private readonly HashSet<PeerId> _reported = new();
    private readonly TimeProvider _time;
    private long _order;

    /// <param name="inner">The real transport. This wrapper owns it from here on.</param>
    /// <param name="conditions">What to simulate; may change at any time.</param>
    /// <param name="time">The clock to measure delays with; the system clock if null.</param>
    /// <param name="seed">Seed for jitter and loss, so a test behaves the same every run.</param>
    public SimulatedConditionsTransport(ITransport inner, NetworkConditions conditions, TimeProvider? time = null,
        int seed = 1)
    {
        _inner = inner;
        _conditions = conditions;
        _time = time ?? TimeProvider.System;
        _random = new Random(seed);
        _inner.PeerConnected += peer => Enqueue(new Pending.Connected(peer), Delay(false));
        _inner.PeerDisconnected += (peer, reason) => Enqueue(new Pending.Disconnected(peer, reason), Delay(false));
        _inner.PayloadReceived += OnInnerPayload;
    }

    public TransportState State => _inner.State;
    public bool IsHost => _inner.IsHost;
    public IReadOnlyCollection<PeerId> ConnectedPeers => _reported;

    public event PeerConnectedHandler? PeerConnected;
    public event PeerDisconnectedHandler? PeerDisconnected;
    public event PayloadReceivedHandler? PayloadReceived;

    public void StartHost(HostOptions options)
    {
        _inner.StartHost(options);
    }

    public void Connect(ConnectTarget target)
    {
        _inner.Connect(target);
    }

    public void Disconnect(PeerId peer, DisconnectReason reason)
    {
        _inner.Disconnect(peer, reason);
    }

    public void Shutdown()
    {
        _inner.Shutdown();
    }

    public bool Send(PeerId peer, ReadOnlySpan<byte> payload, Delivery delivery, byte lane = 0)
    {
        if (!_reported.Contains(peer))
        {
            return false;
        }

        if (!_conditions.IsActive)
        {
            return _inner.Send(peer, payload, delivery, lane);
        }

        var reliable = delivery == Delivery.Reliable;
        if (!reliable && Lost())
        {
            return true;
        }

        var dueAt = OrderedDueAt(_lastReliableOutgoing, peer, lane, reliable);
        Enqueue(new Pending.Outgoing(peer, payload.ToArray(), delivery, lane), dueAt);
        return true;
    }

    public void Poll()
    {
        _inner.Poll();

        var now = _time.GetTimestamp();
        while (_queue.TryPeek(out var pending, out var priority) && priority.DueAt <= now)
        {
            _queue.Dequeue();
            Deliver(pending);
        }
    }

    public PlatformUserId? GetVerifiedUser(PeerId peer)
    {
        return _inner.GetVerifiedUser(peer);
    }

    public void Dispose()
    {
        _inner.Dispose();
    }

    private void OnInnerPayload(PeerId from, ReadOnlySpan<byte> payload, byte lane)
    {
        // Incoming delivery type isn't known here, so loss only applies on the way out; jitter could reorder, so
        // incoming traffic keeps its order per lane
        var dueAt = OrderedDueAt(_lastReliableIncoming, from, lane, true);
        Enqueue(new Pending.Incoming(from, payload.ToArray(), lane), dueAt);
    }

    private void Deliver(Pending pending)
    {
        switch (pending)
        {
            case Pending.Connected connected:
                if (_reported.Add(connected.Peer))
                {
                    PeerConnected?.Invoke(connected.Peer);
                }

                break;

            case Pending.Disconnected disconnected:
                // A client always hears about its host going, even mid-connect (as with the real transport)
                if (_reported.Remove(disconnected.Peer) || disconnected.Peer.IsHost)
                {
                    ClearOrdering(disconnected.Peer);
                    PeerDisconnected?.Invoke(disconnected.Peer, disconnected.Reason);
                }

                break;

            case Pending.Incoming incoming when _reported.Contains(incoming.From):
                PayloadReceived?.Invoke(incoming.From, incoming.Bytes, incoming.Lane);
                break;

            case Pending.Outgoing outgoing:
                _inner.Send(outgoing.Peer, outgoing.Bytes, outgoing.Delivery, outgoing.Lane);
                break;
        }
    }

    private long Delay(bool jitter)
    {
        var delay = _conditions.Latency;
        if (jitter && _conditions.Jitter > TimeSpan.Zero)
        {
            delay += _conditions.Jitter * _random.NextDouble();
        }

        return _time.GetTimestamp() + (long)(delay.TotalSeconds * _time.TimestampFrequency);
    }

    /// <summary>
    ///     A due time with jitter, but never earlier than the previous ordered message on the same lane, so jitter
    ///     doesn't reorder what the real transport promises to keep in order.
    /// </summary>
    private long OrderedDueAt(Dictionary<(PeerId, byte), long> last, PeerId peer, byte lane, bool ordered)
    {
        var dueAt = Delay(true);
        if (!ordered)
        {
            return dueAt;
        }

        var key = (peer, lane);
        if (last.TryGetValue(key, out var previous) && previous > dueAt)
        {
            dueAt = previous;
        }

        last[key] = dueAt;
        return dueAt;
    }

    private bool Lost()
    {
        return _conditions.PacketLoss > 0 && _random.NextDouble() < _conditions.PacketLoss;
    }

    private void ClearOrdering(PeerId peer)
    {
        foreach (var key in _lastReliableIncoming.Keys.Where(k => k.Item1 == peer).ToList())
        {
            _lastReliableIncoming.Remove(key);
        }

        foreach (var key in _lastReliableOutgoing.Keys.Where(k => k.Item1 == peer).ToList())
        {
            _lastReliableOutgoing.Remove(key);
        }
    }

    private void Enqueue(Pending pending, long dueAt)
    {
        _queue.Enqueue(pending, (dueAt, _order++));
    }

    private abstract record Pending
    {
        public sealed record Connected(PeerId Peer) : Pending;

        public sealed record Disconnected(PeerId Peer, DisconnectReason Reason) : Pending;

        public sealed record Incoming(PeerId From, byte[] Bytes, byte Lane) : Pending;

        public sealed record Outgoing(PeerId Peer, byte[] Bytes, Delivery Delivery, byte Lane) : Pending;
    }
}
