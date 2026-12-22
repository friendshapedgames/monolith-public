namespace FriendShapedMultiplayer.Transport;

/// <summary>
///     Why a connection ended. Sent over the wire as a byte, so only ever append new values.
/// </summary>
/// <remarks>
///     Transports carry this code as-is; they don't give the session-level values (Kicked, Banned, ...) any meaning of
///     their own.
/// </remarks>
public enum DisconnectReason : byte
{
    /// <summary>
    ///     The other side called <see cref="ITransport.Disconnect" /> without a more specific reason.
    /// </summary>
    Requested,

    /// <summary>
    ///     The other side shut its transport down (for clients: the host stopped hosting).
    /// </summary>
    Shutdown,

    /// <summary>
    ///     Connecting never succeeded (no host at that address, or it refused us).
    /// </summary>
    ConnectionFailed,

    /// <summary>
    ///     The host was full.
    /// </summary>
    HostFull,

    /// <summary>
    ///     Nothing was heard from the other side for too long.
    /// </summary>
    TimedOut,

    /// <summary>
    ///     The host removed this player.
    /// </summary>
    Kicked,

    /// <summary>
    ///     The host removed this player and won't let them back in.
    /// </summary>
    Banned,

    /// <summary>
    ///     The two sides are running different protocol versions or builds.
    /// </summary>
    VersionMismatch,

    /// <summary>
    ///     The same platform user is already in the session.
    /// </summary>
    DuplicateUser,

    /// <summary>
    ///     Connected, but the session handshake didn't finish in time.
    /// </summary>
    HandshakeTimeout,

    /// <summary>
    ///     The player claimed a platform identity the transport says isn't theirs.
    /// </summary>
    IdentityMismatch
}

public sealed record HostOptions
{
    /// <summary>
    ///     Clients beyond this are refused with <see cref="DisconnectReason.HostFull" />. The host itself doesn't count.
    /// </summary>
    public int MaxClients { get; init; } = 7;
}

/// <summary>
///     Where to connect. Each transport defines its own target type (a Steam id, an IP and port, a loopback name) and
///     rejects the others.
/// </summary>
public abstract record ConnectTarget;
