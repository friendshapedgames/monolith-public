namespace FriendShapedMultiplayer.Voice;

/// <summary>
///     One speaker's incoming voice: puts frames back in order, covers lost ones, and holds back a little audio
///     before playing so network jitter doesn't cause gaps.
/// </summary>
internal sealed class SpeakerStream
{
    // How many newer frames must arrive before a missing one is given up on
    private const int MaxReorderFrames = 3;

    private readonly IVoiceDecoder _decoder;
    private readonly int _maxBufferedSamples;
    private readonly Dictionary<ushort, byte[]> _pending = new();
    private readonly SampleRing _samples;
    private readonly float[] _scratch;
    private readonly int _targetSamples;
    private readonly double _rebufferAfterGap;
    private readonly double _resetAfterSilence;

    private double _lastFrameAt = double.NegativeInfinity;
    private ushort _nextSequence;
    private bool _isPlaying;

    /// <param name="codec">Supplies this speaker's decoder.</param>
    /// <param name="settings">Buffering targets.</param>
    public SpeakerStream(IVoiceCodec codec, VoiceSettings settings)
    {
        _decoder = codec.CreateDecoder();
        _scratch = new float[codec.MaxSamplesPerFrame];
        _targetSamples = (int)(settings.JitterBuffer.TotalSeconds * codec.SampleRate);
        // Room for a burst of reordered frames to decode at once on top of the target, before trimming kicks in
        _maxBufferedSamples = Math.Max(_targetSamples * 4,
            _targetSamples + codec.MaxSamplesPerFrame * (MaxReorderFrames + 2));
        _resetAfterSilence = settings.SpeakingTimeout.TotalSeconds;
        _rebufferAfterGap = Math.Min(settings.RebufferAfterGap.TotalSeconds, _resetAfterSilence);
        _samples = new SampleRing(_maxBufferedSamples + codec.MaxSamplesPerFrame * (MaxReorderFrames + 1));
    }

    public int BufferedSamples => _samples.Count;

    public bool IsSpeaking(double now)
    {
        return now - _lastFrameAt < _resetAfterSilence;
    }

    public void Receive(ushort sequence, byte[] frame, double now)
    {
        var gap = now - _lastFrameAt;

        // A new burst of talking: forget whatever was outstanding from the last one
        if (gap > _resetAfterSilence)
        {
            _pending.Clear();
            _nextSequence = sequence;
        }

        // A pause between words (or a network stall) long enough that the player's output has run dry: build up a
        // cushion again, or the audio after it plays with nothing to absorb jitter. The delay this adds lands right
        // after a silence, where nobody notices it.
        if (gap > _rebufferAfterGap)
        {
            _isPlaying = false;
        }

        _lastFrameAt = now;

        // Arrived after we gave up on it
        if (IsBefore(sequence, _nextSequence))
        {
            return;
        }

        _pending[sequence] = frame;
        DecodeReadyFrames();
    }

    /// <summary>
    ///     Takes decoded audio for playback. At the start of each burst of talking (and after each pause within one)
    ///     nothing comes out until the cushion has built up; after that, everything flows through as it arrives.
    /// </summary>
    /// <remarks>
    ///     Players typically drain everything into their own output buffer each frame, which empties this buffer on
    ///     every read. The cushion then lives in the player's buffer, so emptying here must not mean "start buffering
    ///     again": withholding audio until another cushion built up would starve the output and cause a gap (and a pop)
    ///     every time.
    /// </remarks>
    /// <returns>How many samples were written.</returns>
    public int Read(Span<float> output)
    {
        if (!_isPlaying)
        {
            if (_samples.Count < _targetSamples)
            {
                return 0;
            }

            _isPlaying = true;
        }

        return _samples.Read(output);
    }

    private void DecodeReadyFrames()
    {
        while (true)
        {
            if (_pending.Remove(_nextSequence, out var frame))
            {
                Append(_decoder.Decode(frame, _scratch));
            }
            else if (_pending.Keys.Any(s => Distance(_nextSequence, s) >= MaxReorderFrames))
            {
                // Lost: cover the gap and move on
                Append(_decoder.Conceal(_scratch));
            }
            else
            {
                return;
            }

            _nextSequence++;
        }
    }

    private void Append(int count)
    {
        _samples.Write(_scratch.AsSpan(0, count));

        // The sender's clock runs a little faster than ours, or a burst arrived at once: drop the oldest audio so the
        // delay doesn't creep up
        if (_samples.Count > _maxBufferedSamples)
        {
            _samples.Skip(_samples.Count - _targetSamples);
        }
    }

    private static bool IsBefore(ushort a, ushort b)
    {
        return (short)(a - b) < 0;
    }

    private static int Distance(ushort from, ushort to)
    {
        return (short)(to - from);
    }
}

/// <summary>
///     A fixed-size FIFO of samples. Writing past capacity drops the oldest.
/// </summary>
internal sealed class SampleRing
{
    private readonly float[] _buffer;
    private int _start;

    public SampleRing(int capacity)
    {
        _buffer = new float[Math.Max(1, capacity)];
    }

    public int Count { get; private set; }

    public void Write(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
        {
            if (Count == _buffer.Length)
            {
                _start = (_start + 1) % _buffer.Length;
                Count--;
            }

            _buffer[(_start + Count) % _buffer.Length] = sample;
            Count++;
        }
    }

    public int Read(Span<float> output)
    {
        var count = Math.Min(output.Length, Count);
        for (var i = 0; i < count; i++)
        {
            output[i] = _buffer[(_start + i) % _buffer.Length];
        }

        Skip(count);
        return count;
    }

    public void Skip(int count)
    {
        count = Math.Min(count, Count);
        _start = (_start + count) % _buffer.Length;
        Count -= count;
    }
}
