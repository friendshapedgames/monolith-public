using FriendShapedMultiplayer.Messages;

namespace FriendShapedMultiplayer.Replication;

/// <summary>
///     A 3D vector, deliberately not tied to any engine's math types. Games convert at the edge, e.g.
///     <c>new Vec3(v.X, v.Y, v.Z)</c> from a <c>Godot.Vector3</c>; the different names keep each conversion visible.
///     Usable in messages (full floats; <see cref="NetBodyState" /> is the compact form for bodies).
/// </summary>
[NetSerializable]
public readonly partial record struct Vec3(float X, float Y, float Z)
{
    public static readonly Vec3 Zero = new(0, 0, 0);

    public float LengthSquared => X * X + Y * Y + Z * Z;

    public float Length => MathF.Sqrt(LengthSquared);

    public static Vec3 operator +(Vec3 a, Vec3 b)
    {
        return new Vec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    }

    public static Vec3 operator -(Vec3 a, Vec3 b)
    {
        return new Vec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    }

    public static Vec3 operator -(Vec3 a)
    {
        return new Vec3(-a.X, -a.Y, -a.Z);
    }

    public static Vec3 operator *(Vec3 a, float s)
    {
        return new Vec3(a.X * s, a.Y * s, a.Z * s);
    }

    public static Vec3 operator *(float s, Vec3 a)
    {
        return a * s;
    }

    public static Vec3 Lerp(Vec3 a, Vec3 b, float t)
    {
        return a + (b - a) * t;
    }

    public static float Distance(Vec3 a, Vec3 b)
    {
        return (a - b).Length;
    }

    public override string ToString()
    {
        return $"({X:0.###}, {Y:0.###}, {Z:0.###})";
    }
}

/// <summary>
///     A rotation as a unit quaternion. Same engine-free reasoning as <see cref="Vec3" />.
/// </summary>
[NetSerializable]
public readonly partial record struct Quat(float X, float Y, float Z, float W)
{
    public static readonly Quat Identity = new(0, 0, 0, 1);

    public static float Dot(Quat a, Quat b)
    {
        return a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
    }

    public Quat Normalized()
    {
        var length = MathF.Sqrt(X * X + Y * Y + Z * Z + W * W);
        return length > 1e-8f ? new Quat(X / length, Y / length, Z / length, W / length) : Identity;
    }

    /// <summary>
    ///     Rotation that takes <paramref name="a" /> to <paramref name="b" /> along the shorter way round.
    /// </summary>
    public static Quat Slerp(Quat a, Quat b, float t)
    {
        var dot = Dot(a, b);

        // q and -q are the same rotation; flip to take the short path
        if (dot < 0)
        {
            b = new Quat(-b.X, -b.Y, -b.Z, -b.W);
            dot = -dot;
        }

        // Nearly identical: slerp's division gets unstable, and a straight lerp is indistinguishable
        if (dot > 0.9995f)
        {
            return new Quat(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t,
                a.W + (b.W - a.W) * t).Normalized();
        }

        var theta = MathF.Acos(dot);
        var sinTheta = MathF.Sin(theta);
        var wa = MathF.Sin((1 - t) * theta) / sinTheta;
        var wb = MathF.Sin(t * theta) / sinTheta;
        return new Quat(a.X * wa + b.X * wb, a.Y * wa + b.Y * wb, a.Z * wa + b.Z * wb, a.W * wa + b.W * wb);
    }

    /// <summary>
    ///     The angle between two rotations, in radians.
    /// </summary>
    public static float Angle(Quat a, Quat b)
    {
        var dot = MathF.Min(MathF.Abs(Dot(a.Normalized(), b.Normalized())), 1f);
        return 2 * MathF.Acos(dot);
    }

    /// <summary>
    ///     Rotation of <paramref name="angle" /> radians about a unit <paramref name="axis" />.
    /// </summary>
    public static Quat FromAxisAngle(Vec3 axis, float angle)
    {
        var half = angle / 2;
        var sin = MathF.Sin(half);
        return new Quat(axis.X * sin, axis.Y * sin, axis.Z * sin, MathF.Cos(half));
    }

    public static Quat operator *(Quat a, Quat b)
    {
        return new Quat(
            a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
            a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
            a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
            a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);
    }
}
