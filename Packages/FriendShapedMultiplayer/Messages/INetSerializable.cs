namespace FriendShapedMultiplayer.Messages;

/// <summary>
///     Implemented by the generator for <see cref="NetSerializableAttribute" /> and <see cref="NetMessageAttribute" />
///     structs. Don't implement by hand unless a type needs a custom encoding.
/// </summary>
public interface INetSerializable<TSelf> where TSelf : INetSerializable<TSelf>
{
    void Write(NetWriter writer);

    /// <summary>
    ///     Reads a value written by <see cref="Write" />. On bad input this returns garbage and sets
    ///     <see cref="NetReader.Failed" /> rather than throwing; check it before using the result.
    /// </summary>
    static abstract TSelf Read(ref NetReader reader);
}

/// <summary>
///     A <see cref="INetSerializable{TSelf}" /> that can be sent on its own through a <see cref="MessageHub" />.
/// </summary>
public interface INetMessage<TSelf> : INetSerializable<TSelf> where TSelf : INetMessage<TSelf>
{
    static abstract ushort MessageId { get; }

    static abstract Delivery MessageDelivery { get; }

    static virtual MessageAuthority Authority => MessageAuthority.Anyone;
}
