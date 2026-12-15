using System.Net;
using Android.Media;
using Android.Views;
using Microsoft.Extensions.Logging;
using SIPSorceryMedia.Abstractions;

namespace SipIntercom.Android;

/// <summary>
/// The surface the call screen shows the video on. The decoder renders directly into it,
/// no picture passes through managed code.
/// </summary>
public static class VideoSurface
{
    private static Surface? _current;

    public static Surface? Current => _current;

    /// <summary>Raised when the call screen created or destroyed its surface.</summary>
    public static event Action? Changed;

    public static void Set(Surface? surface)
    {
        _current = surface;
        Changed?.Invoke();
    }
}

/// <summary>
/// Decodes the door station's video with the device's hardware decoder (MediaCodec) instead of FFmpeg.
/// Receives complete frames from SIPSorcery: H.264 as Annex B access units, VP8 as whole frames.
/// </summary>
public sealed class MediaCodecVideoSink : IVideoSink, IDisposable
{
    private const string MimeH264 = "video/avc";
    private const string MimeVp8 = "video/x-vnd.on2.vp8";
    private const long InputTimeoutUs = 20_000;
    private const long OutputTimeoutUs = 20_000;

    private readonly ILogger _logger;
    private readonly MediaFormatManager<VideoFormat> _formats;
    private readonly object _lock = new();

    private MediaCodec? _codec;
    private string? _codecMime;
    private Surface? _codecSurface;
    private Thread? _outputThread;
    private volatile bool _running;
    private bool _closed;
    private bool _waitingForKeyFrame = true;
    private long _firstTimestamp = -1;
    private int _width;
    private int _height;
    private int _loggedErrors;

    public event VideoSinkSampleDecodedDelegate? OnVideoSinkDecodedSample;

    public event VideoSinkSampleDecodedFasterDelegate? OnVideoSinkDecodedSampleFaster { add { } remove { } }

    public MediaCodecVideoSink(ILogger logger)
    {
        _logger = logger;
        _formats = new MediaFormatManager<VideoFormat>(SupportedFormats());
        VideoSurface.Changed += OnSurfaceChanged;
    }

    /// <summary>The codecs this device can decode in hardware or software, H.264 first.</summary>
    public static List<VideoFormat> SupportedFormats()
    {
        var formats = new List<VideoFormat>();
        if (HasDecoder(MimeH264))
        {
            formats.Add(new VideoFormat(VideoCodecsEnum.H264, 100, VideoFormat.DEFAULT_CLOCK_RATE, "packetization-mode=1"));
        }
        if (HasDecoder(MimeVp8))
        {
            formats.Add(new VideoFormat(VideoCodecsEnum.VP8, 96));
        }
        return formats;
    }

    public static bool IsAvailable => SupportedFormats().Count > 0;

    private static bool HasDecoder(string mime)
    {
        try
        {
            var list = new MediaCodecList(MediaCodecListKind.RegularCodecs);
            return list.GetCodecInfos()!.Any(info => !info.IsEncoder &&
                info.GetSupportedTypes()!.Any(t => string.Equals(t, mime, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception)
        {
            return false;
        }
    }

    public List<VideoFormat> GetVideoSinkFormats() => _formats.GetSourceFormats();

    public void SetVideoSinkFormat(VideoFormat videoFormat) => _formats.SetSelectedFormat(videoFormat);

    public void RestrictFormats(Func<VideoFormat, bool> filter) => _formats.RestrictFormats(filter);

    public void GotVideoRtp(IPEndPoint remoteEndPoint, uint ssrc, uint seqnum, uint timestamp, int payloadID, bool marker, byte[] payload) =>
        throw new NotSupportedException("The RTP session delivers whole frames (GotVideoFrame).");

    public void GotVideoFrame(IPEndPoint remoteEndPoint, uint timestamp, byte[] payload, VideoFormat format)
    {
        if (payload == null || payload.Length == 0) return;

        string? mime = format.Codec switch
        {
            VideoCodecsEnum.H264 => MimeH264,
            VideoCodecsEnum.VP8 => MimeVp8,
            _ => null,
        };
        if (mime == null) return;

        lock (_lock)
        {
            if (_closed) return;

            bool keyFrame = IsKeyFrame(format.Codec, payload);
            if (_codec == null || _codecMime != mime || _codecSurface != VideoSurface.Current)
            {
                // A (new) decoder can only start with a key frame.
                if (!keyFrame || VideoSurface.Current is not { IsValid: true }) return;
                StartCodec(mime);
                if (_codec == null) return;
            }
            else if (_waitingForKeyFrame && !keyFrame)
            {
                return;
            }
            _waitingForKeyFrame = false;

            Queue(payload, timestamp);
        }
    }

    private void Queue(byte[] payload, uint timestamp)
    {
        try
        {
            int index = _codec!.DequeueInputBuffer(InputTimeoutUs);
            if (index < 0)
            {
                return; // Decoder busy: drop this frame rather than delaying the RTP thread.
            }

            var buffer = _codec.GetInputBuffer(index)!;
            buffer.Clear();
            if (payload.Length > buffer.Capacity())
            {
                _logger.LogWarning("Video frame of {Bytes} bytes is larger than the decoder buffer ({Capacity}).", payload.Length, buffer.Capacity());
                _codec.QueueInputBuffer(index, 0, 0, 0, 0);
                _waitingForKeyFrame = true;
                return;
            }
            buffer.Put(payload);

            if (_firstTimestamp < 0) _firstTimestamp = timestamp;
            long ptsUs = (long)unchecked((uint)(timestamp - (uint)_firstTimestamp)) * 1000 / 90;
            _codec.QueueInputBuffer(index, 0, payload.Length, ptsUs, 0);
        }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _loggedErrors) <= 3)
            {
                _logger.LogWarning(ex, "Passing a video frame to the decoder failed, restarting it at the next key frame.");
            }
            StopCodec();
        }
    }

    private void StartCodec(string mime)
    {
        StopCodec();
        var surface = VideoSurface.Current!;
        try
        {
            // The real size comes from the stream; the decoder only needs a plausible maximum here.
            var mediaFormat = MediaFormat.CreateVideoFormat(mime, 1920, 1080);
            mediaFormat.SetInteger(MediaFormat.KeyMaxInputSize, 1920 * 1080);
            var codec = MediaCodec.CreateDecoderByType(mime);
            codec.Configure(mediaFormat, surface, null, MediaCodecConfigFlags.None);
            codec.Start();

            _codec = codec;
            _codecMime = mime;
            _codecSurface = surface;
            _firstTimestamp = -1;
            _running = true;
            _outputThread = new Thread(() => OutputLoop(codec)) { IsBackground = true, Name = "VideoDecoder" };
            _outputThread.Start();
            _logger.LogInformation("Video decoder started: {Codec} ({Mime}).", codec.Name, mime);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Starting the video decoder for {Mime} failed.", mime);
            StopCodec();
        }
    }

    private void OutputLoop(MediaCodec codec)
    {
        var info = new MediaCodec.BufferInfo();
        try
        {
            while (_running)
            {
                int index = codec.DequeueOutputBuffer(info, OutputTimeoutUs);
                if (index >= 0)
                {
                    codec.ReleaseOutputBuffer(index, render: true);
                    // The picture is already on the screen; the phone only counts decoded pictures and their size.
                    OnVideoSinkDecodedSample?.Invoke(Array.Empty<byte>(), (uint)_width, (uint)_height, 0, VideoPixelFormatsEnum.Bgr);
                }
                else if (index == (int)MediaCodecInfoState.OutputFormatChanged)
                {
                    var format = codec.OutputFormat;
                    _width = CropSize(format, "crop-left", "crop-right", MediaFormat.KeyWidth);
                    _height = CropSize(format, "crop-top", "crop-bottom", MediaFormat.KeyHeight);
                    _logger.LogInformation("Video decoder output: {Width}x{Height}.", _width, _height);
                }
            }
        }
        catch (Exception ex) when (_running)
        {
            _logger.LogWarning(ex, "Video decoder output failed.");
        }
        catch (Exception)
        {
            // Stopped while waiting for output.
        }
    }

    private static int CropSize(MediaFormat format, string startKey, string endKey, string sizeKey)
    {
        if (format.ContainsKey(startKey) && format.ContainsKey(endKey))
        {
            return format.GetInteger(endKey) - format.GetInteger(startKey) + 1;
        }
        return format.GetInteger(sizeKey);
    }

    private void StopCodec()
    {
        var codec = _codec;
        var thread = _outputThread;
        _codec = null;
        _codecMime = null;
        _codecSurface = null;
        _outputThread = null;
        _running = false;
        _waitingForKeyFrame = true;
        if (codec == null) return;

        thread?.Join(500);
        try
        {
            codec.Stop();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stopping the video decoder failed.");
        }
        codec.Release();
    }

    private void OnSurfaceChanged()
    {
        lock (_lock)
        {
            // The old surface is gone (screen rotated, closed); start again with the next key frame on the new one.
            if (_codec != null && _codecSurface != VideoSurface.Current)
            {
                _logger.LogDebug("Video surface changed, restarting the decoder at the next key frame.");
                StopCodec();
            }
        }
    }

    /// <summary>True if the frame can be decoded on its own (H.264 IDR picture or VP8 key frame).</summary>
    internal static bool IsKeyFrame(VideoCodecsEnum codec, byte[] frame) => codec switch
    {
        // VP8 frame tag (RFC 6386, 9.1): bit 0 of the first byte is 0 for a key frame.
        VideoCodecsEnum.VP8 => frame.Length > 0 && (frame[0] & 0x01) == 0,
        VideoCodecsEnum.H264 => Core.VideoSdp.GetH264NalTypes(frame).Contains(5),
        _ => false,
    };

    public Task PauseVideoSink() => Task.CompletedTask;

    public Task ResumeVideoSink() => Task.CompletedTask;

    public Task StartVideoSink() => Task.CompletedTask;

    public Task CloseVideoSink()
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        VideoSurface.Changed -= OnSurfaceChanged;
        lock (_lock)
        {
            _closed = true;
            StopCodec();
        }
    }
}
