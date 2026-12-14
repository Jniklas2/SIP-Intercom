using System.Net;
using Microsoft.Extensions.Logging;
using SIPSorceryMedia.Abstractions;

namespace SipIntercom.Core;

/// <summary>
/// Sits between the RTP session and the real video decoder. It counts the received frames for the
/// diagnostics and adds the H.264 parameter sets from the SDP (<c>sprop-parameter-sets</c>) to key frames
/// that come without them, because the decoder cannot decode anything without SPS/PPS.
/// </summary>
public sealed class VideoSinkAdapter : IVideoSink, IDisposable
{
    private readonly IVideoSink _inner;
    private readonly ILogger _logger;
    private byte[]? _parameterSets;
    private string? _parameterSetsSource;
    private bool _sawInBandParameterSets;
    private long _frames;
    private long _keyFrames;
    private long _injected;
    private int _loggedFirstFrame;

    public VideoSinkAdapter(IVideoSink inner, ILogger logger)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _logger = logger;
    }

    /// <summary>Encoded frames received from the door station.</summary>
    public long FramesReceived => Interlocked.Read(ref _frames);

    /// <summary>Received frames that contain an IDR picture (key frame).</summary>
    public long KeyFramesReceived => Interlocked.Read(ref _keyFrames);

    /// <summary>Key frames to which the SPS/PPS from the SDP were added.</summary>
    public long ParameterSetsInjected => Interlocked.Read(ref _injected);

    public event VideoSinkSampleDecodedDelegate OnVideoSinkDecodedSample
    {
        add => _inner.OnVideoSinkDecodedSample += value;
        remove => _inner.OnVideoSinkDecodedSample -= value;
    }

    public event VideoSinkSampleDecodedFasterDelegate OnVideoSinkDecodedSampleFaster
    {
        add => _inner.OnVideoSinkDecodedSampleFaster += value;
        remove => _inner.OnVideoSinkDecodedSampleFaster -= value;
    }

    public void GotVideoFrame(IPEndPoint remoteEndPoint, uint timestamp, byte[] payload, VideoFormat format)
    {
        long count = Interlocked.Increment(ref _frames);

        if (payload != null && format.Codec == VideoCodecsEnum.H264)
        {
            payload = PrepareH264(payload, format);
        }

        if (Interlocked.Exchange(ref _loggedFirstFrame, 1) == 0)
        {
            _logger.LogInformation("First video frame received: {Codec} (payload {PayloadType}), {Bytes} bytes from {RemoteEndPoint}.",
                format.FormatName, format.FormatID, payload?.Length ?? 0, remoteEndPoint);
        }
        else if (_logger.IsEnabled(LogLevel.Trace))
        {
            _logger.LogTrace("Video frame {Count}: {Bytes} bytes, timestamp {Timestamp}.", count, payload?.Length ?? 0, timestamp);
        }

        _inner.GotVideoFrame(remoteEndPoint, timestamp, payload!, format);
    }

    private byte[] PrepareH264(byte[] payload, VideoFormat format)
    {
        var types = VideoSdp.GetH264NalTypes(payload);
        bool isKeyFrame = types.Contains(5);
        bool hasSps = types.Contains(7);

        if (hasSps && !_sawInBandParameterSets)
        {
            _sawInBandParameterSets = true;
            _logger.LogDebug("The door station sends SPS/PPS in the video stream.");
        }

        if (!isKeyFrame)
        {
            return payload;
        }

        long keyFrames = Interlocked.Increment(ref _keyFrames);
        if (keyFrames == 1)
        {
            _logger.LogInformation("First video key frame received (NAL types {Types}).", string.Join(",", types));
        }

        if (hasSps)
        {
            return payload;
        }

        if (!ReferenceEquals(_parameterSetsSource, format.Parameters))
        {
            _parameterSetsSource = format.Parameters;
            _parameterSets = VideoSdp.TryGetH264ParameterSets(format.Parameters, out var sets) ? sets : null;
            if (_parameterSets == null)
            {
                _logger.LogWarning("Key frame without SPS/PPS and the SDP has no sprop-parameter-sets ({Fmtp}). The decoder may fail.",
                    format.Parameters);
            }
        }

        if (_parameterSets == null)
        {
            return payload;
        }

        if (Interlocked.Increment(ref _injected) == 1)
        {
            _logger.LogInformation("Adding SPS/PPS from the SDP (sprop-parameter-sets) to the key frames.");
        }

        var combined = new byte[_parameterSets.Length + payload.Length];
        Buffer.BlockCopy(_parameterSets, 0, combined, 0, _parameterSets.Length);
        Buffer.BlockCopy(payload, 0, combined, _parameterSets.Length, payload.Length);
        return combined;
    }

    public void GotVideoRtp(IPEndPoint remoteEndPoint, uint ssrc, uint seqnum, uint timestamp, int payloadID, bool marker, byte[] payload) =>
        _inner.GotVideoRtp(remoteEndPoint, ssrc, seqnum, timestamp, payloadID, marker, payload);

    public List<VideoFormat> GetVideoSinkFormats() => _inner.GetVideoSinkFormats();

    public void SetVideoSinkFormat(VideoFormat videoFormat) => _inner.SetVideoSinkFormat(videoFormat);

    public void RestrictFormats(Func<VideoFormat, bool> filter) => _inner.RestrictFormats(filter);

    public Task PauseVideoSink() => _inner.PauseVideoSink();

    public Task ResumeVideoSink() => _inner.ResumeVideoSink();

    public Task StartVideoSink() => _inner.StartVideoSink();

    public Task CloseVideoSink() => _inner.CloseVideoSink();

    /// <summary>Releases the decoder (VoIPMediaSession.Close does not do that).</summary>
    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
