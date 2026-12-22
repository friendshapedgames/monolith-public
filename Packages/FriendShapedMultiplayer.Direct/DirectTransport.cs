using FriendShapedMultiplayer.Transport;
using LiteNetLib;
using LnlDeliveryMethod = LiteNetLib.DeliveryMethod;
using LnlDisconnectReason = LiteNetLib.DisconnectReason;
using DisconnectReason = FriendShapedMultiplayer.Transport.DisconnectReason;

namespace FriendShapedMultiplayer.Direct;

public sealed record DirectOptions
{
    /// <summary>
    ///     UDP port the host listens on. 0 picks a free one (see <see cref="DirectTransport.LocalPort" />).
    /// </summary>
    public int Port { get; init; } = 7777;

    /// <summary>
    ///     Clients with a different key are refused before they connect. Set per game so two games' hosts can't be
    ///     joined by each other's clients.
    /// </summary>
    public string ConnectionKey { get; init; } = "FriendShapedMultiplayer";

    /// <summary>
    ///     How long without hearing from the other side before the connection is dropped.
    /// </summary>
    public TimeSpan DisconnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     How many lanes (LiteNetLib channels) a connection has. LiteNetLib allows at most 64.
    /// </summary>
    public byte Lanes { get; init; } = 4;
}

/// <summary>
///     Connect to a direct host at <paramref name="Address" /> (an IP or host name) and <paramref name="Port" />.
/// </summary>
public sealed record DirectTarget(string Address, int Port) : ConnectTarget;

/// <summary>
///     <see cref="ITransport" /> over UDP using LiteNetLib. Peers connect by IP and port; there's no relay or NAT
///     traversal, so across the internet the host must forward its port.
/// </summary>
/// <remarks>
///     LiteNetLib does its networking on its own thread, but its events are queued and only raised from
///     <see cref="Poll" />, so callers still see everything on one thread.
/// </remarks>
public sealed class DirectTransport : ITransport
{
    private readonly EventBasedNetListener _listener = new();
    private readonly Queue<(PeerId Peer, DisconnectReason Reason)> _localDisconnects = new();
    private readonly DirectOptions _options;
    private readonly Dictionary<NetPeer, PeerId> _peerIds = new();
    private readonly Dictionary<PeerId, NetPeer> _peers = new();

    // Host: accepted, but LiteNetLib hasn't reported them connected yet. They count toward the client limit, or a
    // burst of requests handled in one poll could all be let in.
    private readonly HashSet<NetPeer> _pendingClients = new();
    private readonly HashSet<PeerId> _reported = new();

    private HostOptions? _hostOptions;
    private NetManager? _manager;
    private ushort _nextClientId = 1;
    private bool _stopWhenIdle;

    public DirectTransport(DirectOptions? options = null)
    {
        _options = options ?? new DirectOptions();
        _listener.ConnectionRequestEvent += OnConnectionRequest;
        _listener.PeerConnectedEvent += OnPeerConnected;
        _listener.PeerDisconnectedEvent += OnPeerDisconnected;
        _listener.NetworkReceiveEvent += OnNetworkReceive;
    }

    /// <summary>
    ///     The UDP port actually in use, or 0 when stopped. Useful when hosting on port 0.
    /// </summary>
    public int LocalPort => _manager?.LocalPort ?? 0;

    public TransportState State { get; private set; } = TransportState.Idle;

    public bool IsHost => State == TransportState.Hosting;

    public IReadOnlyCollection<PeerId> ConnectedPeers => _reported;

    public event PeerConnectedHandler? PeerConnected;
    public event PeerDisconnectedHandler? PeerDisconnected;
    public event PayloadReceivedHandler? PayloadReceived;

    /// <exception cref="InvalidOperationException">The port couldn't be opened, usually because it's in use.</exception>
    public void StartHost(HostOptions options)
    {
        RequireIdle();
        var manager = CreateManager();
        if (!manager.Start(_options.Port))
        {
            throw new InvalidOperationException(
                $"Couldn't listen on UDP port {_options.Port}. Is another host already running on this machine?");
        }

        _manager = manager;
        _hostOptions = options;
        State = TransportState.Hosting;
    }

    public void Connect(ConnectTarget target)
    {
        if (target is not DirectTarget directTarget)
        {
            throw new ArgumentException($"{nameof(DirectTransport)} can't connect to a {target.GetType().Name}",
                nameof(target));
        }

        RequireIdle();
        var manager = CreateManager();
        if (!manager.Start())
        {
            throw new InvalidOperationException("Couldn't open a UDP socket");
        }

        _manager = manager;
        State = TransportState.Connecting;

        var peer = manager.Connect(directTarget.Address, directTarget.Port, _options.ConnectionKey);
        if (peer == null)
        {
            // LiteNetLib refuses up front if it's already connected to that address; treat it like any failure
            _localDisconnects.Enqueue((PeerId.Host, DisconnectReason.ConnectionFailed));
            State = TransportState.Idle;
            _stopWhenIdle = true;
            return;
        }

        Map(peer, PeerId.Host);
    }

    public void Disconnect(PeerId peer, DisconnectReason reason)
    {
        if (!_peers.TryGetValue(peer, out var netPeer))
        {
            return;
        }

        Unmap(netPeer, peer);
        // The reason rides along in the disconnect packet, so the other side gets it even though it isn't a message
        _manager?.DisconnectPeer(netPeer, [(byte)reason]);

        var wasReported = _reported.Remove(peer);
        var isClientLosingHost = !IsHost && peer.IsHost;
        if (isClientLosingHost)
        {
            State = TransportState.Idle;
            _stopWhenIdle = true;
        }

        if (wasReported || isClientLosingHost)
        {
            _localDisconnects.Enqueue((peer, reason));
        }
    }

    public void Shutdown()
    {
        var reason = IsHost ? DisconnectReason.Shutdown : DisconnectReason.Requested;
        foreach (var peer in _peers.Keys.ToList())
        {
            Disconnect(peer, reason);
        }

        StopManager();
        _hostOptions = null;
        State = TransportState.Idle;
    }

    public bool Send(PeerId peer, ReadOnlySpan<byte> payload, Delivery delivery, byte lane = 0)
    {
        if (!_peers.TryGetValue(peer, out var netPeer) || netPeer.ConnectionState != ConnectionState.Connected)
        {
            return false;
        }

        if (lane >= _options.Lanes)
        {
            throw new ArgumentOutOfRangeException(nameof(lane), lane,
                $"Only {_options.Lanes} lanes are configured (see {nameof(DirectOptions)}.{nameof(DirectOptions.Lanes)})");
        }

        netPeer.Send(payload, lane, ToLiteNetLib(delivery));
        return true;
    }

    public void Poll()
    {
        while (_localDisconnects.TryDequeue(out var local))
        {
            PeerDisconnected?.Invoke(local.Peer, local.Reason);
        }

        _manager?.PollEvents();

        // Deferred so the disconnect packet has gone out before the socket closes
        if (_stopWhenIdle && State == TransportState.Idle)
        {
            StopManager();
        }
    }

    public void Dispose()
    {
        Shutdown();
    }

    /// <summary>
    ///     Always null: anyone can claim any identity over a direct connection.
    /// </summary>
    public PlatformUserId? GetVerifiedUser(PeerId peer)
    {
        return null;
    }

    private NetManager CreateManager()
    {
        return new NetManager(_listener)
        {
            AutoRecycle = true,
            ChannelsCount = _options.Lanes,
            DisconnectTimeout = (int)_options.DisconnectTimeout.TotalMilliseconds
        };
    }

    private void StopManager()
    {
        _stopWhenIdle = false;
        _manager?.Stop();
        _manager = null;
        _peers.Clear();
        _peerIds.Clear();
        _pendingClients.Clear();
        _reported.Clear();
    }

    private void OnConnectionRequest(ConnectionRequest request)
    {
        if (!IsHost || _hostOptions == null || _peers.Count + _pendingClients.Count >= _hostOptions.MaxClients)
        {
            request.Reject([(byte)DisconnectReason.HostFull]);
            return;
        }

        // A wrong key is rejected without data (null here), which the client reports as ConnectionFailed
        if (request.AcceptIfKey(_options.ConnectionKey) is { } accepted)
        {
            _pendingClients.Add(accepted);
        }
    }

    private void OnPeerConnected(NetPeer netPeer)
    {
        PeerId peer;
        if (IsHost)
        {
            _pendingClients.Remove(netPeer);
            peer = AllocateClientId();
            Map(netPeer, peer);
        }
        else if (!_peerIds.TryGetValue(netPeer, out peer))
        {
            return;
        }
        else
        {
            State = TransportState.Connected;
        }

        if (_reported.Add(peer))
        {
            PeerConnected?.Invoke(peer);
        }
    }

    private void OnPeerDisconnected(NetPeer netPeer, DisconnectInfo info)
    {
        _pendingClients.Remove(netPeer);

        // Unknown means we closed it ourselves (already reported) or it never finished connecting to us
        if (!_peerIds.TryGetValue(netPeer, out var peer))
        {
            return;
        }

        Unmap(netPeer, peer);
        var wasReported = _reported.Remove(peer);
        var isClientLosingHost = !IsHost && peer.IsHost;
        if (isClientLosingHost)
        {
            State = TransportState.Idle;
            _stopWhenIdle = true;
        }

        if (wasReported || isClientLosingHost)
        {
            PeerDisconnected?.Invoke(peer, Translate(info));
        }
    }

    private void OnNetworkReceive(NetPeer netPeer, NetPacketReader reader, byte channel, LnlDeliveryMethod method)
    {
        if (_peerIds.TryGetValue(netPeer, out var peer) && _reported.Contains(peer))
        {
            PayloadReceived?.Invoke(peer, reader.GetRemainingBytesSpan(), channel);
        }
    }

    private static DisconnectReason Translate(DisconnectInfo info)
    {
        // Our own reason code, if the other side sent one
        if (info.AdditionalData is { AvailableBytes: >= 1 } data)
        {
            var code = data.GetRemainingBytesSpan()[0];
            if (Enum.IsDefined(typeof(DisconnectReason), code))
            {
                return (DisconnectReason)code;
            }
        }

        return info.Reason switch
        {
            LnlDisconnectReason.Timeout => DisconnectReason.TimedOut,
            LnlDisconnectReason.RemoteConnectionClose => DisconnectReason.Requested,
            LnlDisconnectReason.DisconnectPeerCalled => DisconnectReason.Requested,
            _ => DisconnectReason.ConnectionFailed
        };
    }

    private static LnlDeliveryMethod ToLiteNetLib(Delivery delivery)
    {
        return delivery switch
        {
            Delivery.Reliable => LnlDeliveryMethod.ReliableOrdered,
            Delivery.Unreliable => LnlDeliveryMethod.Unreliable,
            Delivery.UnreliableSequenced => LnlDeliveryMethod.Sequenced,
            _ => throw new ArgumentOutOfRangeException(nameof(delivery), delivery, null)
        };
    }

    private PeerId AllocateClientId()
    {
        // Ids aren't reused right away, so stray traffic for a departed client can't be mistaken for a new one
        while (true)
        {
            var candidate = new PeerId(_nextClientId);
            _nextClientId = _nextClientId == ushort.MaxValue ? (ushort)1 : (ushort)(_nextClientId + 1);
            if (!_peers.ContainsKey(candidate))
            {
                return candidate;
            }
        }
    }

    private void Map(NetPeer netPeer, PeerId peer)
    {
        _peers[peer] = netPeer;
        _peerIds[netPeer] = peer;
    }

    private void Unmap(NetPeer netPeer, PeerId peer)
    {
        _peers.Remove(peer);
        _peerIds.Remove(netPeer);
    }

    private void RequireIdle()
    {
        if (State != TransportState.Idle)
        {
            throw new InvalidOperationException($"Transport is already {State}; call Shutdown first");
        }
    }
}
