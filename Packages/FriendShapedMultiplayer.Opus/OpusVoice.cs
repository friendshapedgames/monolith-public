using Concentus;
using Concentus.Enums;
using FriendShapedMultiplayer.Voice;

namespace FriendShapedMultiplayer.Opus;

/// <summary>
///     Opus at 48 kHz mono, 20 ms frames, through Concentus (pure C#, so it runs everywhere without native libraries).
/// </summary>
public sealed class OpusVoiceCodec : IVoiceCodec
{
    public const int Rate = 48000;

    /// <summary>
    ///     20 ms at 48 kHz.
    /// </summary>
    public const int FrameSamples = 960;

    static OpusVoiceCodec()
    {
        // Stay managed: a native libopus isn't shipped, and looking for one only adds a startup failure to log
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
    }

    public byte Id => VoiceCodecIds.Opus;
    public int SampleRate => Rate;
    public int MaxSamplesPerFrame => FrameSamples;

    public IVoiceDecoder CreateDecoder()
    {
        return new OpusVoiceDecoder();
    }

    private sealed class OpusVoiceDecoder : IVoiceDecoder
    {
        private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(Rate, 1, null);

        public int Decode(ReadOnlySpan<byte> frame, Span<float> output)
        {
            try
            {
                return _decoder.Decode(frame, output, FrameSamples, false);
            }
            catch (Exception exception) when (exception is ArgumentException or OpusException)
            {
                // A corrupt frame from the network is just a lost frame
                return Conceal(output);
            }
        }

        public int Conceal(Span<float> output)
        {
            // An empty frame asks Opus to invent a plausible continuation of what came before
            return _decoder.Decode(ReadOnlySpan<byte>.Empty, output, FrameSamples, false);
        }
    }
}

/// <summary>
///     Encodes microphone audio the game feeds in (<see cref="PushSamples" />) into Opus frames. In Godot, read an
///     <c>AudioEffectCapture</c> on the microphone's bus each frame and push what it returns.
/// </summary>
public sealed class OpusVoiceSource : IVoiceSource
{
    private const int MaxFrameBytes = 1275;

    private readonly IOpusEncoder _encoder;
    private readonly byte[] _encoded = new byte[MaxFrameBytes];
    private readonly float[] _frame = new float[OpusVoiceCodec.FrameSamples];
    private readonly Queue<byte[]> _frames = new();
    private int _frameFill;

    // Resampler state: position between the previous and next input sample
    private float _previousSample;
    private double _resamplePosition;

    /// <param name="bitrate">Bits per second. 24 kbps is clear speech; voice chat rarely needs more than 32.</param>
    public OpusVoiceSource(int bitrate = 24000)
    {
        _ = new OpusVoiceCodec(); // runs its static setup
        _encoder = OpusCodecFactory.CreateEncoder(OpusVoiceCodec.Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP, null);
        _encoder.Bitrate = bitrate;
        _encoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
        // Lets a listener rebuild a lost frame from the next one
        _encoder.UseInbandFEC = true;
        _encoder.PacketLossPercent = 10;
    }

    public bool IsCapturing { get; private set; }

    public void Start()
    {
        IsCapturing = true;
    }

    /// <summary>
    ///     Stops capturing. A partly filled frame is padded with silence and sent, so the end of a sentence isn't cut.
    /// </summary>
    public void Stop()
    {
        if (IsCapturing && _frameFill > 0)
        {
            _frame.AsSpan(_frameFill).Clear();
            EncodeFrame();
        }

        IsCapturing = false;
        _frameFill = 0;
    }

    /// <summary>
    ///     Feeds captured audio in. Ignored while not capturing.
    /// </summary>
    /// <param name="samples">Mono samples, -1 to 1.</param>
    /// <param name="sampleRate">Their rate; resampled to 48 kHz if different (Godot often mixes at 44.1 kHz).</param>
    public void PushSamples(ReadOnlySpan<float> samples, int sampleRate)
    {
        if (!IsCapturing)
        {
            return;
        }

        if (sampleRate == OpusVoiceCodec.Rate)
        {
            foreach (var sample in samples)
            {
                Add(sample);
            }

            return;
        }

        // Linear interpolation: plenty for speech, and has no state beyond the last sample
        var step = (double)sampleRate / OpusVoiceCodec.Rate;
        foreach (var sample in samples)
        {
            while (_resamplePosition < 1)
            {
                Add(_previousSample + (sample - _previousSample) * (float)_resamplePosition);
                _resamplePosition += step;
            }

            _resamplePosition -= 1;
            _previousSample = sample;
        }
    }

    public bool TryReadFrame(out byte[] frame)
    {
        return _frames.TryDequeue(out frame!);
    }

    private void Add(float sample)
    {
        _frame[_frameFill++] = sample;
        if (_frameFill == _frame.Length)
        {
            EncodeFrame();
            _frameFill = 0;
        }
    }

    private void EncodeFrame()
    {
        var length = _encoder.Encode(_frame, OpusVoiceCodec.FrameSamples, _encoded, _encoded.Length);
        if (length > 0)
        {
            _frames.Enqueue(_encoded.AsSpan(0, length).ToArray());
        }
    }
}
