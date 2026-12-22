namespace FriendShapedMultiplayer.Transport.Loopback;

/// <summary>
///     In-process transport for tests and for running several peers in one process. Behaves like a real transport as
///     far as callers can tell: connects, disconnects and payloads all show up later, from <see cref="Poll" />, after
///     the network's simulated latency.
/// </summary>
public sealed class LoopbackTransport : ITransport
{
    public const string DefaultHostName = "host";

    private readonly string _hostName;
    private readonly PlatformUserId? _identity;
    private readonly PriorityQueue<Pending, (long DeliverAt, long Order)> _inbox = new();

    // One entry per connection, from the moment it's accepted (so Send works before PeerConnected fires) until its
    // PeerDisconnected is raised. Closing locally removes the entry at once.
    private readonly Dictionary<PeerId, Link> _links = new();

    private readonly LoopbackNetwork _network;

    // Peers whose PeerConnected has been raised and whose PeerDisconnected hasn't
    private readonly HashSet<PeerId> _reported = new();

    private HostOptions? _hostOptions;
    private ushort _nextClientId = 1;
    private long _nextOrder;

    /// <param name="network">The shared in-memory network.</param>
    /// <param name="hostName">The name this transport registers under if it hosts.</param>
    /// <param name="identity">
    ///     Who this transport vouches for to the other end (like Steam does), or null to vouch for nobody (like a
    ///     direct connection).
    /// </param>
    public LoopbackTransport(LoopbackNetwork network, string hostName = DefaultHostName,
        PlatformUserId? identity = null)
    {
        _network = network;
        _hostName = hostName;
        _identity = identity;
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
        _network.RegisterHost(_hostName, this);
        _hostOptions = options;
        State = TransportState.Hosting;
    }

    public void Connect(ConnectTarget target)
    {
        if (target is not LoopbackTarget loopbackTarget)
        {
            throw new ArgumentException($"{nameof(LoopbackTransport)} can't connect to a {target.GetType().Name}",
                nameof(target));
        }

        RequireIdle();
        State = TransportState.Connecting;

        var connectionId = _network.NewConnectionId();
        var host = _network.FindHost(loopbackTarget.HostName);
        var clientIdOnHost = host?.AcceptIncoming(this, connectionId);

        if (host == null || clientIdOnHost == null)
        {
            // A dead link stands in for the attempt, so the failure is delivered (and Connecting ends) like any
            // other disconnect
            _links[PeerId.Host] = new Link(this, PeerId.Host, connectionId) { IsClosed = true };
            var reason = host == null ? DisconnectReason.ConnectionFailed : DisconnectReason.HostFull;
            Enqueue(new Pending.Disconnected(PeerId.Host, connectionId, reason), 2);
            return;
        }

        _links[PeerId.Host] = new Link(host, clientIdOnHost.Value, connectionId);
        // Round trip: our request reaches the host, then its acceptance comes back
        Enqueue(new Pending.Connected(PeerId.Host, connectionId), 2);
    }

    public void Disconnect(PeerId peer, DisconnectReason reason)
    {
        if (!_links.Remove(peer, out var link))
        {
            return;
        }

        if (!link.IsClosed)
        {
            link.Remote.OnRemoteClosed(link.MyIdOnRemote, link.ConnectionId, reason);
        }

        // Bookkeeping happens now, so the transport is immediately reusable; only the event waits for Poll
        var wasReported = _reported.Remove(peer);
        var isClientLosingHost = !IsHost && peer.IsHost;
        if (isClientLosingHost)
        {
            State = TransportState.Idle;
        }

        if (wasReported || isClientLosingHost)
        {
            Enqueue(new Pending.LocalDisconnectNotice(peer, reason), 0);
        }
    }

    public void Shutdown()
    {
        var reason = IsHost ? DisconnectReason.Shutdown : DisconnectReason.Requested;
        foreach (var peer in _links.Keys.ToList())
        {
            Disconnect(peer, reason);
        }

        if (IsHost)
        {
            _network.UnregisterHost(_hostName, this);
        }

        _hostOptions = null;
        State = TransportState.Idle;
    }

    public bool Send(PeerId peer, ReadOnlySpan<byte> payload, Delivery delivery, byte lane = 0)
    {
        if (!_links.TryGetValue(peer, out var link) || link.IsClosed)
        {
            return false;
        }

        uint sequence = 0;
        if (delivery == Delivery.UnreliableSequenced)
        {
            sequence = link.NextSequence(lane);
        }

        if (delivery != Delivery.Reliable && _network.RollUnreliableLoss())
        {
            // Lost on the wire, but as far as the sender knows it went out fine
            return true;
        }

        link.Remote.Enqueue(
            new Pending.Payload(link.MyIdOnRemote, link.ConnectionId, payload.ToArray(), lane, delivery, sequence), 1);
        return true;
    }

    public void Poll()
    {
        var now = _network.Now;
        while (_inbox.TryPeek(out var pending, out var priority) && priority.DeliverAt <= now)
        {
            _inbox.Dequeue();
            Deliver(pending);
        }
    }

    public void Dispose()
    {
        Shutdown();
    }

    public PlatformUserId? GetVerifiedUser(PeerId peer)
    {
        return _links.TryGetValue(peer, out var link) ? link.Remote._identity : null;
    }

    private void Deliver(Pending pending)
    {
        switch (pending)
        {
            case Pending.Connected connected:
            {
                var link = CurrentLink(connected.Peer, connected.ConnectionId);
                if (link == null || link.IsClosed || !_reported.Add(connected.Peer))
                {
                    return;
                }

                if (State == TransportState.Connecting)
                {
                    State = TransportState.Connected;
                }

                PeerConnected?.Invoke(connected.Peer);
                break;
            }

            case Pending.Disconnected disconnected:
            {
                if (CurrentLink(disconnected.Peer, disconnected.ConnectionId) == null)
                {
                    return;
                }

                _links.Remove(disconnected.Peer);
                var wasReported = _reported.Remove(disconnected.Peer);
                var isClientLosingHost = !IsHost && disconnected.Peer.IsHost;
                if (isClientLosingHost)
                {
                    State = TransportState.Idle;
                }

                // A client always hears about its host connection ending, even one that never finished connecting.
                // A host doesn't care about clients that left before they arrived.
                if (wasReported || isClientLosingHost)
                {
                    PeerDisconnected?.Invoke(disconnected.Peer, disconnected.Reason);
                }

                break;
            }

            case Pending.LocalDisconnectNotice notice:
                PeerDisconnected?.Invoke(notice.Peer, notice.Reason);
                break;

            case Pending.Payload payload:
            {
                // Still delivered after the sender closed (it was sent first), but never to a newer connection or
                // before PeerConnected
                var link = CurrentLink(payload.From, payload.ConnectionId);
                if (link == null || !_reported.Contains(payload.From))
                {
                    return;
                }

                if (payload.Delivery == Delivery.UnreliableSequenced && !link.AcceptSequence(payload.Lane,
                        payload.Sequence))
                {
                    return;
                }

                PayloadReceived?.Invoke(payload.From, payload.Bytes, payload.Lane);
                break;
            }
        }
    }

    private Link? CurrentLink(PeerId peer, long connectionId)
    {
        return _links.TryGetValue(peer, out var link) && link.ConnectionId == connectionId ? link : null;
    }

    /// <returns>The id the host gave this client, or null if the host is full or not hosting.</returns>
    private PeerId? AcceptIncoming(LoopbackTransport client, long connectionId)
    {
        if (!IsHost || _hostOptions == null || _links.Count >= _hostOptions.MaxClients)
        {
            return null;
        }

        var id = AllocateClientId();
        _links[id] = new Link(client, PeerId.Host, connectionId);
        Enqueue(new Pending.Connected(id, connectionId), 1);
        return id;
    }

    private PeerId AllocateClientId()
    {
        // Ids aren't reused right away, so stray traffic for a departed client can't be mistaken for a new one
        while (true)
        {
            var candidate = new PeerId(_nextClientId);
            _nextClientId = _nextClientId == ushort.MaxValue ? (ushort)1 : (ushort)(_nextClientId + 1);
            if (!_links.ContainsKey(candidate))
            {
                return candidate;
            }
        }
    }

    private void OnRemoteClosed(PeerId peer, long connectionId, DisconnectReason reason)
    {
        var link = CurrentLink(peer, connectionId);
        if (link == null || link.IsClosed)
        {
            return;
        }

        // Stays in _links (and ConnectedPeers) until the news arrives, but can't be sent on anymore
        link.IsClosed = true;
        Enqueue(new Pending.Disconnected(peer, connectionId, reason), 1);
    }

    private void Enqueue(Pending pending, int hops)
    {
        _inbox.Enqueue(pending, (_network.DeliveryTime(hops), _nextOrder++));
    }

    private void RequireIdle()
    {
        if (State != TransportState.Idle)
        {
            throw new InvalidOperationException($"Transport is already {State}; call Shutdown first");
        }
    }

    private sealed class Link
    {
        private readonly Dictionary<byte, uint> _lastSequenceReceived = new();
        private readonly Dictionary<byte, uint> _lastSequenceSent = new();

        /// <param name="remote">The transport on the other end.</param>
        /// <param name="myIdOnRemote">How the other end refers to us.</param>
        /// <param name="connectionId">Shared by both ends of this one connection.</param>
        public Link(LoopbackTransport remote, PeerId myIdOnRemote, long connectionId)
        {
            Remote = remote;
            MyIdOnRemote = myIdOnRemote;
            ConnectionId = connectionId;
        }

        public LoopbackTransport Remote { get; }
        public PeerId MyIdOnRemote { get; }
        public long ConnectionId { get; }

        /// <summary>
        ///     The other end has closed; we're waiting for that news to be delivered.
        /// </summary>
        public bool IsClosed { get; set; }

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

    private abstract record Pending
    {
        public sealed record Connected(PeerId Peer, long ConnectionId) : Pending;

        public sealed record Disconnected(PeerId Peer, long ConnectionId, DisconnectReason Reason) : Pending;

        /// <summary>
        ///     We closed it ourselves; state is already updated and only the event is left to raise.
        /// </summary>
        public sealed record LocalDisconnectNotice(PeerId Peer, DisconnectReason Reason) : Pending;

        public sealed record Payload(
            PeerId From,
            long ConnectionId,
            byte[] Bytes,
            byte Lane,
            Delivery Delivery,
            uint Sequence) : Pending;
    }
}
