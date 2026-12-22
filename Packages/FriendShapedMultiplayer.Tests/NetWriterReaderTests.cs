using FriendShapedMultiplayer.Messages;

namespace FriendShapedMultiplayer.Tests;

public class NetWriterReaderTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(-1L)]
    [InlineData(63L)]
    [InlineData(-64L)]
    [InlineData(64L)]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    public void SignedVarintsRoundTrip(long value)
    {
        var writer = new NetWriter();
        writer.WriteInt64(value);

        var reader = new NetReader(writer.WrittenSpan);
        Assert.Equal(value, reader.ReadInt64());
        Assert.False(reader.Failed);
        Assert.Equal(0, reader.Remaining);
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(127UL)]
    [InlineData(128UL)]
    [InlineData(16383UL)]
    [InlineData(16384UL)]
    [InlineData(ulong.MaxValue)]
    public void UnsignedVarintsRoundTrip(ulong value)
    {
        var writer = new NetWriter();
        writer.WriteUInt64(value);

        var reader = new NetReader(writer.WrittenSpan);
        Assert.Equal(value, reader.ReadUInt64());
        Assert.False(reader.Failed);
    }

    [Fact]
    public void SmallValuesTakeOneByte()
    {
        var writer = new NetWriter();
        writer.WriteInt32(-3);
        writer.WriteUInt32(100);
        Assert.Equal(2, writer.Length);
    }

    [Fact]
    public void UnicodeStringsRoundTrip()
    {
        const string text = "héllo wörld 👋 日本語";
        var writer = new NetWriter();
        writer.WriteString(text);
        writer.WriteNullableString(null);
        writer.WriteNullableString(string.Empty);

        var reader = new NetReader(writer.WrittenSpan);
        Assert.Equal(text, reader.ReadString());
        Assert.Null(reader.ReadNullableString());
        Assert.Equal(string.Empty, reader.ReadNullableString());
        Assert.False(reader.Failed);
    }

    [Fact]
    public void TruncatedInputFailsAndStaysFailed()
    {
        var writer = new NetWriter();
        writer.WriteDouble(1.5);

        var reader = new NetReader(writer.WrittenSpan[..5]);
        Assert.Equal(0, reader.ReadDouble());
        Assert.True(reader.Failed);
        Assert.NotNull(reader.FailureReason);

        // Sticky: later reads don't throw, they just return defaults
        Assert.Equal(0, reader.ReadInt32());
        Assert.Equal(string.Empty, reader.ReadString());
    }

    [Fact]
    public void OverlongVarintFails()
    {
        var bytes = Enumerable.Repeat((byte)0x80, 11).ToArray();
        var reader = new NetReader(bytes);
        reader.ReadUInt64();
        Assert.True(reader.Failed);
    }

    [Fact]
    public void ValueTooBigForTypeFails()
    {
        var writer = new NetWriter();
        writer.WriteInt64((long)int.MaxValue + 1);

        var reader = new NetReader(writer.WrittenSpan);
        reader.ReadInt32();
        Assert.True(reader.Failed);
    }

    [Fact]
    public void InvalidBoolFails()
    {
        var reader = new NetReader(new byte[] { 2 });
        reader.ReadBool();
        Assert.True(reader.Failed);
    }

    [Fact]
    public void ForgedLengthFailsWithoutAllocating()
    {
        // Claims a 2 GB string in a 5 byte payload
        var writer = new NetWriter();
        writer.WriteCount(int.MaxValue);

        var reader = new NetReader(writer.WrittenSpan);
        Assert.Equal(string.Empty, reader.ReadString());
        Assert.True(reader.Failed);
    }

    [Fact]
    public void StringOverMaxLengthFails()
    {
        var writer = new NetWriter();
        writer.WriteString("12345");

        var ok = new NetReader(writer.WrittenSpan);
        Assert.Equal("12345", ok.ReadString(5));
        Assert.False(ok.Failed);

        var tooLong = new NetReader(writer.WrittenSpan);
        tooLong.ReadString(4);
        Assert.True(tooLong.Failed);
    }

    [Fact]
    public void WriterGrowsAndResets()
    {
        var writer = new NetWriter(16);
        writer.WriteBytes(new byte[1000]);
        Assert.True(writer.Length > 1000);

        writer.Reset();
        Assert.Equal(0, writer.Length);
    }
}
