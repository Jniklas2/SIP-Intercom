using Microsoft.Extensions.Logging;
using NAudio.Wave;
using SipIntercom.Core;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.FFmpeg;

namespace SipIntercom.App;

/// <summary>
/// Microphone and speaker via the Windows audio API, door station video decoded by FFmpeg.
/// </summary>
public sealed class WindowsMediaFactory : ICallMediaFactory
{
    private const int DefaultDevice = -1; // WAVE_MAPPER = Windows default device.

    private readonly AudioSettings _audio;
    private readonly bool _videoAvailable;
    private readonly ILogger _logger;

    public WindowsMediaFactory(AudioSettings audio, bool videoAvailable, ILogger logger)
    {
        _audio = audio;
        _videoAvailable = videoAvailable;
        _logger = logger;
    }

    public MediaEndPoints CreateMediaEndPoints(IAudioEncoder audioEncoder)
    {
        int output = FindDevice(_audio.OutputDevice, WaveOut.DeviceCount, i => WaveOut.GetCapabilities(i).ProductName, "Lautsprecher");
        int input = FindDevice(_audio.InputDevice, WaveIn.DeviceCount, i => WaveIn.GetCapabilities(i).ProductName, "Mikrofon");

        var audio = new WaveAudioEndPoint(audioEncoder, output, input, _logger);

        IVideoSink? videoSink = null;
        if (_videoAvailable)
        {
            try
            {
                var endPoint = new FFmpegVideoEndPoint();
                // The bundled FFmpeg only contains decoders for H.264, H.265, VP8 and VP9.
                endPoint.RestrictFormats(f => f.Codec != VideoCodecsEnum.AV1);
                videoSink = endPoint;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Creating the FFmpeg video decoder failed, continuing without video.");
            }
        }

        return new MediaEndPoints
        {
            AudioSource = audio,
            AudioSink = audio,
            VideoSink = videoSink,
        };
    }

    private int FindDevice(string? wanted, int count, Func<int, string> getName, string kind)
    {
        if (string.IsNullOrWhiteSpace(wanted))
        {
            return DefaultDevice;
        }

        for (int i = 0; i < count; i++)
        {
            var name = getName(i);
            if (name.Contains(wanted, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Using {Kind} {Index}: {Name}.", kind, i, name);
                return i;
            }
        }

        var available = string.Join(", ", Enumerable.Range(0, count).Select(getName));
        _logger.LogWarning("{Kind} \"{Wanted}\" not found, using the Windows default. Available: {Available}", kind, wanted, available);
        return DefaultDevice;
    }
}
