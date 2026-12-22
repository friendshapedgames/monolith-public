using FriendShapedMultiplayer.Messages;

namespace FriendShapedMultiplayer.Tests;

public enum TestColor : byte
{
    Red,
    Green,
    Blue
}

public enum TestSigned : short
{
    Negative = -5,
    Positive = 7
}

[NetSerializable]
public partial struct TestVec
{
    public float X;
    public float Y;
}

/// <summary>
///     One of every supported member kind.
/// </summary>
[NetMessage(1000)]
public partial struct EverythingMessage
{
    public bool Flag;
    public byte Byte;
    public sbyte SByte;
    public short Short;
    public ushort UShort;
    public int Int;
    public uint UInt;
    public long Long;
    public ulong ULong;
    public float Float;
    public double Double;
    public string Text;
    public string? MaybeText;
    public TestColor Color;
    public TestSigned Signed;
    public int? MaybeInt;
    public byte[] Bytes;
    public byte[]? MaybeBytes;
    public List<int> Numbers;
    public List<string?>? MaybeStrings;
    public TestVec[] Points;
    public List<List<TestVec>> Nested;
    public PeerId Peer;
    public TestVec? MaybeVec;

    [NetIgnore]
    public int Ignored;

    public int Property { get; set; }
    public string InitOnly { get; init; }

    // Getter-only, so not serialized
    public int Computed => Int * 2;
}

[NetMessage(1001)]
public partial struct ChatMessage
{
    public PeerId From;

    [NetMaxLength(16)]
    public string Text;
}

[NetMessage(1002, Delivery = Delivery.Unreliable)]
public partial struct PositionMessage
{
    public TestVec Value;
    public byte[] Padding;
}

[NetMessage(1003)]
public readonly partial record struct RecordMessage(int A, string B);

[NetMessage(1004)]
public partial struct EmptyMessage
{
}

[NetMessage(1005)]
public partial struct BigTextMessage
{
    public string Text;
}

/// <summary>
///     Hand-written (the generator would refuse a duplicate id) to test the hub's runtime duplicate check.
/// </summary>
public struct ClashesWithChat : INetMessage<ClashesWithChat>
{
    public static ushort MessageId => 1001;
    public static Delivery MessageDelivery => Delivery.Reliable;

    public void Write(NetWriter writer)
    {
    }

    public static ClashesWithChat Read(ref NetReader reader)
    {
        return default;
    }
}
