using System.Text;
using FriendShapedMultiplayer.Messages;

namespace FriendShapedMultiplayer.Replication;

/// <summary>
///     Names a replicated object the same way on every machine.
/// </summary>
[NetSerializable]
public readonly partial record struct NetEntityId(uint Value)
{
    /// <summary>
    ///     A stable id from a name every machine agrees on, such as a scene node's path. Two different names can collide
    ///     (about 1 in 4 billion per pair); <see cref="BodyReplicator.Register" /> refuses duplicates, so a collision
    ///     shows up immediately rather than as two objects fighting.
    /// </summary>
    public static NetEntityId FromName(string name)
    {
        // FNV-1a: tiny, fast, and the same in every process (unlike string.GetHashCode)
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(name))
        {
            hash = (hash ^ b) * 16777619u;
        }

        return new NetEntityId(hash);
    }

    public override string ToString()
    {
        return $"Entity({Value:x8})";
    }
}

/// <summary>
///     Everything needed to place a rigid body and keep it moving between snapshots.
/// </summary>
/// <param name="Position">World position, metres.</param>
/// <param name="Rotation">World rotation.</param>
/// <param name="LinearVelocity">Metres per second.</param>
/// <param name="AngularVelocity">Radians per second, about each world axis.</param>
/// <param name="Sleeping">At rest; velocities are zero and aren't sent.</param>
public readonly record struct BodyState(
    Vec3 Position,
    Quat Rotation,
    Vec3 LinearVelocity,
    Vec3 AngularVelocity,
    bool Sleeping);

/// <summary>
///     One body's state on the wire, quantized: 15 bytes asleep, 27 awake (plus the id's varint).
/// </summary>
/// <remarks>
///     <list type="bullet">
///         <item>Position: 24 bits per axis in 1/4096 m steps (about 0.25 mm), within ±2048 m of the origin.</item>
///         <item>
///             Rotation: "smallest three", 32 bits; worst-case error is about 0.15 degrees (around a millimetre at the
///             corners of a half-metre box).
///         </item>
///         <item>Velocities: 16 bits per axis in 1/512 steps, within ±64 m/s and ±64 rad/s.</item>
///     </list>
///     Values outside those ranges are clamped.
/// </remarks>
public readonly struct NetBodyState : INetSerializable<NetBodyState>
{
    private const float PositionScale = 4096f;
    private const int PositionLimit = (1 << 23) - 1;
    private const float VelocityScale = 512f;
    private const float RotationComponentLimit = 0.70710678f;
    private const int RotationBits = 10;
    private const int RotationMax = (1 << RotationBits) - 1;

    public NetBodyState(NetEntityId entity, BodyState state)
    {
        Entity = entity;
        State = state;
    }

    public NetEntityId Entity { get; }
    public BodyState State { get; }

    public void Write(NetWriter writer)
    {
        writer.WriteUInt32(Entity.Value);
        writer.WriteByte(State.Sleeping ? (byte)1 : (byte)0);
        WritePosition(writer, State.Position);
        writer.WriteFixedUInt32(PackRotation(State.Rotation));
        if (!State.Sleeping)
        {
            WriteVelocity(writer, State.LinearVelocity);
            WriteVelocity(writer, State.AngularVelocity);
        }
    }

    public static NetBodyState Read(ref NetReader reader)
    {
        var entity = new NetEntityId(reader.ReadUInt32());
        var flags = reader.ReadByte();
        var sleeping = (flags & 1) != 0;
        var position = ReadPosition(ref reader);
        var rotation = UnpackRotation(reader.ReadFixedUInt32());
        var linear = sleeping ? Vec3.Zero : ReadVelocity(ref reader);
        var angular = sleeping ? Vec3.Zero : ReadVelocity(ref reader);
        return new NetBodyState(entity, new BodyState(position, rotation, linear, angular, sleeping));
    }

    /// <summary>
    ///     What <paramref name="state" /> looks like after a trip over the wire. The sender uses this for its own copy,
    ///     so both sides agree exactly.
    /// </summary>
    public static BodyState Quantize(BodyState state)
    {
        var writer = new NetWriter(32);
        new NetBodyState(default, state).Write(writer);
        var reader = new NetReader(writer.WrittenSpan);
        return Read(ref reader).State;
    }

    private static void WritePosition(NetWriter writer, Vec3 position)
    {
        WriteInt24(writer, position.X);
        WriteInt24(writer, position.Y);
        WriteInt24(writer, position.Z);
    }

    private static Vec3 ReadPosition(ref NetReader reader)
    {
        return new Vec3(ReadInt24(ref reader), ReadInt24(ref reader), ReadInt24(ref reader));
    }

    private static void WriteInt24(NetWriter writer, float value)
    {
        var fixedPoint = Math.Clamp((int)MathF.Round(value * PositionScale), -PositionLimit, PositionLimit);
        var bits = (uint)fixedPoint & 0xFFFFFF;
        writer.WriteByte((byte)bits);
        writer.WriteByte((byte)(bits >> 8));
        writer.WriteByte((byte)(bits >> 16));
    }

    private static float ReadInt24(ref NetReader reader)
    {
        var bits = reader.ReadByte() | (reader.ReadByte() << 8) | (reader.ReadByte() << 16);
        // Sign-extend from 24 bits
        var fixedPoint = (bits << 8) >> 8;
        return fixedPoint / PositionScale;
    }

    private static void WriteVelocity(NetWriter writer, Vec3 velocity)
    {
        WriteInt16(writer, velocity.X);
        WriteInt16(writer, velocity.Y);
        WriteInt16(writer, velocity.Z);
    }

    private static Vec3 ReadVelocity(ref NetReader reader)
    {
        return new Vec3(ReadInt16(ref reader), ReadInt16(ref reader), ReadInt16(ref reader));
    }

    private static void WriteInt16(NetWriter writer, float value)
    {
        var fixedPoint = Math.Clamp((int)MathF.Round(value * VelocityScale), short.MinValue + 1, short.MaxValue);
        writer.WriteFixedUInt16((ushort)(short)fixedPoint);
    }

    private static float ReadInt16(ref NetReader reader)
    {
        return (short)reader.ReadFixedUInt16() / VelocityScale;
    }

    /// <summary>
    ///     Drops the largest component (it's recoverable, since the quaternion has length 1) and stores the other three
    ///     in 10 bits each, plus 2 bits saying which was dropped. The other three can't exceed 1/√2 in size.
    /// </summary>
    private static uint PackRotation(Quat rotation)
    {
        var q = rotation.Normalized();
        Span<float> components = [q.X, q.Y, q.Z, q.W];
        var largest = 0;
        for (var i = 1; i < 4; i++)
        {
            if (MathF.Abs(components[i]) > MathF.Abs(components[largest]))
            {
                largest = i;
            }
        }

        // q and -q are the same rotation; make the dropped component positive so it can be rebuilt with a plain sqrt
        var sign = components[largest] < 0 ? -1f : 1f;
        var packed = (uint)largest;
        for (var i = 0; i < 4; i++)
        {
            if (i == largest)
            {
                continue;
            }

            var normalized = components[i] * sign / RotationComponentLimit * 0.5f + 0.5f;
            var quantized = (uint)Math.Clamp((int)MathF.Round(normalized * RotationMax), 0, RotationMax);
            packed = (packed << RotationBits) | quantized;
        }

        return packed;
    }

    private static Quat UnpackRotation(uint packed)
    {
        Span<float> components = stackalloc float[4];
        var largest = (int)(packed >> (RotationBits * 3)) & 3;
        var sumOfSquares = 0f;
        for (var i = 3; i >= 0; i--)
        {
            if (i == largest)
            {
                continue;
            }

            var quantized = packed & RotationMax;
            packed >>= RotationBits;
            var value = (quantized / (float)RotationMax - 0.5f) * 2f * RotationComponentLimit;
            components[i] = value;
            sumOfSquares += value * value;
        }

        components[largest] = MathF.Sqrt(MathF.Max(0, 1 - sumOfSquares));
        return new Quat(components[0], components[1], components[2], components[3]).Normalized();
    }
}
