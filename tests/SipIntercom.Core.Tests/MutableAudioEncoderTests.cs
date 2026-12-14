using SipIntercom.Core;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;

namespace SipIntercom.Core.Tests;

public class MutableAudioEncoderTests
{
    [Fact]
    public void Encodes_silence_while_muted()
    {
        var format = new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMA);
        var encoder = new MutableAudioEncoder(new AudioEncoder());
        var loud = Enumerable.Repeat((short)12000, 160).ToArray();
        var silence = new AudioEncoder().EncodeAudio(new short[160], format);

        var unmuted = encoder.EncodeAudio(loud, format);
        encoder.Muted = true;
        var muted = encoder.EncodeAudio(loud, format);

        Assert.NotEqual(silence, unmuted);
        Assert.Equal(silence, muted);
        Assert.Equal(160, muted.Length);
    }

    [Fact]
    public void Offers_only_g711_and_g722()
    {
        var codecs = IntercomPhone.CreateAudioEncoder().SupportedFormats.Select(f => f.Codec).ToList();
        Assert.Equal(new[] { AudioCodecsEnum.PCMA, AudioCodecsEnum.PCMU, AudioCodecsEnum.G722 }, codecs);
    }
}
