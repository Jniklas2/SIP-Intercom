using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using SipIntercom.Core;
using SIPSorceryMedia.Abstractions;

namespace SipIntercom.Core.Tests;

public class VideoSdpTests
{
    private const string Offer =
        "v=0\r\n" +
        "o=- 1 1 IN IP4 192.168.1.20\r\n" +
        "s=-\r\n" +
        "c=IN IP4 192.168.1.20\r\n" +
        "t=0 0\r\n" +
        "m=audio 10000 RTP/AVP 8 101\r\n" +
        "a=rtpmap:8 PCMA/8000\r\n" +
        "a=rtpmap:101 telephone-event/8000\r\n" +
        "a=fmtp:101 0-15\r\n" +
        "m=video 10002 RTP/AVP 99 100\r\n" +
        "a=rtpmap:99 H264/90000\r\n" +
        "a=fmtp:99 profile-level-id=42801F; packetization-mode=0\r\n" +
        "a=rtpmap:100 H264/90000\r\n" +
        "a=fmtp:100 packetization-mode=0\r\n" +
        "a=sendrecv\r\n";

    [Fact]
    public void Removes_packetization_mode_zero_from_h264_only()
    {
        var result = VideoSdp.NormalizeOffer(Offer, out var changes);

        Assert.Equal(2, changes.Count);
        Assert.Contains("a=fmtp:99 profile-level-id=42801F\r\n", result);
        Assert.DoesNotContain("a=fmtp:100", result);
        Assert.DoesNotContain("packetization-mode", result);
        Assert.Contains("a=fmtp:101 0-15\r\n", result);
        Assert.EndsWith("a=sendrecv\r\n", result);
    }

    [Fact]
    public void Leaves_packetization_mode_one_untouched()
    {
        var offer = Offer.Replace("packetization-mode=0", "packetization-mode=1");

        var result = VideoSdp.NormalizeOffer(offer, out var changes);

        Assert.Empty(changes);
        Assert.Same(offer, result);
    }

    [Fact]
    public void Handles_missing_sdp()
    {
        Assert.Equal("", VideoSdp.NormalizeOffer(null, out var changes));
        Assert.Empty(changes);
    }

    [Fact]
    public void Describes_and_detects_video()
    {
        Assert.Equal("audio 10000 (8 101), video 10002 (99 100)", VideoSdp.DescribeMedia(Offer));
        Assert.True(VideoSdp.OffersVideo(Offer));
        Assert.False(VideoSdp.OffersVideo(Offer.Replace("m=video 10002", "m=video 0")));
        Assert.False(VideoSdp.OffersVideo(Offer[..Offer.IndexOf("m=video", StringComparison.Ordinal)]));
    }

    [Fact]
    public void Reads_sprop_parameter_sets_as_annex_b()
    {
        // SPS 67 42 00 1F, PPS 68 CE 3C 80 (the second one without base64 padding as some devices send it).
        Assert.True(VideoSdp.TryGetH264ParameterSets("packetization-mode=1;sprop-parameter-sets=Z0IAHw==,aM48gA", out var sets));
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x67, 0x42, 0x00, 0x1F, 0, 0, 0, 1, 0x68, 0xCE, 0x3C, 0x80 }, sets);
        Assert.False(VideoSdp.TryGetH264ParameterSets("packetization-mode=1", out _));
        Assert.False(VideoSdp.TryGetH264ParameterSets(null, out _));
    }

    [Fact]
    public void Finds_nal_types()
    {
        var accessUnit = new byte[] { 0, 0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 0, 1, 0x65, 3, 4 };
        Assert.Equal(new[] { 7, 8, 5 }, VideoSdp.GetH264NalTypes(accessUnit));
    }

    private sealed class RecordingSink : IVideoSink
    {
        public List<byte[]> Frames { get; } = new();
#pragma warning disable CS0067
        public event VideoSinkSampleDecodedDelegate? OnVideoSinkDecodedSample;
        public event VideoSinkSampleDecodedFasterDelegate? OnVideoSinkDecodedSampleFaster;
#pragma warning restore CS0067
        public void GotVideoRtp(IPEndPoint remoteEndPoint, uint ssrc, uint seqnum, uint timestamp, int payloadID, bool marker, byte[] payload) { }
        public void GotVideoFrame(IPEndPoint remoteEndPoint, uint timestamp, byte[] payload, VideoFormat format) => Frames.Add(payload);
        public List<VideoFormat> GetVideoSinkFormats() => new();
        public void SetVideoSinkFormat(VideoFormat videoFormat) { }
        public void RestrictFormats(Func<VideoFormat, bool> filter) { }
        public Task PauseVideoSink() => Task.CompletedTask;
        public Task ResumeVideoSink() => Task.CompletedTask;
        public Task StartVideoSink() => Task.CompletedTask;
        public Task CloseVideoSink() => Task.CompletedTask;
    }

    [Fact]
    public void Adapter_adds_parameter_sets_from_sdp_to_key_frames_without_them()
    {
        var inner = new RecordingSink();
        var adapter = new VideoSinkAdapter(inner, NullLogger.Instance);
        var format = new VideoFormat(VideoCodecsEnum.H264, 99, VideoFormat.DEFAULT_CLOCK_RATE, "sprop-parameter-sets=Z0IAHw==,aM48gA==");
        var ep = new IPEndPoint(IPAddress.Loopback, 1);

        var idr = new byte[] { 0, 0, 0, 1, 0x65, 1, 2 };
        var nonIdr = new byte[] { 0, 0, 0, 1, 0x41, 1, 2 };
        var idrWithSps = new byte[] { 0, 0, 0, 1, 0x67, 9, 0, 0, 0, 1, 0x65, 1 };

        adapter.GotVideoFrame(ep, 0, idr, format);
        adapter.GotVideoFrame(ep, 1, nonIdr, format);
        adapter.GotVideoFrame(ep, 2, idrWithSps, format);

        Assert.Equal(new[] { 7, 8, 5 }, VideoSdp.GetH264NalTypes(inner.Frames[0]));
        Assert.Same(nonIdr, inner.Frames[1]);
        Assert.Same(idrWithSps, inner.Frames[2]);
        Assert.Equal(3, adapter.FramesReceived);
        Assert.Equal(2, adapter.KeyFramesReceived);
        Assert.Equal(1, adapter.ParameterSetsInjected);
    }
}
