using Android.Content;
using Android.Media;
using Microsoft.Extensions.Logging;

namespace SipIntercom.Android;

/// <summary>Plays the ringtone in a loop: a sound file from the config (Ui.RingtoneFile) or the device's ringtone.</summary>
public sealed class RingtonePlayer
{
    private readonly Context _context;
    private readonly string? _file;
    private readonly ILogger _logger;
    private MediaPlayer? _player;

    public RingtonePlayer(Context context, string? file, ILogger logger)
    {
        _context = context;
        _file = file;
        _logger = logger;
    }

    public void Start()
    {
        Stop();
        try
        {
            var uri = !string.IsNullOrWhiteSpace(_file) && File.Exists(_file)
                ? global::Android.Net.Uri.FromFile(new Java.IO.File(_file))
                : RingtoneManager.GetActualDefaultRingtoneUri(_context, RingtoneType.Ringtone)
                  ?? RingtoneManager.GetDefaultUri(RingtoneType.Notification);
            if (uri == null)
            {
                _logger.LogWarning("No ringtone available on this device.");
                return;
            }

            var player = new MediaPlayer();
            player.SetAudioAttributes(new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.NotificationRingtone)!
                .SetContentType(AudioContentType.Sonification)!
                .Build()!);
            player.SetDataSource(_context, uri);
            player.Looping = true;
            player.Prepare();
            player.Start();
            _player = player;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Playing the ringtone failed.");
        }
    }

    public void Stop()
    {
        var player = _player;
        _player = null;
        if (player == null) return;
        try
        {
            player.Stop();
        }
        catch (Java.Lang.IllegalStateException)
        {
        }
        player.Release();
    }
}
