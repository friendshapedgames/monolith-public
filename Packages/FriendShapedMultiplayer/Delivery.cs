namespace FriendShapedMultiplayer;

public enum Delivery : byte
{
    /// <summary>
    ///     Always arrives, in the order sent (per lane). Large payloads are split and reassembled by the transport.
    /// </summary>
    Reliable,

    /// <summary>
    ///     May be dropped or arrive out of order. Keep payloads under one packet (about 1,200 bytes).
    /// </summary>
    Unreliable,

    /// <summary>
    ///     May be dropped, and anything older than the newest payload already received (per lane) is discarded.
    ///     For state that the next update replaces, such as positions.
    /// </summary>
    UnreliableSequenced
}
