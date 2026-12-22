using FriendShapedMultiplayer.Messages;
using FriendShapedMultiplayer.Replication;
using FriendShapedMultiplayer.Session;
using FriendShapedMultiplayer.Transport;
using FriendShapedMultiplayer.Transport.Loopback;

namespace FriendShapedMultiplayer.Tests;

/// <summary>
///     Stands in for a rigid body: moves along its velocity (with optional gravity) when simulated, and remembers what
///     followers were told.
/// </summary>
public sealed class FakeBody : IReplicatedBody
{
    public FakeBody(BodyState state)
    {
        State = state;
    }

    public BodyState State { get; set; }
    public bool Simulated { get; private set; } = true;
    public float Gravity { get; set; }

    public BodyState GetState()
    {
        return State;
    }

    public void ApplyState(in BodyState state)
    {
        State = state;
    }

    public void SetSimulated(bool simulated)
    {
        Simulated = simulated;
    }

    public void Step(float dt)
    {
        if (!Simulated || State.Sleeping)
        {
            return;
        }

        var velocity = State.LinearVelocity + new Vec3(0, -Gravity * dt, 0);
        State = State with { Position = State.Position + velocity * dt, LinearVelocity = velocity };
    }
}

public sealed class ReplicationHarness : IDisposable
{
    public const float Dt = 1 / 60f;

    /// <param name="latency">Added each way.</param>
    /// <param name="clients">How many clients join.</param>
    /// <param name="withPoses">Also give each machine a pose replicator, sharing a timeline with its body replicator.</param>
    public ReplicationHarness(TimeSpan latency = default, int clients = 1, bool withPoses = false)
    {
        _withPoses = withPoses;
        Sessions = new SessionHarness(new LoopbackSettings { Latency = latency });
        Replicators.Add(Bind(Sessions.Host.Session));
        for (var i = 0; i < clients; i++)
        {
            var client = Sessions.AddClient($"Client{i}");
            Replicators.Add(Bind(client.Session));
            client.Session.Join(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        }

        // Join, and let a few pings settle the clocks and round trip times
        Run(TimeSpan.FromSeconds(3) + latency * 4);
    }

    private readonly bool _withPoses;

    public SessionHarness Sessions { get; }
    public List<BodyReplicator> Replicators { get; } = new();
    public List<PlayerPoseReplicator> Poses { get; } = new();
    public List<Dictionary<NetEntityId, FakeBody>> Bodies { get; } = new();

    public BodyReplicator Host => Replicators[0];

    public void Dispose()
    {
        foreach (var replicator in Replicators)
        {
            replicator.Dispose();
        }

        foreach (var poses in Poses)
        {
            poses.Dispose();
        }

        Sessions.Dispose();
    }

    /// <summary>
    ///     The same body on every machine, starting in the same place (as a scene would).
    /// </summary>
    public NetEntityId AddBody(string name, BodyState state, float gravity = 0)
    {
        var id = NetEntityId.FromName(name);
        for (var i = 0; i < Replicators.Count; i++)
        {
            var body = new FakeBody(state) { Gravity = gravity };
            Bodies[i][id] = body;
            Replicators[i].Register(id, body);
        }

        return id;
    }

    public FakeBody Body(int machine, NetEntityId id)
    {
        return Bodies[machine][id];
    }

    public void Tick()
    {
        foreach (var bodies in Bodies)
        {
            foreach (var body in bodies.Values)
            {
                body.Step(Dt);
            }
        }

        Sessions.Time.Advance(TimeSpan.FromSeconds(Dt));
        Sessions.Pump(2);
        foreach (var poses in Poses)
        {
            poses.Update();
        }

        foreach (var replicator in Replicators)
        {
            replicator.Update();
        }
    }

    public void Run(TimeSpan duration)
    {
        for (var elapsed = 0.0; elapsed < duration.TotalSeconds; elapsed += Dt)
        {
            Tick();
        }
    }

    private BodyReplicator Bind(NetSession session)
    {
        var timeline = new RemoteTimeline();
        var replicator = new BodyReplicator(timeline: timeline);
        replicator.Bind(session);
        if (_withPoses)
        {
            var poses = new PlayerPoseReplicator(timeline: timeline);
            poses.Bind(session);
            Poses.Add(poses);
        }

        Bodies.Add(new Dictionary<NetEntityId, FakeBody>());
        return replicator;
    }
}

public class BodyStateCodecTests
{
    [Fact]
    public void QuantizationStaysWithinItsAdvertisedPrecision()
    {
        var random = new Random(3);
        for (var i = 0; i < 1000; i++)
        {
            var axis = new Vec3(R(), R(), R());
            axis = axis.Length > 0 ? axis * (1 / axis.Length) : new Vec3(0, 1, 0);
            var state = new BodyState(
                new Vec3(R() * 2000, R() * 2000, R() * 2000),
                Quat.FromAxisAngle(axis, R() * MathF.PI * 2),
                new Vec3(R() * 60, R() * 60, R() * 60),
                new Vec3(R() * 60, R() * 60, R() * 60),
                false);

            var copy = NetBodyState.Quantize(state);
            Assert.True(Vec3.Distance(state.Position, copy.Position) < 0.0003f, $"position {state.Position}");
            var degrees = Quat.Angle(state.Rotation, copy.Rotation) * 180 / MathF.PI;
            Assert.True(degrees < 0.2f, $"rotation {i} off by {degrees:0.0000} degrees ({state.Rotation} vs {copy.Rotation})");
            Assert.True(Vec3.Distance(state.LinearVelocity, copy.LinearVelocity) < 0.002f, "linear velocity");
            Assert.True(Vec3.Distance(state.AngularVelocity, copy.AngularVelocity) < 0.002f, "angular velocity");
        }

        float R()
        {
            return (float)(random.NextDouble() * 2 - 1);
        }
    }

    [Fact]
    public void SleepingBodiesSkipVelocities()
    {
        var awake = Size(new BodyState(new Vec3(1, 2, 3), Quat.Identity, new Vec3(1, 0, 0), Vec3.Zero, false));
        var asleep = Size(new BodyState(new Vec3(1, 2, 3), Quat.Identity, Vec3.Zero, Vec3.Zero, true));
        Assert.Equal(12, awake - asleep);
        Assert.True(awake <= 32);
    }

    [Fact]
    public void OutOfRangeValuesAreClamped()
    {
        var copy = NetBodyState.Quantize(new BodyState(new Vec3(5000, -5000, 0), Quat.Identity,
            new Vec3(500, 0, 0), Vec3.Zero, false));
        Assert.InRange(copy.Position.X, 2047, 2048);
        Assert.InRange(copy.Position.Y, -2048, -2047);
        Assert.InRange(copy.LinearVelocity.X, 63.9f, 64);
    }

    private static int Size(BodyState state)
    {
        var writer = new NetWriter();
        new NetBodyState(new NetEntityId(1), state).Write(writer);
        return writer.Length;
    }
}

public class SnapshotBufferTests
{
    [Fact]
    public void InterpolationFollowsConstantMotionExactly()
    {
        var buffer = new SnapshotBuffer();
        var velocity = new Vec3(2, 0, -1);
        for (var i = 0; i <= 10; i++)
        {
            buffer.Add(i * 0.05, Moving(velocity * (i * 0.05f), velocity));
        }

        for (var t = 0.0; t <= 0.5; t += 0.01)
        {
            var sample = buffer.Sample(t)!.Value;
            Assert.True(Vec3.Distance(sample.Position, velocity * (float)t) < 1e-4f, $"t={t}");
        }
    }

    [Fact]
    public void InterpolationFollowsAnArc()
    {
        // A thrown box: Hermite with the snapshot velocities reproduces a parabola exactly
        var buffer = new SnapshotBuffer();
        const float gravity = 9.8f;
        var v0 = new Vec3(3, 5, 0);
        for (var i = 0; i <= 10; i++)
        {
            var t = i * 0.05f;
            buffer.Add(t, Moving(v0 * t + new Vec3(0, -gravity / 2 * t * t, 0), v0 + new Vec3(0, -gravity * t, 0)));
        }

        for (var t = 0.0; t <= 0.5; t += 0.013)
        {
            var expected = v0 * (float)t + new Vec3(0, (float)(-gravity / 2 * t * t), 0);
            Assert.True(Vec3.Distance(buffer.Sample(t)!.Value.Position, expected) < 1e-4f, $"t={t}");
        }
    }

    [Fact]
    public void ExtrapolationIsCapped()
    {
        var buffer = new SnapshotBuffer(maxExtrapolation: 0.25);
        buffer.Add(0, Moving(Vec3.Zero, new Vec3(1, 0, 0)));

        Assert.Equal(0.1f, buffer.Sample(0.1)!.Value.Position.X, 4);
        Assert.Equal(0.25f, buffer.Sample(5)!.Value.Position.X, 4);
    }

    [Fact]
    public void LateSamplesAreDropped()
    {
        var buffer = new SnapshotBuffer();
        Assert.True(buffer.Add(1, Moving(Vec3.Zero, Vec3.Zero)));
        Assert.False(buffer.Add(0.5, Moving(Vec3.Zero, Vec3.Zero)));
        Assert.Equal(1, buffer.Count);
    }

    private static BodyState Moving(Vec3 position, Vec3 velocity)
    {
        return new BodyState(position, Quat.Identity, velocity, Vec3.Zero, false);
    }
}

public class BodyReplicatorTests
{
    private static readonly BodyState _resting = new(new Vec3(0, 1, 0), Quat.Identity, Vec3.Zero, Vec3.Zero, false);

    /// <summary>
    ///     Phase 4's done criterion, in data: with 150 ms of latency each way, a body the host moves looks smooth on the
    ///     client (no steps between snapshots) and trails the host by the expected amount.
    /// </summary>
    [Fact]
    public void FollowerMotionIsSmoothUnderLatency()
    {
        var latency = TimeSpan.FromMilliseconds(150);
        using var harness = new ReplicationHarness(latency);
        var id = harness.AddBody("box", _resting with { LinearVelocity = new Vec3(3, 0, 0) });
        harness.Run(TimeSpan.FromSeconds(1));

        var hostBody = harness.Body(0, id);
        var clientBody = harness.Body(1, id);
        Assert.False(clientBody.Simulated);

        var positions = new List<float>();
        for (var i = 0; i < 120; i++)
        {
            harness.Tick();
            positions.Add(clientBody.State.Position.X);
        }

        // Constant speed on the host should mean constant steps on the client: second differences near zero
        for (var i = 2; i < positions.Count; i++)
        {
            var secondDifference = positions[i] - 2 * positions[i - 1] + positions[i - 2];
            Assert.True(MathF.Abs(secondDifference) < 0.001f, $"jerk of {secondDifference} at tick {i}");
        }

        // Drawn one-way latency plus the interpolation delay in the past
        var lag = (hostBody.State.Position.X - clientBody.State.Position.X) / 3;
        Assert.InRange(lag, 0.23, 0.29);
    }

    [Fact]
    public void FallingBodiesStaySmooth()
    {
        using var harness = new ReplicationHarness(TimeSpan.FromMilliseconds(80));
        var id = harness.AddBody("thrown", _resting with { Position = new Vec3(0, 50, 0) }, 9.8f);

        var heights = new List<float>();
        for (var i = 0; i < 90; i++)
        {
            harness.Tick();
            heights.Add(harness.Body(1, id).State.Position.Y);
        }

        // Once following, the per-tick change in velocity is just gravity
        var expected = 9.8f * ReplicationHarness.Dt * ReplicationHarness.Dt;
        for (var i = 40; i < heights.Count; i++)
        {
            var secondDifference = heights[i] - 2 * heights[i - 1] + heights[i - 2];
            Assert.InRange(-secondDifference, expected - 0.001f, expected + 0.001f);
        }
    }

    [Fact]
    public void SleepingBodiesStopBeingSentAndLateJoinersStillSeeThem()
    {
        using var harness = new ReplicationHarness();
        var id = harness.AddBody("crate", _resting);
        var snapshots = 0;
        harness.Sessions.Clients[0].Session.Messages.Warning += _ => { };

        harness.Body(0, id).State = _resting with { Position = new Vec3(4, 0.5f, 2), Sleeping = true };
        harness.Run(TimeSpan.FromSeconds(1));
        Assert.Equal(new Vec3(4, 0.5f, 2), harness.Body(1, id).State.Position);

        // Count snapshots now that it's asleep and its resends are spent
        var hub = harness.Sessions.Clients[0].Session.Messages;
        using (hub.On((PeerId _, in BodySnapshotMessage _) => snapshots++))
        {
            harness.Run(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(0, snapshots);

        // A newcomer still gets it, from the full snapshot sent on joining
        var late = harness.Sessions.AddClient("Late");
        var lateReplicator = new BodyReplicator();
        lateReplicator.Bind(late.Session);
        var lateBody = new FakeBody(_resting);
        lateReplicator.Register(id, lateBody);
        harness.Replicators.Add(lateReplicator);
        harness.Bodies.Add(new Dictionary<NetEntityId, FakeBody> { [id] = lateBody });
        late.Session.Join(new LoopbackTarget(LoopbackTransport.DefaultHostName));
        harness.Run(TimeSpan.FromSeconds(1));

        Assert.Equal(new Vec3(4, 0.5f, 2), lateBody.State.Position);
    }

    [Fact]
    public void ClaimingIsInstantAndOthersFollowTheHolder()
    {
        using var harness = new ReplicationHarness(TimeSpan.FromMilliseconds(100), 2);
        var id = harness.AddBody("carried", _resting);
        harness.Run(TimeSpan.FromSeconds(0.5));
        var holder = harness.Replicators[1];

        Assert.True(holder.TryClaim(id));
        Assert.True(harness.Body(1, id).Simulated);
        Assert.True(holder.IsHeldLocally(id));

        harness.Body(1, id).State = _resting with { LinearVelocity = new Vec3(0, 0, 2) };
        harness.Run(TimeSpan.FromSeconds(2));

        Assert.Equal(new PeerId(1), harness.Host.GetHolder(id));
        Assert.False(harness.Body(0, id).Simulated);
        var holderZ = harness.Body(1, id).State.Position.Z;
        Assert.InRange(harness.Body(0, id).State.Position.Z, holderZ - 0.8f, holderZ - 0.1f);
        Assert.InRange(harness.Body(2, id).State.Position.Z, holderZ - 1.2f, holderZ - 0.2f);
    }

    /// <summary>
    ///     Regression: the host used to re-stamp a held body's (already delayed) state with its own clock, so everyone
    ///     else drew it a further interpolation delay behind its carrier, trailing them as they walked.
    /// </summary>
    [Fact]
    public void ACarriedBodyStaysWithItsCarrierForEveryoneElse()
    {
        using var harness = new ReplicationHarness(TimeSpan.FromMilliseconds(80), 2, true);
        var id = harness.AddBody("carried", _resting);
        var carrier = new PeerId(1);
        Assert.True(harness.Replicators[1].TryClaim(id));

        // The carrier walks along x at 2 m/s, holding the body a metre in front. FakeBody steps the held body on by
        // a tick before it's sent, so it's that much further ahead of the pose.
        const float speed = 2;
        var expectedGap = 1 + speed * ReplicationHarness.Dt;
        var x = 0f;
        for (var tick = 0; tick < 240; tick++)
        {
            x += speed * ReplicationHarness.Dt;
            harness.Poses[1].SetLocalPose(new BodyState(new Vec3(x, 0, 0), Quat.Identity, new Vec3(speed, 0, 0),
                Vec3.Zero, false));
            harness.Body(1, id).State = _resting with
            {
                Position = new Vec3(x + 1, 1, 0), LinearVelocity = new Vec3(speed, 0, 0)
            };
            harness.Tick();

            if (tick < 120)
            {
                continue;
            }

            // Both the host (one hop) and the other client (two hops, through the host) see it in the carrier's hands
            foreach (var observer in new[] { 0, 2 })
            {
                Assert.True(harness.Poses[observer].TrySample(carrier, out var carrierPose));
                var gap = harness.Body(observer, id).State.Position.X - carrierPose.Position.X;
                Assert.True(MathF.Abs(gap - expectedGap) < 0.03f, $"gap {gap} on machine {observer} at tick {tick}");
            }
        }

        // Letting go mid-stride: the other client sees it carry on, without jumping back
        harness.Replicators[1].Release(id);
        var positions = new List<float>();
        for (var tick = 0; tick < 120; tick++)
        {
            harness.Tick();
            positions.Add(harness.Body(2, id).State.Position.X);
        }

        for (var i = 1; i < positions.Count; i++)
        {
            Assert.True(positions[i] >= positions[i - 1] - 1e-3f,
                $"moved backwards from {positions[i - 1]} to {positions[i]} at {i}");
        }

        Assert.True(positions[^1] > x + 1, "it should have flown on after being let go");
    }

    [Fact]
    public void ReleasedBodyKeepsItsVelocityOnTheHost()
    {
        using var harness = new ReplicationHarness(TimeSpan.FromMilliseconds(50));
        var id = harness.AddBody("thrown", _resting);
        harness.Replicators[1].TryClaim(id);
        harness.Run(TimeSpan.FromSeconds(0.5));

        harness.Body(1, id).State = _resting with
        {
            Position = new Vec3(1, 1, 1), LinearVelocity = new Vec3(5, 0, 0)
        };
        harness.Replicators[1].Release(id);
        Assert.False(harness.Body(1, id).Simulated);
        harness.Run(TimeSpan.FromSeconds(0.5));

        Assert.Null(harness.Host.GetHolder(id));
        Assert.True(harness.Body(0, id).Simulated);
        Assert.Equal(5, harness.Body(0, id).State.LinearVelocity.X, 2);
        // It flew on from where it was let go
        Assert.True(harness.Body(0, id).State.Position.X > 2);
    }

    [Fact]
    public void SecondClaimIsRefused()
    {
        using var harness = new ReplicationHarness(TimeSpan.FromMilliseconds(100), 2);
        var id = harness.AddBody("contested", _resting);
        var changes = new List<PeerId?>();
        harness.Replicators[2].HolderChanged += (_, holder) => changes.Add(holder);

        // Both ask before either hears about the other
        Assert.True(harness.Replicators[1].TryClaim(id));
        harness.Tick();
        Assert.True(harness.Replicators[2].TryClaim(id));
        harness.Run(TimeSpan.FromSeconds(1));

        Assert.Equal(new PeerId(1), harness.Host.GetHolder(id));
        Assert.True(harness.Replicators[1].IsHeldLocally(id));
        Assert.False(harness.Replicators[2].IsHeldLocally(id));
        Assert.False(harness.Body(2, id).Simulated);
        Assert.Equal(new PeerId(1), changes.Last());

        // Now that client 2 knows, it doesn't even ask
        Assert.False(harness.Replicators[2].TryClaim(id));
    }

    [Fact]
    public void HostTakesOverWhenAHolderLeaves()
    {
        using var harness = new ReplicationHarness();
        var id = harness.AddBody("orphan", _resting);
        harness.Replicators[1].TryClaim(id);
        harness.Run(TimeSpan.FromSeconds(0.5));
        Assert.Equal(new PeerId(1), harness.Host.GetHolder(id));

        harness.Sessions.Clients[0].Session.Leave();
        harness.Run(TimeSpan.FromSeconds(0.5));

        Assert.Null(harness.Host.GetHolder(id));
        Assert.True(harness.Body(0, id).Simulated);
        // Back to singleplayer on the client that left
        Assert.True(harness.Body(1, id).Simulated);
    }

    [Fact]
    public void ManyBodiesAreSplitAcrossPackets()
    {
        using var harness = new ReplicationHarness();
        var ids = Enumerable.Range(0, 100)
            .Select(i => harness.AddBody($"body{i}", _resting with { LinearVelocity = new Vec3(1, 0, 0) }))
            .ToList();
        var warnings = new List<string>();
        harness.Sessions.Host.Session.Messages.Warning += warnings.Add;

        harness.Run(TimeSpan.FromSeconds(1));

        Assert.Empty(warnings);
        Assert.All(ids, id => Assert.True(harness.Body(1, id).State.Position.X > 0.5f));
    }

    [Fact]
    public void WithoutASessionEverythingSimulatesLocally()
    {
        using var replicator = new BodyReplicator();
        var body = new FakeBody(_resting);
        var id = new NetEntityId(7);
        replicator.Register(id, body);

        Assert.True(body.Simulated);
        Assert.True(replicator.TryClaim(id));
        Assert.True(replicator.IsHeldLocally(id));
        replicator.Release(id);
        Assert.False(replicator.IsHeldLocally(id));
        Assert.Throws<InvalidOperationException>(() => replicator.Register(id, body));
    }
}
