using Android.App;
using Android.Content;
using Android.Media;
using Android.Net.Wifi;
using Android.OS;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using SipIntercom.Core;

namespace SipIntercom.Android;

/// <summary>
/// Keeps the extension registered while the screen is off or another app is in front (foreground service with a
/// permanent notification, the counterpart of the tray icon on Windows). On an incoming call it rings and brings
/// the call screen to the front, also on a locked or dark screen.
/// </summary>
[Service(Name = "io.github.jniklas2.sipintercom.IntercomService", Exported = false)]
public sealed class IntercomService : Service
{
    private const int StatusNotificationId = 1;
    private const int CallNotificationId = 2;
    private const string StatusChannel = "status";
    private const string CallChannel = "call";

    public const string ActionRestart = "io.github.jniklas2.sipintercom.RESTART";
    public const string ActionAccept = "io.github.jniklas2.sipintercom.ACCEPT";
    public const string ActionReject = "io.github.jniklas2.sipintercom.REJECT";

    private ILogger _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    private PowerManager.WakeLock? _wakeLock;
    private WifiManager.WifiLock? _wifiLock;
    private RingtonePlayer? _ringtone;
    private AppUpdater? _updater;
    private Handler? _main;

    /// <summary>The running service, or null.</summary>
    public static IntercomService? Instance { get; private set; }

    /// <summary>Raised (on any thread) when anything the screen shows changed.</summary>
    public static event Action? Changed;

    public IntercomPhone? Phone { get; private set; }
    public IntercomConfig? Config { get; private set; }
    public ConfigPolicy Policy { get; private set; } = ConfigPolicy.Empty;
    public bool VideoAvailable { get; private set; }
    public bool NeedsSetup { get; private set; }
    public string? StartError { get; private set; }
    public RegistrationState Registration { get; private set; } = RegistrationState.NotRegistered;
    public string? RegistrationDetail { get; private set; }
    public CallerInfo? Caller { get; private set; }
    public VideoStatus? Video { get; private set; }
    public int VideoWidth { get; private set; }
    public int VideoHeight { get; private set; }
    public bool Muted { get; private set; }
    public string? LastEvent { get; private set; }

    /// <summary>When <see cref="LastEvent"/> happened; the screen hides it after a minute.</summary>
    public DateTime LastEventTime { get; private set; }
    public string? DoorStatus { get; private set; }

    public CallState CallState => Phone?.State ?? CallState.Idle;

    /// <summary>"Nicht stören": lives as long as the app's process (until switched off or the tablet restarts).</summary>
    public static DoNotDisturb Dnd { get; } = new();

    public static string ConfigPath(Context context) => Path.Combine(context.FilesDir!.AbsolutePath, ConfigStore.FileName);

    public static void Start(Context context) =>
        context.StartForegroundService(new Intent(context, typeof(IntercomService)));

    /// <summary>Reads the configuration again and registers anew (after the settings were saved).</summary>
    public static void Restart(Context context) =>
        context.StartForegroundService(new Intent(context, typeof(IntercomService)).SetAction(ActionRestart));

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        Logging.Initialise(Path.Combine(FilesDir!.AbsolutePath, "logs"));
        _logger = Logging.Factory.CreateLogger("SipIntercom");
        _main = new Handler(Looper.MainLooper!);
        var version = PackageManager!.GetPackageInfo(PackageName!, 0)!.VersionName;
        _logger.LogInformation("SIP-Intercom {Version} (Android {Release}, {Model}) starting.", version, Build.VERSION.Release, Build.Model);

        DeviceOwner.Apply(this, _logger);
        NightlyRestart.Schedule(this, _logger);
        CreateChannels();
        StartForeground(StatusNotificationId, BuildStatusNotification());

        // A wall tablet is always on power: keep the CPU and Wi-Fi awake, otherwise calls get lost in deep sleep.
        var power = (PowerManager)GetSystemService(PowerService)!;
        _wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "SipIntercom:service");
        _wakeLock!.Acquire();
        var wifi = (WifiManager?)ApplicationContext!.GetSystemService(WifiService);
        _wifiLock = wifi?.CreateWifiLock(global::Android.Net.WifiMode.FullHighPerf, "SipIntercom:wifi");
        _wifiLock?.Acquire();

        Instance = this;
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        switch (intent?.Action)
        {
            case ActionRestart:
                StopPhone();
                StartPhone();
                break;
            case ActionAccept:
                _ = AcceptAsync();
                ShowCallScreen();
                break;
            case ActionReject:
                Reject();
                break;
            default:
                if (Phone == null) StartPhone();
                break;
        }
        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        _logger.LogInformation("Service stopping.");
        Instance = null;
        StopPhone();
        if (_wakeLock?.IsHeld == true) _wakeLock.Release();
        if (_wifiLock?.IsHeld == true) _wifiLock.Release();
        RaiseChanged();
        base.OnDestroy();
    }

    private void StartPhone()
    {
        NeedsSetup = false;
        StartError = null;
        var path = ConfigPath(this);

        Policy = AdminPolicy.Load(this, _logger);
        if (!Policy.IsEmpty)
        {
            _logger.LogInformation("Administrator settings active; settings {Allowed}.", Policy.SettingsAllowed ? "allowed" : "locked");
        }

        IntercomConfig config;
        try
        {
            config = Policy.Apply(File.Exists(path) ? File.ReadAllText(path) : null);
            if (ConfigStore.NeedsSetup(config))
            {
                _logger.LogInformation("No configuration yet, waiting for the setup.");
                Config = config;
                NeedsSetup = true;
                SetRegistration(RegistrationState.NotRegistered, "Einrichtung nötig");
                return;
            }
            config.Validate();
        }
        catch (Exception ex) when (ex is ConfigException or System.Text.Json.JsonException or IOException)
        {
            _logger.LogError(ex, "Configuration cannot be read.");
            Config = null;
            NeedsSetup = true;
            StartError = ex.Message;
            SetRegistration(RegistrationState.Failed, "Einstellungen fehlerhaft");
            return;
        }

        Config = config;
        Logging.Level.MinimumLevel = config.Logging.Verbose ? LogEventLevel.Debug : LogEventLevel.Information;
        VideoAvailable = MediaCodecVideoSink.IsAvailable;
        if (!VideoAvailable)
        {
            _logger.LogWarning("This device has no H.264 or VP8 decoder, video is disabled.");
        }

        var media = new AndroidMediaFactory((AudioManager?)GetSystemService(AudioService), VideoAvailable,
            Logging.Factory.CreateLogger("Media"));
        var phone = new IntercomPhone(config, media, Logging.Factory.CreateLogger("Phone"));
        Dnd.Configure(config.DoNotDisturb);
        phone.DoNotDisturb = Dnd;
        _ringtone = new RingtonePlayer(this, config.Ui.RingtoneFile, _logger);

        phone.RegistrationChanged += (state, detail) => { if (phone == Phone) SetRegistration(state, detail); };
        phone.IncomingCall += caller => { if (phone == Phone) OnIncomingCall(caller); };
        phone.CallConnected += caller => { if (phone == Phone) OnCallConnected(caller); };
        phone.CallEnded += reason => { if (phone == Phone) OnCallEnded(reason); };
        phone.VideoStatusChanged += status =>
        {
            if (phone != Phone) return;
            Video = status;
            RaiseChanged();
        };
        phone.VideoFrameReceived += frame =>
        {
            if (phone != Phone || (frame.Width == VideoWidth && frame.Height == VideoHeight)) return;
            VideoWidth = frame.Width;
            VideoHeight = frame.Height;
            RaiseChanged();
        };

        Phone = phone;
        _updater = new AppUpdater(this, config.Update, () => CallState == CallState.Idle, Logging.Factory.CreateLogger("Update"));
        _updater.Start();
        SetRegistration(RegistrationState.Registering, null);
        try
        {
            phone.Start();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Starting the SIP stack failed.");
            StartError = $"SIP konnte nicht gestartet werden: {ex.Message} (lokaler Port {config.Sip.LocalPort} belegt?)";
            SetRegistration(RegistrationState.Failed, "SIP konnte nicht gestartet werden");
        }
    }

    /// <summary>Checks for an update now (admin settings). Returns a sentence for the user.</summary>
    public Task<string> CheckForUpdatesAsync() =>
        _updater?.CheckAsync() ?? Task.FromResult("Die Sprechstelle ist noch nicht eingerichtet.");

    private void StopPhone()
    {
        _updater?.Dispose();
        _updater = null;
        _ringtone?.Stop();
        CancelCallNotification();
        var phone = Phone;
        Phone = null;
        Caller = null;
        phone?.Dispose();
    }

    private void OnIncomingCall(CallerInfo caller)
    {
        Caller = caller;
        Muted = false;
        DoorStatus = null;
        Video = null;
        VideoWidth = VideoHeight = 0;
        if (Dnd.IsActive)
        {
            _logger.LogInformation("Do not disturb: call shown without ringtone.");
        }
        else
        {
            _ringtone?.Start();
        }
        // The app comes to the front by itself if it may ("Über anderen Apps einblenden"); the notification is only
        // the fallback without that permission, because then Android does not let it open from the background.
        if (!MainActivity.IsInFront && !Prefs.CanComeToFront(this))
        {
            ShowCallNotification(caller);
        }
        ShowCallScreen();
        RaiseChanged();
    }

    private void OnCallConnected(CallerInfo caller)
    {
        _ringtone?.Stop();
        Caller = caller;
        CancelCallNotification();
        RaiseChanged();
    }

    private void OnCallEnded(string reason)
    {
        _ringtone?.Stop();
        CancelCallNotification();
        Caller = null;
        Video = null;
        LastEvent = $"{DateTime.Now:HH:mm}  {reason}";
        LastEventTime = DateTime.UtcNow;
        RaiseChanged();
    }

    public async Task<bool> AcceptAsync()
    {
        _ringtone?.Stop();
        var phone = Phone;
        return phone != null && await phone.AcceptAsync();
    }

    public void Reject()
    {
        _ringtone?.Stop();
        Phone?.Reject();
    }

    public void Hangup() => Phone?.Hangup();

    /// <summary>The call screen came to the front (e.g. through the notification): the notification is no longer needed.</summary>
    public void OnCallScreenShown()
    {
        if (CallState == CallState.Ringing)
        {
            CancelCallNotification();
        }
    }

    public void SetMuted(bool muted)
    {
        Muted = muted;
        Phone?.SetMuted(muted);
        RaiseChanged();
    }

    public async Task OpenDoorAsync()
    {
        var phone = Phone;
        if (phone == null) return;
        DoorStatus = "Tür wird geöffnet …";
        RaiseChanged();
        try
        {
            bool sent = await phone.OpenDoorAsync();
            DoorStatus = sent
                ? $"Tür-Code gesendet ({DateTime.Now:HH:mm:ss})"
                : "Tür-Code konnte nicht gesendet werden. Door.DtmfMode prüfen (siehe Log).";
        }
        catch (Exception ex)
        {
            DoorStatus = $"Fehler beim Senden des Tür-Codes: {ex.Message}";
        }
        RaiseChanged();
    }

    private void SetRegistration(RegistrationState state, string? detail)
    {
        if (state == RegistrationState.Registered && Registration != RegistrationState.Registered) _ = SyncClockAsync();
        Registration = state;
        RegistrationDetail = detail;
        _main?.Post(() =>
        {
            if (Instance == this)
            {
                ((NotificationManager)GetSystemService(NotificationService)!).Notify(StatusNotificationId, BuildStatusNotification());
            }
        });
        RaiseChanged();
    }

    /// <summary>Result of the last clock check after registering, for the status.</summary>
    public static string? LastClockSync { get; private set; }

    private static DateTime _lastClockSync = DateTime.MinValue;

    /// <summary>Time server asked when Android has none configured.</summary>
    private const string DefaultTimeServer = "time.android.com";

    /// <summary>
    /// Once connected to the PBX, the network is clearly there: ask the time server and set the clock (only as
    /// device owner, at most every 10 minutes).
    /// </summary>
    private async Task SyncClockAsync()
    {
        if (!DeviceOwner.IsDeviceOwner(this) || DateTime.UtcNow - _lastClockSync < TimeSpan.FromMinutes(10)) return;
        _lastClockSync = DateTime.UtcNow;
        var server = global::Android.Provider.Settings.Global.GetString(ContentResolver, "ntp_server");
        if (string.IsNullOrWhiteSpace(server)) server = DefaultTimeServer;
        try
        {
            var offset = await Task.Run(() => SntpClient.QueryOffsetAsync(server, TimeSpan.FromSeconds(5), CancellationToken.None));
            if (offset.Duration() < TimeSpan.FromSeconds(1))
            {
                LastClockSync = $"{DateTime.Now:HH:mm} geprüft über {server}, stimmt";
            }
            else
            {
                bool ok = DeviceOwner.CorrectClock(this, DateTimeOffset.UtcNow + offset);
                LastClockSync = $"{DateTime.Now:HH:mm} über {server} um {offset.TotalSeconds:+0.0;-0.0} s " + (ok ? "korrigiert" : "nicht gesetzt");
            }
            _logger.LogInformation("Clock check via {Server}: offset {Offset:0.000} s.", server, offset.TotalSeconds);
        }
        catch (Exception ex) when (ex is TimeoutException or System.Net.Sockets.SocketException or FormatException or Java.Lang.Exception)
        {
            LastClockSync = $"{DateTime.Now:HH:mm} Zeitserver {server} nicht erreichbar";
            _logger.LogWarning("Clock check via {Server} failed: {Message}", server, ex.Message);
        }
    }

    public string RegistrationText => Registration switch
    {
        RegistrationState.Registered => RegistrationDetail ?? "Angemeldet",
        RegistrationState.Registering => RegistrationDetail ?? "Anmeldung …",
        RegistrationState.Failed => $"Anmeldung fehlgeschlagen: {RegistrationDetail}",
        _ => RegistrationDetail ?? "Nicht angemeldet",
    };

    private static void RaiseChanged() => Changed?.Invoke();

    private void ShowCallScreen()
    {
        try
        {
            StartActivity(MainActivity.CallIntent(this));
        }
        catch (Exception ex)
        {
            // Android may refuse to start an activity from the background; the full-screen notification does it then.
            _logger.LogDebug(ex, "Bringing the call screen to the front failed.");
        }
    }

    private void CreateChannels()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(StatusChannel, "Anmeldestatus", NotificationImportance.Low)
        {
            Description = "Dauerhafte Anzeige, solange die Sprechstelle im Hintergrund angemeldet ist.",
        });

        var call = new NotificationChannel(CallChannel, "Klingeln", NotificationImportance.High)
        {
            Description = "Anruf einer Sprechstelle.",
            LockscreenVisibility = NotificationVisibility.Public,
        };
        call.SetSound(null, null); // The ringtone is played by the app itself.
        manager.CreateNotificationChannel(call);
    }

    private Notification BuildStatusNotification()
    {
        var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)), PendingIntentFlags.Immutable);
        return new Notification.Builder(this, StatusChannel)
            .SetContentTitle("SIP-Intercom")!
            .SetContentText(RegistrationText)!
            .SetSmallIcon(Registration == RegistrationState.Registered ? Resource.Drawable.ic_status_ok : Resource.Drawable.ic_status_off)!
            .SetContentIntent(open)!
            .SetOngoing(true)!
            .SetShowWhen(false)!
            .Build()!;
    }

    private void ShowCallNotification(CallerInfo caller)
    {
        var fullScreen = PendingIntent.GetActivity(this, 1, MainActivity.CallIntent(this),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var accept = PendingIntent.GetService(this, 2, new Intent(this, typeof(IntercomService)).SetAction(ActionAccept),
            PendingIntentFlags.Immutable);
        var reject = PendingIntent.GetService(this, 3, new Intent(this, typeof(IntercomService)).SetAction(ActionReject),
            PendingIntentFlags.Immutable);

        var notification = new Notification.Builder(this, CallChannel)
            .SetContentTitle(caller.DisplayName)!
            .SetContentText("Es klingelt")!
            .SetSmallIcon(Resource.Drawable.ic_status_ok)!
            .SetCategory(Notification.CategoryCall)!
            .SetFullScreenIntent(fullScreen, true)!
            .SetContentIntent(fullScreen)!
            .SetOngoing(true)!
            .AddAction(new Notification.Action.Builder(null, "Annehmen", accept).Build())!
            .AddAction(new Notification.Action.Builder(null, "Ablehnen", reject).Build())!
            .Build()!;
        ((NotificationManager)GetSystemService(NotificationService)!).Notify(CallNotificationId, notification);
    }

    private void CancelCallNotification() =>
        ((NotificationManager?)GetSystemService(NotificationService))?.Cancel(CallNotificationId);
}
