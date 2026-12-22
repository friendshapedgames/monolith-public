using System.Runtime.InteropServices;
using System.Text;

namespace SecretPlanCore.Core;

public static class ByteMarshaller
{
    /// <summary>
    ///     Convert a struct to bytes
    /// </summary>
    /// <typeparam name="T">An unmanaged struct that should have [StructLayout(LayoutKind.Sequential, Pack = 1)]</typeparam>
    /// <returns></returns>
    public static byte[] ToBytes<T>(T structure) where T : unmanaged
    {
        var span = MemoryMarshal.CreateReadOnlySpan(ref structure, 1);
        return MemoryMarshal.AsBytes(span).ToArray();
    }

    public static T FromBytes<T>(byte[] bytes) where T : unmanaged
    {
        ReadOnlySpan<byte> span = bytes;
        return MemoryMarshal.Read<T>(span);
    }

    public static bool HasDifference(byte[] newBytes, byte[] oldBytes)
    {
        return !newBytes.SequenceEqual(oldBytes);
    }
}