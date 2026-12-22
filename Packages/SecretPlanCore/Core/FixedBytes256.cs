using System.Runtime.CompilerServices;
using System.Text;

namespace SecretPlanCore.Core;

[InlineArray(256)]
public struct FixedBytes256
{
    private byte _element0;

    public static string FixedBytes256ToString(FixedBytes256 bytes)
    {
        return GetStringValue(bytes);
    }

    public override string ToString()
    {
        return FixedBytes256ToString(this);
    }

    public static FixedBytes256 FromString(string str)
    {
        var buffer = new FixedBytes256();
        SetStringValue(ref buffer, str);
        return buffer;
    }

    public static implicit operator byte[](FixedBytes256 bytes)
    {
        return ByteMarshaller.ToBytes(bytes);
    }
    
    public static implicit operator string(FixedBytes256 bytes)
    {
        return FixedBytes256ToString(bytes);
    }

    public static implicit operator FixedBytes256(string str)
    {
        return FromString(str);
    }

    private static void SetStringValue(ref FixedBytes256 buffer, string text)
    {
        Span<byte> span = buffer;
        span.Clear();

        Encoding.UTF8.GetBytes(text, span);
    }

    private static string GetStringValue(FixedBytes256 buffer)
    {
        ReadOnlySpan<byte> span = buffer;

        var length = span.IndexOf((byte)0);
        if (length < 0)
        {
            length = span.Length;
        }

        return Encoding.UTF8.GetString(span[..length]);
    }
}