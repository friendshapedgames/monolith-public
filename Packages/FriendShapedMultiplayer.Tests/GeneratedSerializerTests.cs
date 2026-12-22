using FriendShapedMultiplayer.Messages;

namespace FriendShapedMultiplayer.Tests;

public class GeneratedSerializerTests
{
    [Fact]
    public void EveryMemberKindRoundTrips()
    {
        var original = new EverythingMessage
        {
            Flag = true,
            Byte = 200,
            SByte = -100,
            Short = -30000,
            UShort = 60000,
            Int = -123456,
            UInt = 4000000000,
            Long = long.MinValue,
            ULong = ulong.MaxValue,
            Float = 1.25f,
            Double = -9.5,
            Text = "hello",
            MaybeText = null,
            Color = TestColor.Blue,
            Signed = TestSigned.Negative,
            MaybeInt = 42,
            Bytes = [1, 2, 3],
            MaybeBytes = null,
            Numbers = [1, -2, 300],
            MaybeStrings = ["a", null, "c"],
            Points = [new TestVec { X = 1, Y = 2 }, new TestVec { X = -3, Y = 4.5f }],
            Nested = [[new TestVec { X = 7 }], [], [new TestVec { Y = 8 }, new TestVec { X = 9, Y = 10 }]],
            Peer = new PeerId(3),
            MaybeVec = new TestVec { X = 11, Y = 12 },
            Ignored = 99,
            Property = 5,
            InitOnly = "init"
        };

        var copy = RoundTrip(original);

        Assert.Equal(original.Flag, copy.Flag);
        Assert.Equal(original.Byte, copy.Byte);
        Assert.Equal(original.SByte, copy.SByte);
        Assert.Equal(original.Short, copy.Short);
        Assert.Equal(original.UShort, copy.UShort);
        Assert.Equal(original.Int, copy.Int);
        Assert.Equal(original.UInt, copy.UInt);
        Assert.Equal(original.Long, copy.Long);
        Assert.Equal(original.ULong, copy.ULong);
        Assert.Equal(original.Float, copy.Float);
        Assert.Equal(original.Double, copy.Double);
        Assert.Equal(original.Text, copy.Text);
        Assert.Null(copy.MaybeText);
        Assert.Equal(original.Color, copy.Color);
        Assert.Equal(original.Signed, copy.Signed);
        Assert.Equal(original.MaybeInt, copy.MaybeInt);
        Assert.Equal(original.Bytes, copy.Bytes);
        Assert.Null(copy.MaybeBytes);
        Assert.Equal(original.Numbers, copy.Numbers);
        Assert.Equal(original.MaybeStrings, copy.MaybeStrings);
        Assert.Equal(original.Points, copy.Points);
        Assert.Equal(original.Nested.Count, copy.Nested.Count);
        for (var i = 0; i < original.Nested.Count; i++)
        {
            Assert.Equal(original.Nested[i], copy.Nested[i]);
        }

        Assert.Equal(original.Peer, copy.Peer);
        Assert.Equal(original.MaybeVec, copy.MaybeVec);
        Assert.Equal(0, copy.Ignored);
        Assert.Equal(original.Property, copy.Property);
        Assert.Equal(original.InitOnly, copy.InitOnly);
    }

    [Fact]
    public void NullsInNonNullableMembersArriveEmpty()
    {
        // default(T) leaves reference members null even where the type says they can't be
        var copy = RoundTrip(default(EverythingMessage));

        Assert.Equal(string.Empty, copy.Text);
        Assert.Empty(copy.Bytes);
        Assert.Empty(copy.Numbers);
        Assert.Empty(copy.Points);
        Assert.Null(copy.MaybeStrings);
        Assert.Null(copy.MaybeInt);
        Assert.Null(copy.MaybeVec);
    }

    [Fact]
    public void ReadonlyRecordStructRoundTrips()
    {
        var copy = RoundTrip(new RecordMessage(-7, "record"));
        Assert.Equal(new RecordMessage(-7, "record"), copy);
    }

    [Fact]
    public void EmptyMessageIsJustTheHeader()
    {
        var bytes = MessageHub.Serialize(new EmptyMessage());
        Assert.Equal(2, bytes.Length);
        Assert.True(MessageHub.TryDeserialize<EmptyMessage>(bytes, out _, out _));
    }

    [Fact]
    public void AttributeSettingsBecomeStaticMembers()
    {
        Assert.Equal(1002, PositionMessage.MessageId);
        Assert.Equal(Delivery.Unreliable, PositionMessage.MessageDelivery);
        Assert.Equal(Delivery.Reliable, ChatMessage.MessageDelivery);
    }

    [Fact]
    public void MaxLengthIsEnforcedOnRead()
    {
        var bytes = MessageHub.Serialize(new ChatMessage { Text = new string('x', 17) });
        Assert.False(MessageHub.TryDeserialize<ChatMessage>(bytes, out _, out var reason));
        Assert.Contains("limit of 16", reason);
    }

    [Fact]
    public void TrailingBytesAreRejected()
    {
        var bytes = MessageHub.Serialize(new ChatMessage { Text = "hi" }).Append((byte)0).ToArray();
        Assert.False(MessageHub.TryDeserialize<ChatMessage>(bytes, out _, out var reason));
        Assert.Contains("unexpected bytes", reason);
    }

    [Fact]
    public void WrongMessageIdIsRejected()
    {
        var bytes = MessageHub.Serialize(new EmptyMessage());
        Assert.False(MessageHub.TryDeserialize<BigTextMessage>(bytes, out _, out _));
    }

    private static T RoundTrip<T>(T message) where T : INetMessage<T>
    {
        var bytes = MessageHub.Serialize(message);
        Assert.True(MessageHub.TryDeserialize<T>(bytes, out var copy, out var reason), reason);
        return copy;
    }
}
