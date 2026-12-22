using FriendShapedMultiplayer.Messages;
using FriendShapedMultiplayer.Session;
using FriendShapedMultiplayer.Transport;

namespace FriendShapedMultiplayer.Voice;

public sealed record VoiceSettings
{
    /// <summary>
    ///     How much audio to hold back before playing a speaker, to ride out network jitter.
    /// </summary>
    public TimeSpan JitterBuffer { get; init; } = TimeSpan.FromMilliseconds(60);

    /// <summary>
    ///     A speaker counts as talking until this long after their last frame. Also how long a pause has to be before
    ///     the next burst starts fresh.
    /// </summary>
    public TimeSpan SpeakingTimeout { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    ///     A gap in a speaker's audio longer than this (a pause between words, or a stall in the network) means the
    ///     player's output has run dry, so the jitter buffer builds up again before playing on. Some sources (Steam)
    ///     send nothing while the speaker is quiet.
    /// </summary>
    public TimeSpan RebufferAfterGap { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    ///     After transmitting stops, how long the source's remaining audio keeps being sent, so the end of a sentence
    ///     isn't cut off. Steam keeps producing frames for a moment after recording stops.
    /// </summary>
    public TimeSpan TailAfterStop { get; init; } = TimeSpan.FromMilliseconds(500);
}

// Core's reserved id range is 0-999; voice uses 30-39.

[NetMessage(30, Delivery = Delivery.Unreliable)]
internal partial struct VoiceFrameMessage
{
    public byte Codec;
    public ushort Sequence;

    [NetMaxLength(4000)]
    public byte[] Data;
}

[NetMessage(31, Delivery = Delivery.Unreliable, From = MessageAuthority.HostOnly)]
internal partial struct VoiceRelayMessage
{
    public PeerId Speaker;
    public byte Codec;
    public ushort Sequence;
    public byte[] Data;
}

/// <summary>
///     Voice chat over a session. The local player's frames go to the host, which passes them to everyone else
///     (dropping players it has muted); each listener buffers every speaker separately and the game pulls decoded audio
///     to play, one stream per speaker (so it can be positional).
/// </summary>
/// <remarks>
///     <para>
///         Like <see cref="Replication.BodyReplicator" />, create one per game and <see cref="Bind" /> it to each
///         session. Call <see cref="Update" /> every frame to send captured audio.
///     </para>
///     <para>
///         Everyone in a session must use the same codec; frames from another codec are ignored.
///     </para>
/// </remarks>
public sealed class VoiceService : IDisposable
{
    private readonly IVoiceCodec _codec;
    private readonly HashSet<PeerId> _locallyMuted = new();
    private readonly VoiceSettings _settings;
    private readonly IVoiceSource? _source;
    private readonly Dictionary<PeerId, SpeakerStream> _speakers = new();
    private readonly List<IDisposable> _subscriptions = new();
    private readonly TimeProvider _time;
    private readonly long _createdAt;

    private ushort _nextSequence;
    private NetSession? _session;
    private double _tailEndsAt = double.NegativeInfinity;
    private bool _transmitting;

    /// <param name="codec">Decodes everyone's voice; must match what the source produces.</param>
    /// <param name="source">The local microphone, or null to only listen.</param>
    /// <param name="settings">Buffering settings.</param>
    /// <param name="time">The clock; the system clock if null.</param>
    public VoiceService(IVoiceCodec codec, IVoiceSource? source, VoiceSettings? settings = null,
        TimeProvider? time = null)
    {
        _codec = codec;
        _source = source;
        _settings = settings ?? new VoiceSettings();
        _time = time ?? TimeProvider.System;
        _createdAt = _time.GetTimestamp();
    }

    /// <summary>
    ///     Samples per second of the audio <see cref="Read" /> returns (mono).
    /// </summary>
    public int SampleRate => _codec.SampleRate;

    /// <summary>
    ///     Whether the microphone is being sent: hold push-to-talk, or leave it on for an open mic. After it turns off,
    ///     what the source still has goes out for <see cref="VoiceSettings.TailAfterStop" />.
    /// </summary>
    public bool Transmitting
    {
        get => _transmitting;
        set
        {
            if (_transmitting && !value)
            {
                _tailEndsAt = Now + _settings.TailAfterStop.TotalSeconds;
            }

            _transmitting = value;
            if (_source == null)
            {
                return;
            }

            if (value && !_source.IsCapturing)
            {
                _source.Start();
            }
            else if (!value && _source.IsCapturing)
            {
                _source.Stop();
            }
        }
    }

    /// <summary>
    ///     Players with audio arriving or waiting to be played.
    /// </summary>
    public IEnumerable<PeerId> Speakers => _speakers.Keys;

    private double Now => _time.GetElapsedTime(_createdAt).TotalSeconds;

    private bool IsActive => _session is { State: SessionState.Hosting or SessionState.Joined };

    public void Dispose()
    {
        Transmitting = false;
        Bind(null);
    }

    public void Bind(NetSession? session)
    {
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }

        _subscriptions.Clear();
        if (_session != null)
        {
            _session.PeerLeft -= OnPeerLeft;
            _session.Left -= OnSessionLeft;
        }

        _session = session;
        _speakers.Clear();
        if (session != null)
        {
            session.PeerLeft += OnPeerLeft;
            session.Left += OnSessionLeft;
            _subscriptions.Add(session.Messages.On<VoiceFrameMessage>(OnFrame));
            _subscriptions.Add(session.Messages.On<VoiceRelayMessage>(OnRelay));
        }
    }

    /// <summary>
    ///     Sends whatever the microphone has captured. Call every frame.
    /// </summary>
    public void Update()
    {
        if (_source == null)
        {
            return;
        }

        // Just after stopping, the source may still be handing over the end of what was said
        var sending = _transmitting || Now < _tailEndsAt;
        while (_source.TryReadFrame(out var frame))
        {
            // Read even when not sending, so stale audio doesn't pile up and burst out later
            if (!IsActive || !sending)
            {
                continue;
            }

            var sequence = _nextSequence++;
            if (_session!.IsHost)
            {
                _session.SendToAll(new VoiceRelayMessage
                {
                    Speaker = PeerId.Host, Codec = _codec.Id, Sequence = sequence, Data = frame
                });
            }
            else
            {
                _session.Send(PeerId.Host, new VoiceFrameMessage { Codec = _codec.Id, Sequence = sequence, Data = frame });
            }
        }
    }

    /// <summary>
    ///     Takes a speaker's decoded audio for playback, mono at <see cref="SampleRate" />. Nothing comes out while
    ///     their buffer is filling (just after they start talking, or after a gap).
    /// </summary>
    /// <returns>How many samples were written.</returns>
    /// <param name="speaker">Whose audio.</param>
    /// <param name="output">Where to write it.</param>
    public int Read(PeerId speaker, Span<float> output)
    {
        return _speakers.TryGetValue(speaker, out var stream) ? stream.Read(output) : 0;
    }

    /// <summary>
    ///     True while audio is arriving from this player (for a talking indicator).
    /// </summary>
    public bool IsSpeaking(PeerId speaker)
    {
        return _speakers.TryGetValue(speaker, out var stream) && stream.IsSpeaking(Now);
    }

    /// <summary>
    ///     Stops (or resumes) playing one player's voice for this machine only. Unlike the host's mute, everyone else
    ///     still hears them.
    /// </summary>
    /// <param name="speaker">Who to silence.</param>
    /// <param name="muted">True to silence, false to listen again.</param>
    public void SetLocallyMuted(PeerId speaker, bool muted)
    {
        if (muted)
        {
            _locallyMuted.Add(speaker);
            _speakers.Remove(speaker);
        }
        else
        {
            _locallyMuted.Remove(speaker);
        }
    }

    public bool IsLocallyMuted(PeerId speaker)
    {
        return _locallyMuted.Contains(speaker);
    }

    private void OnFrame(PeerId sender, in VoiceFrameMessage frame)
    {
        // Only the host receives raw frames; it passes them on unless it has muted the speaker
        if (_session is not { IsHost: true } || frame.Codec != _codec.Id || _session.IsMuted(sender))
        {
            return;
        }

        _session.SendToAll(new VoiceRelayMessage
        {
            Speaker = sender, Codec = frame.Codec, Sequence = frame.Sequence, Data = frame.Data
        }, sender);
        Hear(sender, frame.Sequence, frame.Data);
    }

    private void OnRelay(PeerId sender, in VoiceRelayMessage relay)
    {
        // A frame can arrive after the speaker's departure was announced (it's unreliable, so it can overtake);
        // without the roster check it would start a stream for someone who has gone
        if (relay.Codec == _codec.Id && relay.Speaker != _session?.LocalPeer &&
            _session?.GetRosterEntry(relay.Speaker) != null)
        {
            Hear(relay.Speaker, relay.Sequence, relay.Data);
        }
    }

    private void Hear(PeerId speaker, ushort sequence, byte[] data)
    {
        if (_locallyMuted.Contains(speaker))
        {
            return;
        }

        if (!_speakers.TryGetValue(speaker, out var stream))
        {
            stream = new SpeakerStream(_codec, _settings);
            _speakers[speaker] = stream;
        }

        stream.Receive(sequence, data, Now);
    }

    private void OnPeerLeft(RosterEntry entry, DisconnectReason reason)
    {
        _speakers.Remove(entry.Peer);
    }

    private void OnSessionLeft(DisconnectReason reason, string? message)
    {
        _speakers.Clear();
    }
}
