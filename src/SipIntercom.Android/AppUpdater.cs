using Android.App;
using Android.Content;
using Android.Content.PM;
using Microsoft.Extensions.Logging;
using SipIntercom.Core;
using SipIntercom.Core.Updates;

namespace SipIntercom.Android;

/// <summary>
/// Automatic updates as on Windows: the update folder (<c>Update.Source</c>, here only http(s)) holds
/// <c>version.json</c> with <c>AndroidFile</c>/<c>AndroidSha256</c> next to the APK. Shortly after the start and then
/// every <c>Update.CheckIntervalHours</c> the app compares the APK's SHA-256 with its own, downloads a different one,
/// checks it and installs it as soon as no call is ringing or active: silently as device owner, otherwise Android asks.
/// </summary>
public sealed class AppUpdater : IDisposable
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan IdleRetry = TimeSpan.FromSeconds(15);

    // One handler for all checks; Android's default handler (no Windows credentials as on the desktop).
    private static readonly HttpMessageHandler Handler = new HttpClientHandler();

    private readonly Context _context;
    private readonly UpdateSettings _settings;
    private readonly Func<bool> _isIdle;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private bool _checking;
    private string? _pendingApk;
    private string? _pendingVersion;
    /// <summary>SHA-256 of an APK whose installation failed; not tried again until the folder changes.</summary>
    private static string? _failedSha256;

    public AppUpdater(Context context, UpdateSettings settings, Func<bool> isIdle, ILogger logger)
    {
        _context = context;
        _settings = settings;
        _isIdle = isIdle;
        _logger = logger;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_settings.Source);

    /// <summary>Only http(s) works here: Android cannot open Windows network shares.</summary>
    public static bool IsValidSource(string? source) =>
        !string.IsNullOrWhiteSpace(source) &&
        Uri.TryCreate(source.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>Configured with a source Android can use.</summary>
    private bool IsActive => IsConfigured && IsValidSource(_settings.Source);

    public void Start()
    {
        if (!IsConfigured)
        {
            Info.Off("keine Update-Quelle eingestellt");
            _logger.LogInformation("Automatic updates are off (Update.Source is empty).");
            return;
        }
        if (!IsValidSource(_settings.Source))
        {
            Info.Off("Update-Quelle ist keine http(s)-Adresse");
            _logger.LogWarning("Automatic updates are off: {Source} is no http(s) address (network shares do not work on Android).", _settings.Source);
            return;
        }
        _logger.LogInformation("Checking for updates at {Source}, every {Hours} h; device owner: {Owner}.",
            _settings.Source, _settings.CheckIntervalHours, DeviceOwner.IsDeviceOwner(_context) ? "yes (silent)" : "no (Android asks)");
        Info.Planned(DateTimeOffset.Now + FirstCheckDelay);
        _ = LoopAsync(_cts.Token);
    }

    /// <summary>After a failed check (e.g. network not up yet after booting) the next try comes this soon.</summary>
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Checks after the start and then every <see cref="UpdateSettings.CheckIntervalHours"/> hours. No error ends
    /// the loop: after a failed check it tries again after <see cref="RetryAfterFailure"/>.
    /// </summary>
    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(FirstCheckDelay, ct);
            while (!ct.IsCancellationRequested)
            {
                bool failed;
                try
                {
                    failed = (await CheckAsync()).StartsWith(FailedPrefix, StringComparison.Ordinal);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Update check crashed.");
                    failed = true;
                }

                TimeSpan wait;
                if (failed)
                {
                    wait = RetryAfterFailure;
                }
                else if (_settings.CheckIntervalHours > 0)
                {
                    wait = TimeSpan.FromHours(_settings.CheckIntervalHours);
                }
                else
                {
                    Info.Planned(null);
                    return;
                }
                Info.Planned(DateTimeOffset.Now + wait);
                await Task.Delay(wait, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private const string FailedPrefix = "Update fehlgeschlagen";

    /// <summary>Last and next check, kept across restarts of the updater (e.g. after saving the settings).</summary>
    public static UpdateCheckInfo Info { get; } = new();

    /// <summary>Checks now (see <see cref="CheckCoreAsync"/>) and remembers when and with what result.</summary>
    public async Task<string> CheckAsync()
    {
        var text = await CheckCoreAsync();
        if (IsActive && text.Length > 0 && text != AlreadyChecking)
        {
            Info.Checked(DateTimeOffset.Now, UpdateCheckInfo.Summarize(text));
        }
        return text;
    }

    private const string AlreadyChecking = "Die Prüfung läuft bereits.";

    private async Task<string> CheckCoreAsync()
    {
        if (!IsConfigured) return "Es ist keine Update-Quelle eingestellt.";
        if (!IsValidSource(_settings.Source)) return "Die Update-Quelle muss unter Android eine http(s)-Adresse sein.";
        if (_pendingApk != null) return $"Version {_pendingVersion} ist schon geladen und wird installiert, sobald kein Gespräch läuft.";
        if (_checking) return AlreadyChecking;

        _checking = true;
        try
        {
            var source = new UpdateSource(_settings.Source!, Handler);
            var manifest = await source.ReadManifestAsync(_cts.Token);
            if (!manifest.HasAndroid)
            {
                _logger.LogInformation("No update: {Manifest} lists no Android app.", source.ManifestLocation);
                return "Im Update-Ordner liegt keine Android-App (version.json ohne AndroidFile).";
            }

            var android = manifest.ForAndroid();
            var installedApk = _context.ApplicationInfo!.SourceDir!;
            var current = await UpdateSource.HashFileAsync(installedApk, _cts.Token);
            if (android.Sha256 == current)
            {
                _logger.LogInformation("No update: the APK at {Manifest} is the installed one.", source.ManifestLocation);
                return $"Version {CurrentVersion(_context)} ist aktuell.";
            }
            if (android.Sha256 == _failedSha256)
            {
                return $"Version {android.Version} konnte zuletzt nicht installiert werden (siehe Log).";
            }

            var target = Path.Combine(_context.CacheDir!.AbsolutePath, "update.apk");
            _logger.LogInformation("Downloading version {Version} (SHA-256 {Hash}) from {Manifest}, running {Current}.",
                android.Version, android.Sha256, source.ManifestLocation, CurrentVersion(_context));
            await source.DownloadAsync(android, target, _cts.Token);
            _pendingApk = target;
            _pendingVersion = android.Version;
            _failedSha256 = null;
            PendingSha256 = android.Sha256;
            _ = InstallWhenIdleAsync();
            return $"Version {android.Version} wurde geladen und wird installiert, sobald kein Gespräch läuft.";
        }
        catch (UpdateException ex)
        {
            _logger.LogWarning(ex, "Update check failed.");
            return "Update fehlgeschlagen: " + ex.Message;
        }
        catch (OperationCanceledException)
        {
            return "";
        }
        catch (Exception ex)
        {
            // Also Android's own errors (Java exceptions from the HTTP stack, e.g. no network or a TLS problem).
            _logger.LogWarning(ex, "Update check failed.");
            return "Update fehlgeschlagen: " + ex.Message;
        }
        finally
        {
            _checking = false;
        }
    }

    /// <summary>SHA-256 of the APK being installed, to remember it if Android refuses it.</summary>
    public static string? PendingSha256 { get; private set; }

    public static void MarkFailed() => _failedSha256 = PendingSha256;

    private async Task InstallWhenIdleAsync()
    {
        try
        {
            while (!_isIdle())
            {
                await Task.Delay(IdleRetry, _cts.Token);
            }
            Install(_pendingApk!);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Installing the update failed.");
            MarkFailed();
        }
        finally
        {
            _pendingApk = null;
        }
    }

    private void Install(string apk)
    {
        _logger.LogInformation("Installing version {Version}.", _pendingVersion);
        var installer = _context.PackageManager!.PackageInstaller;
        var parameters = new PackageInstaller.SessionParams(PackageInstallMode.FullInstall);
        parameters.SetAppPackageName(_context.PackageName);
        int sessionId = installer.CreateSession(parameters);
        using var session = installer.OpenSession(sessionId);
        using (var output = session.OpenWrite("SipIntercom.apk", 0, new FileInfo(apk).Length)!)
        using (var input = File.OpenRead(apk))
        {
            input.CopyTo(output);
            session.Fsync(output);
        }

        // The installer adds the result to the intent, so it must be mutable (the default before Android 12).
        var flags = OperatingSystem.IsAndroidVersionAtLeast(31)
            ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Mutable
            : PendingIntentFlags.UpdateCurrent;
        var result = PendingIntent.GetBroadcast(_context, sessionId, new Intent(_context, typeof(InstallResultReceiver)), flags);
        session.Commit(result!.IntentSender!);
        // Android replaces the app now (device owner) or after the user confirmed; MY_PACKAGE_REPLACED restarts it.
    }

    public static string CurrentVersion(Context context) =>
        context.PackageManager!.GetPackageInfo(context.PackageName!, 0)!.VersionName ?? "?";

    public void Dispose() => _cts.Cancel();
}

/// <summary>Result of an update installation: shows Android's confirmation if needed, logs errors.</summary>
[BroadcastReceiver(Name = "io.github.jniklas2.sipintercom.InstallResultReceiver", Exported = false)]
public sealed class InstallResultReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null || intent == null) return;
        var status = (PackageInstallStatus)intent.GetIntExtra(PackageInstaller.ExtraStatus, (int)PackageInstallStatus.Failure);
        var message = intent.GetStringExtra(PackageInstaller.ExtraStatusMessage);
        var logger = Logging.Factory.CreateLogger("Update");

        switch (status)
        {
            case PackageInstallStatus.PendingUserAction:
                // Not device owner: Android asks the user to confirm the update.
                logger.LogInformation("Update needs confirmation on the device.");
                var confirm = OperatingSystem.IsAndroidVersionAtLeast(33)
                    ? intent.GetParcelableExtra(Intent.ExtraIntent, Java.Lang.Class.FromType(typeof(Intent))) as Intent
#pragma warning disable CA1422 // the typed overload only exists from Android 13
                    : intent.GetParcelableExtra(Intent.ExtraIntent) as Intent;
#pragma warning restore CA1422
                if (confirm != null)
                {
                    confirm.AddFlags(ActivityFlags.NewTask);
                    context.StartActivity(confirm);
                }
                break;
            case PackageInstallStatus.Success:
                logger.LogInformation("Update installed.");
                break;
            default:
                logger.LogError("Installing the update failed: {Status} {Message}", status, message);
                AppUpdater.MarkFailed();
                break;
        }
    }
}
