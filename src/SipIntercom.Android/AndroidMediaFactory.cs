using Android.Media;
using Microsoft.Extensions.Logging;
using SipIntercom.Core;
using SIPSorceryMedia.Abstractions;

namespace SipIntercom.Android;

/// <summary>Microphone and speaker via AudioRecord/AudioTrack, video via the hardware decoder.</summary>
public sealed class AndroidMediaFactory : ICallMediaFactory
{
    private readonly AudioManager? _audioManager;
    private readonly bool _videoAvailable;
    private readonly ILogger _logger;

    public AndroidMediaFactory(AudioManager? audioManager, bool videoAvailable, ILogger logger)
    {
        _audioManager = audioManager;
        _videoAvailable = videoAvailable;
        _logger = logger;
    }

    public MediaEndPoints CreateMediaEndPoints(IAudioEncoder audioEncoder)
    {
        var audio = new AndroidAudioEndPoint(audioEncoder, _audioManager, _logger);

        IVideoSink? videoSink = null;
        if (_videoAvailable)
        {
            try
            {
                videoSink = new MediaCodecVideoSink(_logger);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Creating the video decoder failed, continuing without video.");
            }
        }

        return new MediaEndPoints
        {
            AudioSource = audio,
            AudioSink = audio,
            VideoSink = videoSink,
        };
    }
}
