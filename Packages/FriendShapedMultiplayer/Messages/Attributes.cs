namespace FriendShapedMultiplayer.Messages;

// The FriendShapedGenerators package finds these by their full names; renaming or moving them breaks generation.

/// <summary>
///     Marks a <c>partial struct</c> as a wire message. The generator implements <see cref="INetMessage{TSelf}" />,
///     writing every public field and settable/init property in declaration order.
/// </summary>
/// <remarks>
///     Ids are permanent: never reuse or renumber one. 0 to 999 are reserved for FriendShapedMultiplayer itself;
///     games use 1000 and up.
/// </remarks>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class NetMessageAttribute : Attribute
{
    public NetMessageAttribute(ushort id)
    {
        Id = id;
    }

    public ushort Id { get; }

    public Delivery Delivery { get; set; } = Delivery.Reliable;

    /// <summary>
    ///     Who may send this message. <see cref="MessageAuthority.HostOnly" /> messages from anyone else are dropped
    ///     before any handler sees them.
    /// </summary>
    public MessageAuthority From { get; set; } = MessageAuthority.Anyone;
}

public enum MessageAuthority : byte
{
    Anyone,
    HostOnly
}

/// <summary>
///     Marks a <c>partial struct</c> that can be a field of a message but isn't sent on its own (no id). The generator
///     implements <see cref="INetSerializable{TSelf}" />.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class NetSerializableAttribute : Attribute
{
}

/// <summary>
///     Rejects incoming messages where this string (in characters) or collection (in elements) is longer than
///     <see cref="Max" />. Use on anything a client can send, so one client can't flood everyone.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class NetMaxLengthAttribute : Attribute
{
    public NetMaxLengthAttribute(int max)
    {
        Max = max;
    }

    public int Max { get; }
}

/// <summary>
///     Leaves a field or property off the wire. It arrives as its default value.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false)]
public sealed class NetIgnoreAttribute : Attribute
{
}
