namespace FriendShapedMultiplayer.Voice;

/// <summary>
///     Where the local player's voice comes from, already compressed into frames ready to send. Steam's records the
///     microphone itself; others are fed samples by the game.
/// </summary>
public interface IVoiceSource
{
    bool IsCapturing { get; }

    void Start();

    void Stop();

    /// <summary>
    ///     The next compressed frame, if one is ready. Call until it returns false.
    /// </summary>
    bool TryReadFrame(out byte[] frame);
}

/// <summary>
///     Turns one speaker's frames back into samples. Decoders keep state between frames, so each speaker gets their
///     own.
/// </summary>
public interface IVoiceDecoder
{
    /// <returns>How many mono samples were written.</returns>
    /// <param name="frame">One compressed frame.</param>
    /// <param name="output">At least <see cref="IVoiceCodec.MaxSamplesPerFrame" /> long.</param>
    int Decode(ReadOnlySpan<byte> frame, Span<float> output);

    /// <summary>
    ///     Invents audio to cover a lost frame (smoothing over the gap), if the codec can.
    /// </summary>
    /// <returns>How many mono samples were written; 0 if the codec can't conceal.</returns>
    int Conceal(Span<float> output);
}

public interface IVoiceCodec
{
    /// <summary>
    ///     Sent with every frame, so a listener using a different codec ignores it instead of decoding noise.
    /// </summary>
    byte Id { get; }

    /// <summary>
    ///     Samples per second of decoded audio (mono).
    /// </summary>
    int SampleRate { get; }

    /// <summary>
    ///     The most samples one frame can decode to.
    /// </summary>
    int MaxSamplesPerFrame { get; }

    IVoiceDecoder CreateDecoder();
}

/// <summary>
///     Codec ids used by the built-in codecs. Games adding their own should start at 100.
/// </summary>
public static class VoiceCodecIds
{
    public const byte Steam = 1;
    public const byte Opus = 2;
}
