using Godot;

namespace SecretPlanGodot.Core;

/// <summary>
///     Does raycasts through one reused <see cref="RayCast3D" /> node, which is much faster than building a
///     <see cref="PhysicsRayQueryParameters3D" /> and calling <see cref="PhysicsDirectSpaceState3D.IntersectRay" />
///     every time.
///     The node is created the first time you ask for a raycast and added as an internal child of the host node, so no
///     scene setup is needed. If the node gets freed (eg: the host left the tree and was freed), a new one is made on the
///     next raycast.
/// </summary>
/// <remarks>
///     This is a plain C# class, not a GodotObject subclass, so it can live in a shared library. The host decides which
///     World3D the raycasts happen in, so pick a node in the world you want to query.
/// </remarks>
public class SharedRaycaster3D
{
    private Node? _host;
    private RayCast3D? _rayCast;

    public SharedRaycaster3D(Node? host)
    {
        _host = host;
    }

    public bool CollideWithBodies { get; init; } = true;
    public bool CollideWithAreas { get; init; }
    public bool HitFromInside { get; init; }
    public bool HitBackFaces { get; init; } = true;

    /// <param name="host">Node the internal RayCast3D gets parented to. Its World3D is the one that gets queried.</param>
    public void SetHost(Node host)
    {
        if (host == _host)
        {
            return;
        }

        _host = host;

        // The old ray lives under the old host (possibly a different World3D); drop it so the next raycast rebuilds
        if (_rayCast.IsValidExactly())
        {
            _rayCast.QueueFree();
        }

        _rayCast = null;
    }

    /// <summary>
    ///     Does a basic raycast. Clears any exceptions left over from earlier raycasts.
    /// </summary>
    /// <param name="globalStart">Start of the ray in global space.</param>
    /// <param name="relativeEnd">End of the ray relative to <paramref name="globalStart" /> (no rotation or scale).</param>
    /// <param name="collisionMask">Physics layers the ray can hit.</param>
    public RaycastResult3D? DoRaycast(Vector3 globalStart, Vector3 relativeEnd, uint collisionMask)
    {
        var rayCast = GetOrCreateRayCast();
        if (rayCast == null)
        {
            return null;
        }

        rayCast.ClearExceptions();
        return Cast(rayCast, globalStart, relativeEnd, collisionMask);
    }

    /// <summary>
    ///     Does a raycast that skips the given collision objects.
    /// </summary>
    /// <param name="globalStart">Start of the ray in global space.</param>
    /// <param name="relativeEnd">End of the ray relative to <paramref name="globalStart" /> (no rotation or scale).</param>
    /// <param name="collisionMask">Physics layers the ray can hit.</param>
    /// <param name="exceptions">Collision objects the ray passes through.</param>
    public RaycastResult3D? DoRaycastExcluding(Vector3 globalStart, Vector3 relativeEnd, uint collisionMask,
        IEnumerable<CollisionObject3D> exceptions)
    {
        var rayCast = GetOrCreateRayCast();
        if (rayCast == null)
        {
            return null;
        }

        rayCast.ClearExceptions();
        foreach (var exception in exceptions)
        {
            rayCast.AddException(exception);
        }

        return Cast(rayCast, globalStart, relativeEnd, collisionMask);
    }

    /// <summary>
    ///     Does a raycast that skips the given RIDs. Handy for walking through hits one at a time.
    /// </summary>
    /// <param name="globalStart">Start of the ray in global space.</param>
    /// <param name="relativeEnd">End of the ray relative to <paramref name="globalStart" /> (no rotation or scale).</param>
    /// <param name="collisionMask">Physics layers the ray can hit.</param>
    /// <param name="exceptions">RIDs of the collision objects the ray passes through.</param>
    public RaycastResult3D? DoRaycastExcluding(Vector3 globalStart, Vector3 relativeEnd, uint collisionMask,
        IEnumerable<Rid> exceptions)
    {
        var rayCast = GetOrCreateRayCast();
        if (rayCast == null)
        {
            return null;
        }

        rayCast.ClearExceptions();
        foreach (var exception in exceptions)
        {
            rayCast.AddExceptionRid(exception);
        }

        return Cast(rayCast, globalStart, relativeEnd, collisionMask);
    }

    private static RaycastResult3D? Cast(RayCast3D rayCast, Vector3 globalStart, Vector3 relativeEnd,
        uint collisionMask)
    {
        rayCast.CollisionMask = collisionMask;

        // TopLevel + identity basis means TargetPosition is a plain global offset, whatever the host's transform is
        rayCast.GlobalTransform = new Transform3D(Basis.Identity, globalStart);
        rayCast.TargetPosition = relativeEnd;
        rayCast.ForceRaycastUpdate();

        if (!rayCast.IsColliding())
        {
            return null;
        }

        return new RaycastResult3D
        {
            HitPosition = rayCast.GetCollisionPoint(),
            Rid = rayCast.GetColliderRid(),
            ShapeIndex = rayCast.GetColliderShape(),
            FoundBody = rayCast.GetCollider(),
            FoundSomething = true,
            Normal = rayCast.GetCollisionNormal(),
            FaceIndex = rayCast.GetCollisionFaceIndex()
        };
    }

    public void ForceInitialize()
    {
        // Attempt to create a raycast, will log an error if it fails
        GetOrCreateRayCast();
    }

    private RayCast3D? GetOrCreateRayCast()
    {
        if (_rayCast.IsValidAndInsideTree())
        {
            return _rayCast;
        }

        if (!_host.IsValidAndInsideTree())
        {
            LocalClient.Error($"{nameof(SharedRaycaster3D)}: host node is not in the tree, can't raycast");
            return null;
        }

        if (_rayCast.IsValidExactly())
        {
            // Still alive but out of the tree (host was removed and re-added without us); start fresh
            _rayCast.QueueFree();
        }

        _rayCast = new RayCast3D
        {
            Name = nameof(SharedRaycaster3D),
            Enabled = false,
            TopLevel = true,
            ExcludeParent = false,
            CollideWithBodies = CollideWithBodies,
            CollideWithAreas = CollideWithAreas,
            HitFromInside = HitFromInside,
            HitBackFaces = HitBackFaces,
            PhysicsInterpolationMode = Node.PhysicsInterpolationModeEnum.Off
        };

        // Internal so it doesn't show up in GetChildren() or mess with child indices
        _host.AddChild(_rayCast, false, Node.InternalMode.Back);
        return _rayCast;
    }
}