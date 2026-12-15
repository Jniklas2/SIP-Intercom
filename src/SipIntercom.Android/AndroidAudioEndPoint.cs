using System.Net;
using Android.Media;
using Android.Media.Audiofx;
using Microsoft.Extensions.Logging;
using SIPSorceryMedia.Abstractions;
using AudioFormat = SIPSorceryMedia.Abstractions.AudioFormat;

// SpeakerphoneOn is deprecated from Android 14, but the target devices run Android 10 and it still works there.
#pragma warning disable CA1422

namespace SipIntercom.Android;

/// <summary>
/// Microphone and speaker via AudioRecord/AudioTrack in voice communication mode, so that the
/// device's echo canceller and noise suppression are used (a wall tablet always talks hands-free).
/// </summary>
public sealed class AndroidAudioEndPoint : IAudioEndPoint
{
    private const int FrameMilliseconds = 20;

    private readonly IAudioEncoder _encoder;
    private readonly MediaFormatManager<AudioFormat> _formats;
    private readonly AudioManager? _audioManager;
    private readonly ILogger _logger;
    private readonly object _lock = new();

    private AudioRecord? _record;
    private AudioTrack? _track;
    private AcousticEchoCanceler? _echoCanceler;
    private NoiseSuppressor? _noiseSuppressor;
    private Thread? _captureThread;
    private int _trackRate;
    private volatile bool _capturing;
    private volatile bool _paused;
    private bool _closed;

    public event EncodedSampleDelegate? OnAudioSourceEncodedSample;
    public event Action<EncodedAudioFrame>? OnAudioSourceEncodedFrameReady;
    public event SourceErrorDelegate? OnAudioSourceError;
    public event SourceErrorDelegate? OnAudioSinkError;

    [Obsolete("The audio source only generates encoded samples.")]
    public event RawAudioSampleDelegate? OnAudioSourceRawSample { add { } remove { } }

    public AndroidAudioEndPoint(IAudioEncoder encoder, AudioManager? audioManager, ILogger logger)
    {
        _encoder = encoder;
        _formats = new MediaFormatManager<AudioFormat>(encoder.SupportedFormats);
        _audioManager = audioManager;
        _logger = logger;
    }

    public void RestrictFormats(Func<AudioFormat, bool> filter) => _formats.RestrictFormats(filter);

    public List<AudioFormat> GetAudioSourceFormats() => _formats.GetSourceFormats();

    public List<AudioFormat> GetAudioSinkFormats() => _formats.GetSourceFormats();

    public bool HasEncodedAudioSubscribers() => OnAudioSourceEncodedSample != null;

    public bool IsAudioSourcePaused() => _paused;

    public bool IsAudioSinkPaused() => _paused;

    public void ExternalAudioSourceRawSample(AudioSamplingRatesEnum samplingRate, uint durationMilliseconds, short[] sample) =>
        throw new NotImplementedException();

    public void SetAudioSourceFormat(AudioFormat audioFormat) => _formats.SetSelectedFormat(audioFormat);

    public void SetAudioSinkFormat(AudioFormat audioFormat) => _formats.SetSelectedFormat(audioFormat);

    public Task Start()
    {
        lock (_lock)
        {
            if (_closed || _capturing) return Task.CompletedTask;

            if (_audioManager != null)
            {
                _audioManager.Mode = Mode.InCommunication;
                _audioManager.SpeakerphoneOn = true;
            }

            StartCapture(_formats.SelectedFormat);
            EnsureTrack(_formats.SelectedFormat.ClockRate);
        }
        return Task.CompletedTask;
    }

    public Task Close()
    {
        lock (_lock)
        {
            if (_closed) return Task.CompletedTask;
            _closed = true;
            _capturing = false;
        }

        _captureThread?.Join(500);
        Release();

        if (_audioManager != null)
        {
            _audioManager.SpeakerphoneOn = false;
            _audioManager.Mode = Mode.Normal;
        }
        return Task.CompletedTask;
    }

    public Task Pause()
    {
        _paused = true;
        return Task.CompletedTask;
    }

    public Task Resume()
    {
        _paused = false;
        return Task.CompletedTask;
    }

    public Task PauseAudio() => Pause();
    public Task ResumeAudio() => Resume();
    public Task StartAudio() => Start();
    public Task CloseAudio() => Close();
    public Task PauseAudioSink() => Task.CompletedTask;
    public Task ResumeAudioSink() => Task.CompletedTask;
    public Task StartAudioSink() => Start();
    public Task CloseAudioSink() => Close();

    private void StartCapture(AudioFormat format)
    {
        int rate = format.ClockRate;
        int frameBytes = rate * FrameMilliseconds / 1000 * 2;
        int minBuffer = AudioRecord.GetMinBufferSize(rate, ChannelIn.Mono, Encoding.Pcm16bit);
        if (minBuffer <= 0)
        {
            _logger.LogWarning("The microphone does not support {Rate} Hz.", rate);
            OnAudioSourceError?.Invoke($"Mikrofon unterstützt {rate} Hz nicht.");
            return;
        }

        var record = new AudioRecord(AudioSource.VoiceCommunication, rate, ChannelIn.Mono, Encoding.Pcm16bit,
            Math.Max(minBuffer, frameBytes * 4));
        if (record.State != State.Initialized)
        {
            record.Release();
            _logger.LogWarning("Opening the microphone failed (permission missing?).");
            OnAudioSourceError?.Invoke("Mikrofon konnte nicht geöffnet werden.");
            return;
        }

        if (AcousticEchoCanceler.IsAvailable)
        {
            _echoCanceler = AcousticEchoCanceler.Create(record.AudioSessionId);
            _echoCanceler?.SetEnabled(true);
        }
        if (NoiseSuppressor.IsAvailable)
        {
            _noiseSuppressor = NoiseSuppressor.Create(record.AudioSessionId);
            _noiseSuppressor?.SetEnabled(true);
        }
        _logger.LogInformation("Microphone open: {Rate} Hz, echo canceller {Aec}, noise suppressor {Ns}.",
            rate, _echoCanceler != null ? "on" : "not available", _noiseSuppressor != null ? "on" : "not available");

        _record = record;
        _capturing = true;
        record.StartRecording();
        _captureThread = new Thread(() => CaptureLoop(record, format, frameBytes / 2))
        {
            IsBackground = true,
            Name = "AudioCapture",
            Priority = ThreadPriority.Highest,
        };
        _captureThread.Start();
    }

    private void CaptureLoop(AudioRecord record, AudioFormat format, int samplesPerFrame)
    {
        global::Android.OS.Process.SetThreadPriority(global::Android.OS.ThreadPriority.UrgentAudio);
        var pcm = new short[samplesPerFrame];
        try
        {
            while (_capturing)
            {
                int read = 0;
                while (read < pcm.Length && _capturing)
                {
                    int n = record.Read(pcm, read, pcm.Length - read);
                    if (n <= 0)
                    {
                        _logger.LogWarning("Reading from the microphone failed ({Result}).", n);
                        return;
                    }
                    read += n;
                }
                if (!_capturing) break;
                if (_paused) continue;

                var encoded = _encoder.EncodeAudio(pcm, format);
                OnAudioSourceEncodedSample?.Invoke((uint)encoded.Length, encoded);
                OnAudioSourceEncodedFrameReady?.Invoke(new EncodedAudioFrame(0, format, FrameMilliseconds, encoded));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Audio capture stopped.");
        }
    }

    [Obsolete("Use GotEncodedMediaFrame instead.")]
    public void GotAudioRtp(IPEndPoint remoteEndPoint, uint ssrc, uint seqnum, uint timestamp, int payloadID, bool marker, byte[] payload) =>
        Play(payload, _formats.SelectedFormat);

    public void GotEncodedMediaFrame(EncodedAudioFrame frame)
    {
        if (!frame.AudioFormat.IsEmpty())
        {
            Play(frame.EncodedAudio, frame.AudioFormat);
        }
    }

    private void Play(byte[] encoded, AudioFormat format)
    {
        AudioTrack? track;
        lock (_lock)
        {
            if (_closed) return;
            track = EnsureTrack(format.ClockRate);
        }
        if (track == null) return;

        var pcm = _encoder.DecodeAudio(encoded, format);
        // Non-blocking: if the buffer is full (we fall behind), drop instead of delaying the RTP thread.
        track.Write(pcm, 0, pcm.Length, WriteMode.NonBlocking);
    }

    private AudioTrack? EnsureTrack(int rate)
    {
        if (_track != null && _trackRate == rate) return _track;

        try
        {
            if (_track != null)
            {
                _logger.LogDebug("Audio playback rate {Current} -> {Rate} Hz.", _trackRate, rate);
                _track.Stop();
                _track.Release();
                _track = null;
            }

            int minBuffer = AudioTrack.GetMinBufferSize(rate, ChannelOut.Mono, Encoding.Pcm16bit);
            var attributes = new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.VoiceCommunication)!
                .SetContentType(AudioContentType.Speech)!
                .Build()!;
            var format = new global::Android.Media.AudioFormat.Builder()
                .SetSampleRate(rate)!
                .SetEncoding(Encoding.Pcm16bit)!
                .SetChannelMask(ChannelOut.Mono)!
                .Build()!;
            var track = new AudioTrack.Builder()
                .SetAudioAttributes(attributes)!
                .SetAudioFormat(format)!
                .SetBufferSizeInBytes(Math.Max(minBuffer, rate * 2 * 200 / 1000))!
                .SetTransferMode(AudioTrackMode.Stream)!
                .Build()!;
            track.Play();
            _track = track;
            _trackRate = rate;
            return track;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Opening the speaker failed.");
            OnAudioSinkError?.Invoke("Lautsprecher konnte nicht geöffnet werden: " + ex.Message);
            return null;
        }
    }

    private void Release()
    {
        lock (_lock)
        {
            try
            {
                _record?.Stop();
            }
            catch (Java.Lang.IllegalStateException)
            {
            }
            _record?.Release();
            _record = null;
            _echoCanceler?.Release();
            _echoCanceler = null;
            _noiseSuppressor?.Release();
            _noiseSuppressor = null;

            try
            {
                _track?.Stop();
            }
            catch (Java.Lang.IllegalStateException)
            {
            }
            _track?.Release();
            _track = null;
        }
    }
}
