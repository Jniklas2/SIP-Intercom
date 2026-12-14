using System.IO;
using System.Media;
using Serilog;

namespace SipIntercom.App;

/// <summary>
/// Plays the ringtone in a loop: a WAV file from the config or a built-in two-tone chime.
/// </summary>
public sealed class Ringtone
{
    private readonly SoundPlayer _player;
    private bool _playing;

    public Ringtone(string? wavFile)
    {
        if (!string.IsNullOrWhiteSpace(wavFile) && File.Exists(wavFile))
        {
            _player = new SoundPlayer(wavFile);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(wavFile))
            {
                Log.Warning("Ringtone file {File} not found, using the built-in tone.", wavFile);
            }
            _player = new SoundPlayer(new MemoryStream(CreateChime()));
        }

        try
        {
            _player.Load();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Loading the ringtone failed.");
        }
    }

    public void Start()
    {
        if (_playing) return;
        try
        {
            _player.PlayLooping();
            _playing = true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Playing the ringtone failed.");
        }
    }

    public void Stop()
    {
        if (!_playing) return;
        _player.Stop();
        _playing = false;
    }

    /// <summary>"Ding-dong" (E5 / C5 with decay) followed by a pause, as 16 bit mono WAV.</summary>
    private static byte[] CreateChime()
    {
        const int rate = 22050;
        var samples = new short[(int)(rate * 3.0)];

        void Tone(double freq, double start, double length)
        {
            int offset = (int)(start * rate);
            int count = (int)(length * rate);
            for (int i = 0; i < count && offset + i < samples.Length; i++)
            {
                double t = (double)i / rate;
                double envelope = Math.Exp(-3.0 * t) * Math.Min(1.0, t * 200);
                double value = Math.Sin(2 * Math.PI * freq * t) + 0.3 * Math.Sin(2 * Math.PI * freq * 2 * t);
                samples[offset + i] = (short)Math.Clamp(samples[offset + i] + value * envelope * 9000, short.MinValue, short.MaxValue);
            }
        }

        Tone(659.25, 0.0, 1.2);
        Tone(523.25, 0.6, 1.4);

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int dataBytes = samples.Length * 2;
        w.Write("RIFF"u8.ToArray());
        w.Write(36 + dataBytes);
        w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray());
        w.Write(16);
        w.Write((short)1);       // PCM
        w.Write((short)1);       // mono
        w.Write(rate);
        w.Write(rate * 2);       // byte rate
        w.Write((short)2);       // block align
        w.Write((short)16);      // bits per sample
        w.Write("data"u8.ToArray());
        w.Write(dataBytes);
        foreach (var s in samples) w.Write(s);
        w.Flush();
        return ms.ToArray();
    }
}
