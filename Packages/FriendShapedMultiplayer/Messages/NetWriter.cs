using System.Buffers.Binary;
using System.Text;

namespace FriendShapedMultiplayer.Messages;

/// <summary>
///     Appends values to a growable buffer in the wire format. Reuse one instance (call <see cref="Reset" />) so
///     sending doesn't allocate.
/// </summary>
/// <remarks>
///     <para>Integers are varints (zig-zag for signed types), so small values take one byte.</para>
///     <para>Strings and collections are prefixed with their length; nullable ones store length + 1, with 0 for null.</para>
///     <para>Floats are raw little-endian.</para>
/// </remarks>
public sealed class NetWriter
{
    private byte[] _buffer;

    public NetWriter(int initialCapacity = 256)
    {
        _buffer = new byte[Math.Max(16, initialCapacity)];
    }

    public int Length { get; private set; }

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, Length);

    public void Reset()
    {
        Length = 0;
    }

    public byte[] ToArray()
    {
        return WrittenSpan.ToArray();
    }

    public void WriteBool(bool value)
    {
        WriteByte(value ? (byte)1 : (byte)0);
    }

    public void WriteByte(byte value)
    {
        Reserve(1)[0] = value;
    }

    public void WriteSByte(sbyte value)
    {
        WriteByte((byte)value);
    }

    public void WriteInt16(short value)
    {
        WriteInt64(value);
    }

    public void WriteUInt16(ushort value)
    {
        WriteUInt64(value);
    }

    public void WriteInt32(int value)
    {
        WriteInt64(value);
    }

    public void WriteUInt32(uint value)
    {
        WriteUInt64(value);
    }

    public void WriteInt64(long value)
    {
        // Zig-zag: 0, -1, 1, -2, ... become 0, 1, 2, 3, ... so small negatives stay small
        WriteUInt64((ulong)((value << 1) ^ (value >> 63)));
    }

    public void WriteUInt64(ulong value)
    {
        while (value >= 0x80)
        {
            WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        WriteByte((byte)value);
    }

    public void WriteSingle(float value)
    {
        BinaryPrimitives.WriteSingleLittleEndian(Reserve(4), value);
    }

    public void WriteDouble(double value)
    {
        BinaryPrimitives.WriteDoubleLittleEndian(Reserve(8), value);
    }

    /// <summary>
    ///     Fixed two bytes rather than a varint. Used for the message id header so it can be peeked at a known offset.
    /// </summary>
    public void WriteFixedUInt16(ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), value);
    }

    /// <summary>
    ///     Fixed four bytes, for packed bit fields that would grow as a varint.
    /// </summary>
    public void WriteFixedUInt32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);
    }

    /// <summary>
    ///     A null string is written as empty. Use <see cref="WriteNullableString" /> to keep the difference.
    /// </summary>
    public void WriteString(string? value)
    {
        value ??= string.Empty;
        var byteCount = Encoding.UTF8.GetByteCount(value);
        WriteCount(byteCount);
        Encoding.UTF8.GetBytes(value, Reserve(byteCount));
    }

    public void WriteNullableString(string? value)
    {
        if (value == null)
        {
            WriteNullableCount(null);
            return;
        }

        var byteCount = Encoding.UTF8.GetByteCount(value);
        WriteNullableCount(byteCount);
        Encoding.UTF8.GetBytes(value, Reserve(byteCount));
    }

    public void WriteBytes(ReadOnlySpan<byte> value)
    {
        WriteCount(value.Length);
        value.CopyTo(Reserve(value.Length));
    }

    public void WriteNullableBytes(byte[]? value)
    {
        WriteNullableCount(value?.Length);
        value?.CopyTo(Reserve(value.Length));
    }

    /// <summary>
    ///     Length prefix for a collection or string.
    /// </summary>
    public void WriteCount(int count)
    {
        WriteUInt32((uint)count);
    }

    /// <summary>
    ///     Length prefix for a nullable collection or string: count + 1, or 0 for null.
    /// </summary>
    public void WriteNullableCount(int? count)
    {
        WriteUInt32(count == null ? 0 : (uint)count.Value + 1);
    }

    private Span<byte> Reserve(int count)
    {
        var needed = Length + count;
        if (needed > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(needed, _buffer.Length * 2));
        }

        var span = _buffer.AsSpan(Length, count);
        Length = needed;
        return span;
    }
}
