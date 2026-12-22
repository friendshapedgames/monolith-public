namespace FriendShapedMultiplayer.Transport;

public delegate void PeerConnectedHandler(PeerId peer);

public delegate void PeerDisconnectedHandler(PeerId peer, DisconnectReason reason);

/// <summary>
///     The payload span is only valid for the duration of the call; copy it to keep it.
/// </summary>
public delegate void PayloadReceivedHandler(PeerId from, ReadOnlySpan<byte> payload, byte lane);

/// <summary>
///     Moves byte payloads between the host and its clients. Knows nothing about messages, lobbies or players.
/// </summary>
/// <remarks>
///     <para>
///         Topology is a star: the host is connected to every client, and each client is connected only to the host.
///         Anything a client means for another client goes through the host.
///     </para>
///     <para>
///         Not thread-safe. Call everything, including <see cref="Poll" />, from one thread (the game's main thread).
///         Events are only ever raised from inside <see cref="Poll" />.
///     </para>
/// </remarks>
public interface ITransport : IDisposable
{
    TransportState State { get; }

    bool IsHost { get; }

    /// <summary>
    ///     Peers whose connection has been reported through <see cref="PeerConnected" /> and not yet through
    ///     <see cref="PeerDisconnected" />. A client has at most one: <see cref="PeerId.Host" />.
    /// </summary>
    IReadOnlyCollection<PeerId> ConnectedPeers { get; }

    void StartHost(HostOptions options);

    /// <summary>
    ///     Begins connecting to a host. Success raises <see cref="PeerConnected" /> for <see cref="PeerId.Host" />;
    ///     failure raises <see cref="PeerDisconnected" /> for it with <see cref="DisconnectReason.ConnectionFailed" />.
    /// </summary>
    void Connect(ConnectTarget target);

    /// <summary>
    ///     Closes one connection. The remote side is told <paramref name="reason" />.
    ///     <see cref="PeerDisconnected" /> is raised locally on the next <see cref="Poll" />.
    /// </summary>
    /// <param name="peer">The connection to close.</param>
    /// <param name="reason">Passed to the remote side's <see cref="PeerDisconnected" />.</param>
    void Disconnect(PeerId peer, DisconnectReason reason);

    /// <summary>
    ///     Closes every connection and stops hosting. The transport can be started again afterwards.
    /// </summary>
    void Shutdown();

    /// <summary>
    ///     Queues a payload. The bytes are copied before this returns.
    /// </summary>
    /// <param name="peer">Destination connection.</param>
    /// <param name="payload">Bytes to send.</param>
    /// <param name="delivery">Reliability and ordering guarantee.</param>
    /// <param name="lane">
    ///     Independent ordering stream, so a big reliable payload on one lane doesn't hold up another lane.
    /// </param>
    /// <returns>False if there is no open connection to <paramref name="peer" />.</returns>
    bool Send(PeerId peer, ReadOnlySpan<byte> payload, Delivery delivery, byte lane = 0);

    /// <summary>
    ///     Processes incoming traffic and raises events. Call once per frame.
    /// </summary>
    void Poll();

    /// <summary>
    ///     Who is on the other end of a connection, if the transport can vouch for it (Steam authenticates every
    ///     connection; a direct IP connection can't). The session rejects players who claim to be someone else.
    /// </summary>
    /// <returns>Null when the transport doesn't know, or the peer isn't connected.</returns>
    PlatformUserId? GetVerifiedUser(PeerId peer);

    event PeerConnectedHandler? PeerConnected;
    event PeerDisconnectedHandler? PeerDisconnected;
    event PayloadReceivedHandler? PayloadReceived;
}

public enum TransportState
{
    Idle,
    Hosting,
    Connecting,
    Connected
}
