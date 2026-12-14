using SIPSorceryMedia.Abstractions;

namespace SipIntercom.Core;

/// <summary>
/// Wraps an audio encoder and encodes silence instead of the microphone signal while muted.
/// RTP keeps flowing, so the PBX does not run into an RTP timeout.
/// </summary>
public sealed class MutableAudioEncoder : IAudioEncoder
{
    private readonly IAudioEncoder _inner;
    private volatile bool _muted;

    public MutableAudioEncoder(IAudioEncoder inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public bool Muted
    {
        get => _muted;
        set => _muted = value;
    }

    public List<AudioFormat> SupportedFormats => _inner.SupportedFormats;

    public byte[] EncodeAudio(short[] pcm, AudioFormat format) =>
        _inner.EncodeAudio(_muted ? new short[pcm.Length] : pcm, format);

    public short[] DecodeAudio(byte[] encodedSample, AudioFormat format) =>
        _inner.DecodeAudio(encodedSample, format);
}
