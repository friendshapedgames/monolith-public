using FriendShapedMultiplayer.Messages;

namespace FriendShapedMultiplayer;

/// <summary>
///     A connection as seen from the local machine. On the host, every client gets its own id (1, 2, ...). On a client
///     the only connection is the host, which is always <see cref="Host" />.
/// </summary>
/// <remarks>
///     Not a player identity: bans, names and avatars are keyed on the platform user id instead.
/// </remarks>
[NetSerializable]
public readonly partial record struct PeerId(ushort Value) : IComparable<PeerId>
{
    public static readonly PeerId Host = new(0);

    public bool IsHost => Value == 0;

    public int CompareTo(PeerId other)
    {
        return Value.CompareTo(other.Value);
    }

    public override string ToString()
    {
        return IsHost ? "Peer(Host)" : $"Peer({Value})";
    }
}
