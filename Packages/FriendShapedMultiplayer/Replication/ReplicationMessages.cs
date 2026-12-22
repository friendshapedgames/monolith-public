using FriendShapedMultiplayer.Messages;

namespace FriendShapedMultiplayer.Replication;

// Core's reserved id range is 0-999; replication uses 20-39.

/// <summary>
///     States of several bodies at one moment. Host to clients: everything the host simulates that's moving. Holder to
///     host: what it's holding, which the host passes on to everyone else untouched.
/// </summary>
[NetMessage(20, Delivery = Delivery.Unreliable)]
internal partial struct BodySnapshotMessage
{
    /// <summary>
    ///     Whose simulation the states came from: the host, or a holder whose snapshot the host is passing on. The host
    ///     ignores this on what it receives and uses the sender.
    /// </summary>
    public PeerId Origin;

    /// <summary>
    ///     Session time the states were true at, as stamped by <see cref="Origin" />.
    /// </summary>
    public double Time;

    public List<NetBodyState> Bodies;
}

/// <summary>
///     Every body, including sleeping ones, sent reliably to a player who just joined.
/// </summary>
[NetMessage(21, From = MessageAuthority.HostOnly)]
internal partial struct FullBodySnapshotMessage
{
    public double Time;
    public List<NetBodyState> Bodies;
}

[NetMessage(22)]
internal partial struct ClaimRequestMessage
{
    public NetEntityId Entity;
}

/// <summary>
///     The holder letting go, with the state the host should continue simulating from (a throw keeps its velocity).
/// </summary>
[NetMessage(23)]
internal partial struct ReleaseRequestMessage
{
    public double Time;
    public NetBodyState Final;
}

/// <summary>
///     Who holds a body now (null: nobody, so the host simulates it), and where it was at that moment. Also how a
///     claim is refused: the requester hears that someone else still holds it.
/// </summary>
[NetMessage(24, From = MessageAuthority.HostOnly)]
internal partial struct HolderChangedMessage
{
    public PeerId? Holder;
    public double Time;
    public NetBodyState State;
}
