using System.Buffers.Binary;
using System.Text;

namespace FriendShapedMultiplayer.Messages;

/// <summary>
///     Reads values written by <see cref="NetWriter" />. Never throws on bad input: the first problem sets
///     <see cref="Failed" />, and every read after that returns a default value. Check <see cref="Failed" /> once at
///     the end instead of after each read.
/// </summary>
/// <remarks>
///     Every payload comes from another machine, so treat it as hostile: lengths are checked against the bytes actually
///     left, which stops a forged length from allocating gigabytes.
/// </remarks>
public ref struct NetReader
{
    private const int MaxVarintBytes = 10;

    private readonly ReadOnlySpan<byte> _data;
    private int _position;

    public NetReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _position = 0;
        Failed = false;
        FailureReason = null;
    }

    public bool Failed { get; private set; }

    /// <summary>
    ///     What went wrong first, for logging. Null unless <see cref="Failed" />.
    /// </summary>
    public string? FailureReason { get; private set; }

    public int Remaining => _data.Length - _position;

    public int Position => _position;

    /// <summary>
    ///     Marks the reader as failed. Generated code calls this for violated limits; custom readers can too.
    /// </summary>
    public void Fail(string reason)
    {
        if (!Failed)
        {
            Failed = true;
            FailureReason = $"{reason} (at byte {_position})";
        }

        _position = _data.Length;
    }

    public bool ReadBool()
    {
        var value = ReadByte();
        if (value > 1)
        {
            Fail($"Invalid bool value {value}");
            return false;
        }

        return value == 1;
    }

    public byte ReadByte()
    {
        if (!Require(1))
        {
            return 0;
        }

        return _data[_position++];
    }

    public sbyte ReadSByte()
    {
        return (sbyte)ReadByte();
    }

    public short ReadInt16()
    {
        return (short)ReadSignedInRange(short.MinValue, short.MaxValue, "Int16");
    }

    public ushort ReadUInt16()
    {
        return (ushort)ReadUnsignedInRange(ushort.MaxValue, "UInt16");
    }

    public int ReadInt32()
    {
        return (int)ReadSignedInRange(int.MinValue, int.MaxValue, "Int32");
    }

    public uint ReadUInt32()
    {
        return (uint)ReadUnsignedInRange(uint.MaxValue, "UInt32");
    }

    public long ReadInt64()
    {
        var raw = ReadUInt64();
        return (long)(raw >> 1) ^ -(long)(raw & 1);
    }

    public ulong ReadUInt64()
    {
        ulong result = 0;
        for (var i = 0; i < MaxVarintBytes; i++)
        {
            if (!Require(1))
            {
                return 0;
            }

            var b = _data[_position++];
            // The tenth byte may only contribute the top bit of a ulong
            if (i == MaxVarintBytes - 1 && b > 1)
            {
                break;
            }

            result |= (ulong)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0)
            {
                return result;
            }
        }

        Fail("Varint too long");
        return 0;
    }

    public float ReadSingle()
    {
        if (!Require(4))
        {
            return 0;
        }

        var value = BinaryPrimitives.ReadSingleLittleEndian(_data.Slice(_position, 4));
        _position += 4;
        return value;
    }

    public double ReadDouble()
    {
        if (!Require(8))
        {
            return 0;
        }

        var value = BinaryPrimitives.ReadDoubleLittleEndian(_data.Slice(_position, 8));
        _position += 8;
        return value;
    }

    public ushort ReadFixedUInt16()
    {
        if (!Require(2))
        {
            return 0;
        }

        var value = BinaryPrimitives.ReadUInt16LittleEndian(_data.Slice(_position, 2));
        _position += 2;
        return value;
    }

    public uint ReadFixedUInt32()
    {
        if (!Require(4))
        {
            return 0;
        }

        var value = BinaryPrimitives.ReadUInt32LittleEndian(_data.Slice(_position, 4));
        _position += 4;
        return value;
    }

    /// <param name="maxLength">Longest allowed string, in characters.</param>
    public string ReadString(int maxLength = int.MaxValue)
    {
        var byteCount = ReadCount();
        return DecodeString(byteCount, maxLength) ?? string.Empty;
    }

    /// <param name="maxLength">Longest allowed string, in characters.</param>
    public string? ReadNullableString(int maxLength = int.MaxValue)
    {
        var byteCount = ReadNullableCount();
        return byteCount < 0 ? null : DecodeString(byteCount, maxLength);
    }

    /// <param name="maxLength">Longest allowed array, in bytes.</param>
    public byte[] ReadBytes(int maxLength = int.MaxValue)
    {
        var count = ReadCount(maxLength);
        return CopyBytes(count);
    }

    /// <param name="maxLength">Longest allowed array, in bytes.</param>
    public byte[]? ReadNullableBytes(int maxLength = int.MaxValue)
    {
        var count = ReadNullableCount(maxLength);
        return count < 0 ? null : CopyBytes(count);
    }

    /// <summary>
    ///     Reads a length prefix and checks it. Every element takes at least one byte, so a count larger than the bytes
    ///     left is a lie and fails.
    /// </summary>
    /// <param name="max">Largest count allowed.</param>
    public int ReadCount(int max = int.MaxValue)
    {
        var count = ReadUInt32();
        if (Failed)
        {
            return 0;
        }

        if (count > (uint)max)
        {
            Fail($"Length {count} exceeds the limit of {max}");
            return 0;
        }

        if (count > (uint)Remaining)
        {
            Fail($"Length {count} exceeds the {Remaining} bytes left");
            return 0;
        }

        return (int)count;
    }

    /// <summary>
    ///     Like <see cref="ReadCount" />, but returns -1 for null.
    /// </summary>
    /// <param name="max">Largest count allowed.</param>
    public int ReadNullableCount(int max = int.MaxValue)
    {
        var raw = ReadUInt32();
        if (Failed)
        {
            return 0;
        }

        if (raw == 0)
        {
            return -1;
        }

        var count = raw - 1;
        if (count > (uint)max)
        {
            Fail($"Length {count} exceeds the limit of {max}");
            return 0;
        }

        if (count > (uint)Remaining)
        {
            Fail($"Length {count} exceeds the {Remaining} bytes left");
            return 0;
        }

        return (int)count;
    }

    private string? DecodeString(int byteCount, int maxLength)
    {
        if (Failed)
        {
            return null;
        }

        // A UTF-16 char takes at most 3 UTF-8 bytes (a surrogate pair is 2 chars in 4 bytes), so this rules out
        // oversized strings before decoding them
        if (maxLength != int.MaxValue && byteCount > 3L * maxLength)
        {
            Fail($"String of {byteCount} bytes can't fit the limit of {maxLength} characters");
            return null;
        }

        var value = Encoding.UTF8.GetString(_data.Slice(_position, byteCount));
        _position += byteCount;

        if (value.Length > maxLength)
        {
            Fail($"String of {value.Length} characters exceeds the limit of {maxLength}");
            return null;
        }

        return value;
    }

    private byte[] CopyBytes(int count)
    {
        if (Failed)
        {
            return Array.Empty<byte>();
        }

        var value = _data.Slice(_position, count).ToArray();
        _position += count;
        return value;
    }

    private long ReadSignedInRange(long min, long max, string typeName)
    {
        var value = ReadInt64();
        if (value < min || value > max)
        {
            Fail($"Value {value} doesn't fit in {typeName}");
            return 0;
        }

        return value;
    }

    private ulong ReadUnsignedInRange(ulong max, string typeName)
    {
        var value = ReadUInt64();
        if (value > max)
        {
            Fail($"Value {value} doesn't fit in {typeName}");
            return 0;
        }

        return value;
    }

    private bool Require(int count)
    {
        if (Failed)
        {
            return false;
        }

        if (Remaining < count)
        {
            Fail($"Needed {count} more bytes but only {Remaining} are left");
            return false;
        }

        return true;
    }
}
