using FriendShapedMultiplayer.Voice;
using Steamworks;

namespace FriendShapedMultiplayer.Steam;

/// <summary>
///     Steam's voice codec: Steam records and compresses, and <c>DecompressVoice</c> turns frames back into audio at the
///     rate Steam recommends for this machine. Players pick their microphone in the Steam client.
/// </summary>
public sealed class SteamVoiceCodec : IVoiceCodec
{
    public SteamVoiceCodec()
    {
        SampleRate = (int)SteamUser.GetVoiceOptimalSampleRate();
    }

    public byte Id => VoiceCodecIds.Steam;
    public int SampleRate { get; }

    /// <summary>
    ///     Steam's frames hold however much audio built up since the last read; half a second is a generous ceiling.
    /// </summary>
    public int MaxSamplesPerFrame => SampleRate / 2;

    public IVoiceDecoder CreateDecoder()
    {
        return new SteamVoiceDecoder(SampleRate, MaxSamplesPerFrame);
    }

    private sealed class SteamVoiceDecoder : IVoiceDecoder
    {
        private readonly byte[] _pcm;
        private readonly uint _sampleRate;
        private byte[] _compressed = new byte[2048];

        /// <param name="sampleRate">Rate to decompress at.</param>
        /// <param name="maxSamples">Largest frame, in samples.</param>
        public SteamVoiceDecoder(int sampleRate, int maxSamples)
        {
            _sampleRate = (uint)sampleRate;
            _pcm = new byte[maxSamples * 2];
        }

        public int Decode(ReadOnlySpan<byte> frame, Span<float> output)
        {
            if (_compressed.Length < frame.Length)
            {
                _compressed = new byte[frame.Length * 2];
            }

            frame.CopyTo(_compressed);
            var result = SteamUser.DecompressVoice(_compressed, (uint)frame.Length, _pcm, (uint)_pcm.Length,
                out var written, _sampleRate);
            if (result != EVoiceResult.k_EVoiceResultOK)
            {
                return 0;
            }

            // 16-bit little-endian PCM to -1..1
            var samples = Math.Min((int)written / 2, output.Length);
            for (var i = 0; i < samples; i++)
            {
                output[i] = (short)(_pcm[i * 2] | (_pcm[i * 2 + 1] << 8)) / 32768f;
            }

            return samples;
        }

        /// <summary>
        ///     Steam's codec has no way to cover a lost frame; the gap is simply skipped.
        /// </summary>
        public int Conceal(Span<float> output)
        {
            return 0;
        }
    }
}

/// <summary>
///     The local microphone through Steam: Steam opens the device, records and compresses.
/// </summary>
public sealed class SteamVoiceSource : IVoiceSource
{
    // Steam's recommended buffer size for GetVoice
    private readonly byte[] _buffer = new byte[8 * 1024];

    public bool IsCapturing { get; private set; }

    public void Start()
    {
        SteamUser.StartVoiceRecording();
        IsCapturing = true;
    }

    /// <summary>
    ///     Steam keeps producing frames for a moment after stopping, so the end of a sentence isn't cut; keep reading.
    /// </summary>
    public void Stop()
    {
        SteamUser.StopVoiceRecording();
        IsCapturing = false;
    }

    public bool TryReadFrame(out byte[] frame)
    {
        frame = Array.Empty<byte>();
        if (SteamUser.GetAvailableVoice(out var available) != EVoiceResult.k_EVoiceResultOK || available == 0)
        {
            return false;
        }

        if (SteamUser.GetVoice(true, _buffer, (uint)_buffer.Length, out var written) != EVoiceResult.k_EVoiceResultOK ||
            written == 0)
        {
            return false;
        }

        frame = _buffer.AsSpan(0, (int)written).ToArray();
        return true;
    }
}
