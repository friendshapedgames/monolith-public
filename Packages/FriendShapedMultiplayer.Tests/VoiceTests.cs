using FriendShapedMultiplayer.Opus;
using FriendShapedMultiplayer.Replication;
using FriendShapedMultiplayer.Session;
using FriendShapedMultiplayer.Transport;
using FriendShapedMultiplayer.Transport.Loopback;
using FriendShapedMultiplayer.Voice;

namespace FriendShapedMultiplayer.Tests;

/// <summary>
///     Frames are 160 raw floats, so tests can check exactly what comes out. Conceal outputs silence and counts.
/// </summary>
public sealed class PassthroughCodec : IVoiceCodec
{
    public const int Samples = 160;

    public int ConcealCount { get; private set; }

    public byte Id { get; init; } = 200;
    public int SampleRate => 8000;
    public int MaxSamplesPerFrame => Samples;

    public IVoiceDecoder CreateDecoder()
    {
        return new Decoder(this);
    }

    public static byte[] Frame(float value)
    {
        var samples = Enumerable.Repeat(value, Samples).ToArray();
        var bytes = new byte[Samples * 4];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private sealed class Decoder : IVoiceDecoder
    {
        private readonly PassthroughCodec _codec;

        public Decoder(PassthroughCodec codec)
        {
            _codec = codec;
        }

        public int Decode(ReadOnlySpan<byte> frame, Span<float> output)
        {
            var samples = frame.Length / 4;
            for (var i = 0; i < samples; i++)
            {
                output[i] = BitConverter.ToSingle(frame.Slice(i * 4, 4));
            }

            return samples;
        }

        public int Conceal(Span<float> output)
        {
            _codec.ConcealCount++;
            output[..Samples].Clear();
            return Samples;
        }
    }
}

public sealed class FakeVoiceSource : IVoiceSource
{
    public Queue<byte[]> Frames { get; } = new();
    public bool IsCapturing { get; private set; }

    public void Start()
    {
        IsCapturing = true;
    }

    public void Stop()
    {
        IsCapturing = false;
    }

    public bool TryReadFrame(out byte[] frame)
    {
        return Frames.TryDequeue(out frame!);
    }
}

public sealed class VoiceHarness : IDisposable
{
    public VoiceHarness(int clients = 2)
    {
        Sessions = new SessionHarness();
        Add(Sessions.Host.Session);
        for (var i = 0; i < clients; i++)
        {
            var client = Sessions.Join($"Client{i}");
            Add(client.Session);
        }
    }

    public SessionHarness Sessions { get; }
    public PassthroughCodec Codec { get; } = new();
    public List<VoiceService> Services { get; } = new();
    public List<FakeVoiceSource> Sources { get; } = new();

    public void Dispose()
    {
        foreach (var service in Services)
        {
            service.Dispose();
        }

        Sessions.Dispose();
    }

    /// <summary>
    ///     Machine <paramref name="speaker" /> says <paramref name="frames" /> frames, one value per frame.
    /// </summary>
    public void Speak(int speaker, params float[] frames)
    {
        Services[speaker].Transmitting = true;
        foreach (var value in frames)
        {
            Sources[speaker].Frames.Enqueue(PassthroughCodec.Frame(value));
        }

        Pump();
    }

    public void Pump()
    {
        foreach (var service in Services)
        {
            service.Update();
        }

        Sessions.Pump();
    }

    /// <summary>
    ///     Everything machine <paramref name="listener" /> can play of <paramref name="speaker" />, one value per frame.
    /// </summary>
    public List<float> Heard(int listener, PeerId speaker)
    {
        var buffer = new float[PassthroughCodec.Samples];
        var values = new List<float>();
        while (Services[listener].Read(speaker, buffer) is var read && read > 0)
        {
            for (var i = 0; i < read; i += PassthroughCodec.Samples)
            {
                values.Add(buffer[i]);
            }
        }

        return values;
    }

    private void Add(NetSession session)
    {
        var source = new FakeVoiceSource();
        var service = new VoiceService(Codec, source, time: Sessions.Time);
        service.Bind(session);
        Services.Add(service);
        Sources.Add(source);
    }
}

public class VoiceServiceTests
{
    private static readonly PeerId _client0 = new(1);

    [Fact]
    public void EveryoneButTheSpeakerHearsThem()
    {
        using var harness = new VoiceHarness();
        harness.Speak(1, 1, 2, 3, 4, 5);

        Assert.Equal([1f, 2, 3, 4, 5], harness.Heard(0, _client0));
        Assert.Equal([1f, 2, 3, 4, 5], harness.Heard(2, _client0));
        Assert.Empty(harness.Heard(1, _client0));
    }

    [Fact]
    public void HostVoiceReachesEveryClient()
    {
        using var harness = new VoiceHarness();
        harness.Speak(0, 7, 8, 9);

        Assert.Equal([7f, 8, 9], harness.Heard(1, PeerId.Host));
        Assert.Equal([7f, 8, 9], harness.Heard(2, PeerId.Host));
    }

    [Fact]
    public void PlaybackWaitsForTheJitterBuffer()
    {
        using var harness = new VoiceHarness();

        // 60 ms at 8 kHz is 480 samples: three of these frames
        harness.Speak(1, 1, 2);
        Assert.Empty(harness.Heard(0, _client0));
        harness.Speak(1, 3);
        Assert.Equal([1f, 2, 3], harness.Heard(0, _client0));
    }

    [Fact]
    public void HostMuteSilencesAPlayerForEveryone()
    {
        using var harness = new VoiceHarness();
        harness.Sessions.Host.Session.SetMuted(_client0, true);
        harness.Speak(1, 1, 2, 3);

        Assert.Empty(harness.Heard(0, _client0));
        Assert.Empty(harness.Heard(2, _client0));

        harness.Sessions.Host.Session.SetMuted(_client0, false);
        harness.Sessions.Time.Advance(TimeSpan.FromSeconds(1));
        harness.Speak(1, 4, 5, 6);
        Assert.Equal([4f, 5, 6], harness.Heard(2, _client0));
    }

    [Fact]
    public void LocalMuteOnlyAffectsThisListener()
    {
        using var harness = new VoiceHarness();
        harness.Services[2].SetLocallyMuted(_client0, true);
        harness.Speak(1, 1, 2, 3);

        Assert.Empty(harness.Heard(2, _client0));
        Assert.Equal([1f, 2, 3], harness.Heard(0, _client0));
    }

    [Fact]
    public void NothingIsSentWithoutTransmitting()
    {
        using var harness = new VoiceHarness();
        harness.Sources[1].Frames.Enqueue(PassthroughCodec.Frame(1));
        harness.Sources[1].Frames.Enqueue(PassthroughCodec.Frame(2));
        harness.Sources[1].Frames.Enqueue(PassthroughCodec.Frame(3));
        harness.Pump();

        Assert.Empty(harness.Heard(0, _client0));
        // And the stale audio didn't wait around to burst out later
        Assert.Empty(harness.Sources[1].Frames);
    }

    /// <summary>
    ///     Regression: frames the source still had after push-to-talk was released (Steam's tail, Opus's padded last
    ///     frame) used to be read and thrown away, cutting off the end of every sentence.
    /// </summary>
    [Fact]
    public void TheEndOfASentenceIsSentAfterStopping()
    {
        using var harness = new VoiceHarness();
        harness.Speak(1, 1, 2, 3);
        Assert.Equal([1f, 2, 3], harness.Heard(0, _client0));

        harness.Services[1].Transmitting = false;
        harness.Sources[1].Frames.Enqueue(PassthroughCodec.Frame(4));
        harness.Pump();
        Assert.Equal([4f], harness.Heard(0, _client0));

        // Once the tail is over, leftovers are stale
        harness.Sessions.Time.Advance(TimeSpan.FromSeconds(1));
        harness.Sources[1].Frames.Enqueue(PassthroughCodec.Frame(5));
        harness.Pump();
        Assert.Empty(harness.Heard(0, _client0));
    }

    [Fact]
    public void DifferentCodecsAreIgnored()
    {
        using var harness = new VoiceHarness(1);
        var other = new VoiceService(new PassthroughCodec { Id = 201 }, null, time: harness.Sessions.Time);
        other.Bind(harness.Sessions.Clients[0].Session);
        harness.Services[1].Bind(null);

        harness.Speak(0, 1, 2, 3);
        Assert.Equal(0, other.Read(PeerId.Host, new float[1000]));
        other.Dispose();
    }

    [Fact]
    public void SpeakingIndicatorFollowsTheAudio()
    {
        using var harness = new VoiceHarness();
        harness.Speak(1, 1);
        Assert.True(harness.Services[0].IsSpeaking(_client0));

        harness.Sessions.Time.Advance(TimeSpan.FromSeconds(0.5));
        Assert.False(harness.Services[0].IsSpeaking(_client0));
    }
}

public class SpeakerStreamTests
{
    private static readonly VoiceSettings _settings = new() { JitterBuffer = TimeSpan.Zero };

    [Fact]
    public void FramesArePutBackInOrder()
    {
        var codec = new PassthroughCodec();
        var stream = new SpeakerStream(codec, _settings);
        stream.Receive(0, PassthroughCodec.Frame(0), 0);
        stream.Receive(2, PassthroughCodec.Frame(2), 0);
        stream.Receive(1, PassthroughCodec.Frame(1), 0);

        Assert.Equal([0f, 1, 2], Drain(stream));
        Assert.Equal(0, codec.ConcealCount);
    }

    [Fact]
    public void ALostFrameIsCoveredOnceNewerOnesArrive()
    {
        var codec = new PassthroughCodec();
        var stream = new SpeakerStream(codec, _settings);
        stream.Receive(0, PassthroughCodec.Frame(1), 0);
        stream.Receive(2, PassthroughCodec.Frame(3), 0);
        stream.Receive(3, PassthroughCodec.Frame(4), 0);
        Assert.Equal(0, codec.ConcealCount);

        stream.Receive(4, PassthroughCodec.Frame(5), 0);
        Assert.Equal(1, codec.ConcealCount);
        Assert.Equal([1f, 0, 3, 4, 5], Drain(stream));

        // The missing frame turning up now is too late
        stream.Receive(1, PassthroughCodec.Frame(2), 0);
        Assert.Empty(Drain(stream));
    }

    /// <summary>
    ///     Regression: a player that drains everything each frame used to empty the buffer, which made it hold back
    ///     audio until another full cushion built up, starving the output and causing a gap every few frames.
    /// </summary>
    [Fact]
    public void DrainingEveryFrameDoesNotCauseGaps()
    {
        // 60 ms at 8 kHz: three 20 ms frames of cushion
        var stream = new SpeakerStream(new PassthroughCodec(), new VoiceSettings());
        var buffer = new float[4096];
        var reads = new List<int>();
        for (ushort i = 0; i < 50; i++)
        {
            stream.Receive(i, PassthroughCodec.Frame(i), i * 0.02);
            reads.Add(stream.Read(buffer));
        }

        // Nothing until the cushion is there, then every frame's audio comes straight through
        Assert.Equal([0, 0], reads.Take(2));
        Assert.Equal(PassthroughCodec.Samples * 3, reads[2]);
        Assert.All(reads.Skip(3), read => Assert.Equal(PassthroughCodec.Samples, read));
    }

    [Fact]
    public void ANewBurstOfTalkingBuildsUpItsCushionAgain()
    {
        var stream = new SpeakerStream(new PassthroughCodec(), new VoiceSettings());
        var buffer = new float[4096];
        for (ushort i = 0; i < 3; i++)
        {
            stream.Receive(i, PassthroughCodec.Frame(1), 0);
        }

        Assert.True(stream.Read(buffer) > 0);

        // After a pause longer than the speaking timeout
        stream.Receive(3, PassthroughCodec.Frame(2), 1.0);
        Assert.Equal(0, stream.Read(buffer));
    }

    /// <summary>
    ///     Regression: Steam sends nothing while the speaker is quiet, so a short pause between words emptied the
    ///     player's output, and without a fresh cushion the audio after it had nothing to absorb jitter.
    /// </summary>
    [Fact]
    public void APauseBetweenWordsBuildsUpItsCushionAgain()
    {
        var stream = new SpeakerStream(new PassthroughCodec(), new VoiceSettings());
        var buffer = new float[4096];
        for (ushort i = 0; i < 3; i++)
        {
            stream.Receive(i, PassthroughCodec.Frame(1), i * 0.02);
        }

        Assert.Equal(PassthroughCodec.Samples * 3, stream.Read(buffer));

        // 150 ms of quiet: shorter than the speaking timeout, so still the same burst
        stream.Receive(3, PassthroughCodec.Frame(2), 0.19);
        Assert.Equal(0, stream.Read(buffer));
        stream.Receive(4, PassthroughCodec.Frame(2), 0.21);
        stream.Receive(5, PassthroughCodec.Frame(2), 0.23);
        Assert.Equal(PassthroughCodec.Samples * 3, stream.Read(buffer));
    }

    [Fact]
    public void SequenceNumbersWrapAround()
    {
        var stream = new SpeakerStream(new PassthroughCodec(), _settings);
        stream.Receive(65535, PassthroughCodec.Frame(1), 0);
        stream.Receive(0, PassthroughCodec.Frame(2), 0);
        Assert.Equal([1f, 2], Drain(stream));
    }

    private static List<float> Drain(SpeakerStream stream)
    {
        var buffer = new float[PassthroughCodec.Samples];
        var values = new List<float>();
        while (stream.Read(buffer) > 0)
        {
            values.Add(buffer[0]);
        }

        return values;
    }
}

public class OpusVoiceTests
{
    [Fact]
    public void SpeechSurvivesTheRoundTrip()
    {
        var source = new OpusVoiceSource();
        source.Start();

        // One second of a 440 Hz tone at Godot's usual 44.1 kHz
        var input = Enumerable.Range(0, 44100).Select(i => 0.5f * MathF.Sin(2 * MathF.PI * 440 * i / 44100)).ToArray();
        source.PushSamples(input, 44100);
        source.Stop();

        var decoder = new OpusVoiceCodec().CreateDecoder();
        var output = new List<float>();
        var buffer = new float[OpusVoiceCodec.FrameSamples];
        var frames = 0;
        while (source.TryReadFrame(out var frame))
        {
            frames++;
            output.AddRange(buffer.AsSpan(0, decoder.Decode(frame, buffer)).ToArray());
        }

        // 1 s at 48 kHz in 20 ms frames, plus the padded remainder
        Assert.InRange(frames, 50, 51);
        var rms = MathF.Sqrt(output.Skip(4800).Average(s => s * s));
        Assert.InRange(rms, 0.25f, 0.45f); // a 0.5 sine has RMS 0.354
        Assert.Equal(OpusVoiceCodec.FrameSamples, decoder.Conceal(buffer));
    }

    [Fact]
    public void NothingIsEncodedWhileStopped()
    {
        var source = new OpusVoiceSource();
        source.PushSamples(new float[48000], 48000);
        Assert.False(source.TryReadFrame(out _));
    }
}

public class PlayerPoseReplicatorTests
{
    [Fact]
    public void EveryoneSeesEveryoneElseMovingSmoothly()
    {
        using var sessions = new SessionHarness(new LoopbackSettings { Latency = TimeSpan.FromMilliseconds(60) });
        var a = sessions.Join("A");
        var b = sessions.Join("B");
        var replicators = new[] { sessions.Host, a, b }.Select(p =>
        {
            var replicator = new PlayerPoseReplicator();
            replicator.Bind(p.Session);
            return replicator;
        }).ToArray();

        var positionsOfAOnB = new List<float>();
        for (var tick = 0; tick < 240; tick++)
        {
            var t = tick / 60f;
            for (var i = 0; i < 3; i++)
            {
                // Each player walks along x at a different speed
                var speed = i + 1;
                replicators[i].SetLocalPose(new BodyState(new Vec3(speed * t, 0, i), Quat.Identity,
                    new Vec3(speed, 0, 0), Vec3.Zero, false));
                replicators[i].Update();
            }

            sessions.Time.Advance(TimeSpan.FromSeconds(1 / 60.0));
            sessions.Pump(2);

            if (tick >= 120 && replicators[2].TrySample(a.Session.LocalPeer!.Value, out var poseOfA))
            {
                positionsOfAOnB.Add(poseOfA.Position.X);
            }
        }

        // B sees the host and A (relayed through the host), and not itself
        Assert.Equal([PeerId.Host, new PeerId(1)], replicators[2].RemotePlayers.Order());
        Assert.True(replicators[0].TrySample(new PeerId(2), out var bOnHost) && bOnHost.Position.Z == 2);

        Assert.Equal(120, positionsOfAOnB.Count);
        for (var i = 2; i < positionsOfAOnB.Count; i++)
        {
            var jerk = positionsOfAOnB[i] - 2 * positionsOfAOnB[i - 1] + positionsOfAOnB[i - 2];
            Assert.True(MathF.Abs(jerk) < 0.002f, $"jerk {jerk} at {i}");
        }

        foreach (var replicator in replicators)
        {
            replicator.Dispose();
        }
    }

    [Fact]
    public void LeavingPlayersDisappear()
    {
        using var sessions = new SessionHarness();
        var a = sessions.Join("A");
        var hostPoses = new PlayerPoseReplicator();
        var aPoses = new PlayerPoseReplicator();
        hostPoses.Bind(sessions.Host.Session);
        aPoses.Bind(a.Session);

        for (var i = 0; i < 30; i++)
        {
            aPoses.SetLocalPose(new BodyState(Vec3.Zero, Quat.Identity, Vec3.Zero, Vec3.Zero, false));
            aPoses.Update();
            sessions.Time.Advance(TimeSpan.FromSeconds(1 / 60.0));
            sessions.Pump(2);
        }

        Assert.Contains(new PeerId(1), hostPoses.RemotePlayers);
        a.Session.Leave();
        sessions.Pump();
        Assert.Empty(hostPoses.RemotePlayers);
    }

    /// <summary>
    ///     Regression: an unreliable pose overtaking the reliable "player left" message brought the player back as a
    ///     ghost that never went away.
    /// </summary>
    [Fact]
    public void PosesForPlayersWhoArentHereAreIgnored()
    {
        using var sessions = new SessionHarness();
        var a = sessions.Join("A");
        using var aPoses = new PlayerPoseReplicator();
        aPoses.Bind(a.Session);

        var pose = new NetBodyState(default, new BodyState(Vec3.Zero, Quat.Identity, Vec3.Zero, Vec3.Zero, false));
        sessions.Host.Session.Messages.Send(a.Session.LocalPeer!.Value, new PlayerPosesMessage
        {
            Poses =
            [
                new PoseEntry { Player = PeerId.Host, Time = 0, Pose = pose },
                new PoseEntry { Player = new PeerId(9), Time = 0, Pose = pose }
            ]
        });
        sessions.Pump();

        Assert.Equal([PeerId.Host], aPoses.RemotePlayers);
    }

    /// <summary>
    ///     Regression: one late pose raised the drawing delay at once, which snapped the player backwards in time.
    ///     Now the delay catches up gradually, so they keep moving forward.
    /// </summary>
    [Fact]
    public void ASuddenRiseInLagDoesNotSnapPlayersBackwards()
    {
        using var sessions = new SessionHarness();
        var a = sessions.Join("A");
        var aPeer = a.Session.LocalPeer!.Value;
        using var aPoses = new PlayerPoseReplicator();
        aPoses.Bind(a.Session);

        // The host walks along x at 1 m/s. Halfway through, its poses start arriving 150 ms late.
        var delayed = new Queue<(double DeliverAt, PoseEntry Entry)>();
        var positions = new List<float>();
        var nextSendAt = 0.0;
        for (var tick = 0; tick < 300; tick++)
        {
            var now = sessions.Host.Session.Time;
            if (now >= nextSendAt)
            {
                nextSendAt += 0.05;
                var state = new BodyState(new Vec3((float)now, 0, 0), Quat.Identity, new Vec3(1, 0, 0), Vec3.Zero,
                    false);
                var delay = tick < 150 ? 0 : 0.15;
                delayed.Enqueue((now + delay,
                    new PoseEntry { Player = PeerId.Host, Time = now, Pose = new NetBodyState(default, state) }));
            }

            while (delayed.TryPeek(out var next) && next.DeliverAt <= now)
            {
                delayed.Dequeue();
                sessions.Host.Session.Messages.Send(aPeer, new PlayerPosesMessage { Poses = [next.Entry] });
            }

            sessions.Time.Advance(TimeSpan.FromSeconds(1 / 60.0));
            sessions.Pump(2);
            aPoses.Update();
            if (aPoses.TrySample(PeerId.Host, out var sampled))
            {
                positions.Add(sampled.Position.X);
            }
        }

        for (var i = 1; i < positions.Count; i++)
        {
            Assert.True(positions[i] >= positions[i - 1] - 1e-4f,
                $"moved backwards from {positions[i - 1]} to {positions[i]} at {i}");
        }
    }
}
