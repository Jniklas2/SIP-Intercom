using System.Net;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using SIPSorceryMedia.Abstractions;

namespace SipIntercom.App;

/// <summary>
/// Microphone and speaker via the Windows multimedia API (NAudio WaveIn/WaveOut).
/// </summary>
/// <remarks>
/// Based on <c>WindowsAudioEndPoint</c> from SIPSorceryMedia.Windows 10.0.22
/// (Copyright © 2020 Aaron Clauson, BSD 3-Clause License, https://github.com/sipsorcery-org/SIPSorceryMedia.Windows).
/// Taken over so the app no longer needs that package, which pulls in the 24 MB Windows SDK projection
/// for its (unused) camera support. Unlike the original it releases the audio devices on close.
/// </remarks>
public sealed class WaveAudioEndPoint : IAudioEndPoint
{
    private const int BitsPerSample = 16;
    private const int InputBufferMilliseconds = 20;
    private const int InputBuffers = 2;
    private const int DefaultSampleRate = 8000;

    private readonly ILogger _logger;
    private readonly IAudioEncoder _audioEncoder;
    private readonly MediaFormatManager<AudioFormat> _formatManager;
    private readonly int _outputDevice;
    private readonly int _inputDevice;

    private WaveFormat? _sinkFormat;
    private WaveFormat? _sourceFormat;
    private WaveOut? _waveOut;
    private BufferedWaveProvider? _waveProvider;
    private WaveIn? _waveIn;

    private bool _sourceStarted, _sinkStarted, _sourcePaused, _sinkPaused, _sourceClosed, _sinkClosed;

    public event EncodedSampleDelegate? OnAudioSourceEncodedSample;
    public event Action<EncodedAudioFrame>? OnAudioSourceEncodedFrameReady;
    public event SourceErrorDelegate? OnAudioSourceError;
    public event SourceErrorDelegate? OnAudioSinkError;

    [Obsolete("The audio source only generates encoded samples.")]
    public event RawAudioSampleDelegate? OnAudioSourceRawSample { add { } remove { } }

    /// <param name="outputDevice">WaveOut device number, -1 = Windows default.</param>
    /// <param name="inputDevice">WaveIn device number, -1 = Windows default.</param>
    public WaveAudioEndPoint(IAudioEncoder audioEncoder, int outputDevice, int inputDevice, ILogger logger)
    {
        _logger = logger;
        _audioEncoder = audioEncoder;
        _formatManager = new MediaFormatManager<AudioFormat>(audioEncoder.SupportedFormats);
        _outputDevice = outputDevice;
        _inputDevice = inputDevice;

        InitPlaybackDevice(DefaultSampleRate, 1);
        if (audioEncoder.SupportedFormats is { Count: 1 })
        {
            SetAudioSinkFormat(audioEncoder.SupportedFormats[0]);
        }

        InitCaptureDevice(DefaultSampleRate, 1);
        if (audioEncoder.SupportedFormats is { Count: 1 })
        {
            SetAudioSourceFormat(audioEncoder.SupportedFormats[0]);
        }
    }

    public void RestrictFormats(Func<AudioFormat, bool> filter) => _formatManager.RestrictFormats(filter);

    public List<AudioFormat> GetAudioSourceFormats() => _formatManager.GetSourceFormats();

    public List<AudioFormat> GetAudioSinkFormats() => _formatManager.GetSourceFormats();

    public bool HasEncodedAudioSubscribers() => OnAudioSourceEncodedSample != null;

    public bool IsAudioSourcePaused() => _sourcePaused;

    public bool IsAudioSinkPaused() => _sinkPaused;

    public void ExternalAudioSourceRawSample(AudioSamplingRatesEnum samplingRate, uint durationMilliseconds, short[] sample) =>
        throw new NotImplementedException();

    public void SetAudioSourceFormat(AudioFormat audioFormat)
    {
        _formatManager.SetSelectedFormat(audioFormat);
        var selected = _formatManager.SelectedFormat;
        if (WaveIn.DeviceCount > 0 && _sourceFormat != null && _sourceFormat.SampleRate != selected.ClockRate)
        {
            _logger.LogDebug("Audio capture rate {Current} -> {Selected} Hz.", _sourceFormat.SampleRate, selected.ClockRate);
            InitCaptureDevice(selected.ClockRate, selected.ChannelCount);
        }
    }

    public void SetAudioSinkFormat(AudioFormat audioFormat)
    {
        _formatManager.SetSelectedFormat(audioFormat);
        var selected = _formatManager.SelectedFormat;
        if (_sinkFormat != null && _sinkFormat.SampleRate != selected.ClockRate)
        {
            _logger.LogDebug("Audio playback rate {Current} -> {Selected} Hz.", _sinkFormat.SampleRate, selected.ClockRate);
            InitPlaybackDevice(selected.ClockRate, selected.ChannelCount);
        }
    }

    public Task Start()
    {
        if (!_sourceStarted && _waveIn != null) StartAudio();
        if (!_sinkStarted && _waveOut != null) StartAudioSink();
        return Task.CompletedTask;
    }

    public Task Close()
    {
        CloseAudio();
        CloseAudioSink();
        return Task.CompletedTask;
    }

    public Task Pause()
    {
        if (!_sourcePaused && _waveIn != null) PauseAudio();
        if (!_sinkPaused && _waveOut != null) PauseAudioSink();
        return Task.CompletedTask;
    }

    public Task Resume()
    {
        if (_sourcePaused && _waveIn != null) ResumeAudio();
        if (_sinkPaused && _waveOut != null) ResumeAudioSink();
        return Task.CompletedTask;
    }

    private void InitPlaybackDevice(int sampleRate, int channels)
    {
        try
        {
            var old = _waveOut;
            _waveOut = null;
            DisposeQuietly(old);

            _sinkFormat = new WaveFormat(sampleRate, BitsPerSample, channels);
            _waveProvider = new BufferedWaveProvider(_sinkFormat) { DiscardOnBufferOverflow = true };
            var waveOut = new WaveOut { DeviceNumber = _outputDevice };
            waveOut.Init(_waveProvider);
            _waveOut = waveOut;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Initialising the playback device failed.");
            OnAudioSinkError?.Invoke("Lautsprecher konnte nicht geöffnet werden: " + ex.Message);
        }
    }

    private void InitCaptureDevice(int sampleRate, int channels)
    {
        if (WaveIn.DeviceCount == 0)
        {
            _logger.LogWarning("No audio capture devices are available.");
            OnAudioSourceError?.Invoke("Kein Mikrofon vorhanden.");
            return;
        }
        if (_inputDevice >= WaveIn.DeviceCount)
        {
            _logger.LogWarning("Audio input device {Index} does not exist (maximum {Max}).", _inputDevice, WaveIn.DeviceCount - 1);
            OnAudioSourceError?.Invoke($"Mikrofon {_inputDevice} gibt es nicht.");
            return;
        }

        var old = _waveIn;
        if (old != null)
        {
            old.DataAvailable -= OnCaptureData;
            _waveIn = null;
            DisposeQuietly(old);
        }

        _sourceFormat = new WaveFormat(sampleRate, BitsPerSample, channels);
        var waveIn = new WaveIn
        {
            BufferMilliseconds = InputBufferMilliseconds,
            NumberOfBuffers = InputBuffers,
            DeviceNumber = _inputDevice,
            WaveFormat = _sourceFormat,
        };
        waveIn.DataAvailable += OnCaptureData;
        _waveIn = waveIn;
    }

    private void OnCaptureData(object? sender, WaveInEventArgs args)
    {
        var pcm = new short[args.BytesRecorded / 2];
        Buffer.BlockCopy(args.Buffer, 0, pcm, 0, args.BytesRecorded);
        var format = _formatManager.SelectedFormat;
        var encoded = _audioEncoder.EncodeAudio(pcm, format);

        OnAudioSourceEncodedSample?.Invoke((uint)encoded.Length, encoded);
        OnAudioSourceEncodedFrameReady?.Invoke(new EncodedAudioFrame(0, format, DurationMs(pcm.Length, format), encoded));
    }

    private static uint DurationMs(int totalSamples, AudioFormat format)
    {
        int perChannel = totalSamples / Math.Max(1, format.ChannelCount);
        return (uint)Math.Round(format.ClockRate > 0 ? perChannel * 1000.0 / format.ClockRate : 0);
    }

    [Obsolete("Use GotEncodedMediaFrame instead.")]
    public void GotAudioRtp(IPEndPoint remoteEndPoint, uint ssrc, uint seqnum, uint timestamp, int payloadID, bool marker, byte[] payload)
    {
        if (_waveProvider == null) return;
        var pcm = ToBytes(_audioEncoder.DecodeAudio(payload, _formatManager.SelectedFormat));
        _waveProvider?.AddSamples(pcm, 0, pcm.Length);
    }

    public void GotEncodedMediaFrame(EncodedAudioFrame frame)
    {
        var format = frame.AudioFormat;
        if (_waveProvider == null || format.IsEmpty() || _sinkClosed)
        {
            return;
        }

        if (_sinkFormat != null && _sinkFormat.SampleRate != format.ClockRate)
        {
            SetAudioSinkFormat(format);
            if (_sinkStarted)
            {
                _waveOut?.Play();
            }
        }

        var pcm = ToBytes(_audioEncoder.DecodeAudio(frame.EncodedAudio, format));
        _waveProvider?.AddSamples(pcm, 0, pcm.Length);
    }

    private static byte[] ToBytes(short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    public Task PauseAudioSink()
    {
        _sinkPaused = true;
        _waveOut?.Pause();
        return Task.CompletedTask;
    }

    public Task ResumeAudioSink()
    {
        _sinkPaused = false;
        _waveOut?.Play();
        return Task.CompletedTask;
    }

    public Task StartAudioSink()
    {
        if (!_sinkStarted)
        {
            _sinkStarted = true;
            _waveOut?.Play();
        }
        return Task.CompletedTask;
    }

    public Task CloseAudioSink()
    {
        if (!_sinkClosed)
        {
            _sinkClosed = true;
            var waveOut = _waveOut;
            _waveOut = null;
            DisposeQuietly(waveOut);
        }
        return Task.CompletedTask;
    }

    public Task PauseAudio()
    {
        _sourcePaused = true;
        _waveIn?.StopRecording();
        return Task.CompletedTask;
    }

    public Task ResumeAudio()
    {
        _sourcePaused = false;
        _waveIn?.StartRecording();
        return Task.CompletedTask;
    }

    public Task StartAudio()
    {
        if (!_sourceStarted)
        {
            _sourceStarted = true;
            _waveIn?.StartRecording();
        }
        return Task.CompletedTask;
    }

    public Task CloseAudio()
    {
        if (!_sourceClosed)
        {
            _sourceClosed = true;
            var waveIn = _waveIn;
            _waveIn = null;
            if (waveIn != null)
            {
                waveIn.DataAvailable -= OnCaptureData;
                DisposeQuietly(waveIn);
            }
        }
        return Task.CompletedTask;
    }

    private void DisposeQuietly(IDisposable? device)
    {
        try
        {
            device?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Releasing an audio device failed.");
        }
    }
}
