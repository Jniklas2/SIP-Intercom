using System.IO;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using SipIntercom.Core;
using SipIntercom.Core.Updates;

namespace SipIntercom.App;

/// <summary>
/// Looks for a newer version at <see cref="UpdateSettings.Source"/> shortly after the start and then every
/// <see cref="UpdateSettings.CheckIntervalHours"/> hours. A newer exe is downloaded next to the installed one and
/// checked against the SHA-256 in <c>version.json</c>; <see cref="UpdateReady"/> then asks the app to restart
/// as soon as no call is active.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);

    private readonly UpdateSettings _settings;
    private readonly ILogger _logger;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cts = new();
    private bool _checking;
    private bool _disposed;

    /// <summary>Raised on the UI thread when <see cref="Installation.PendingExe"/> holds a verified newer version.</summary>
    public event Action<AppVersion>? UpdateReady;

    public UpdateService(UpdateSettings settings, ILogger logger)
    {
        _settings = settings;
        _logger = logger;
        _timer = new DispatcherTimer { Interval = FirstCheckDelay };
        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = TimeSpan.FromHours(Math.Max(1, _settings.CheckIntervalHours));
            _timer.IsEnabled = _settings.CheckIntervalHours > 0;
            await CheckAsync();
        };
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_settings.Source);

    /// <summary>The version waiting in <see cref="Installation.PendingExe"/>, if any.</summary>
    public AppVersion? PendingVersion { get; private set; }

    public void Start()
    {
        if (!IsConfigured)
        {
            _logger.LogInformation("Automatic updates are off (Update.Source is empty).");
            return;
        }
        if (!Installation.CanSelfUpdate)
        {
            _logger.LogInformation("Automatic updates are off: not running as installed exe ({Path}).", Installation.InstalledExe);
            return;
        }
        _logger.LogInformation("Checking for updates at {Source}, every {Hours} h.", _settings.Source, _settings.CheckIntervalHours);
        _timer.Start();
    }

    /// <summary>Checks now and downloads a newer version. Returns a sentence for the user.</summary>
    public async Task<string> CheckAsync()
    {
        if (!IsConfigured) return "Es ist keine Update-Quelle eingestellt.";
        if (!Installation.CanSelfUpdate) return $"Automatische Updates gehen nur mit der installierten Version unter {Installation.InstallDirectory}.";
        if (PendingVersion != null) return $"Version {PendingVersion} ist schon geladen und wird installiert, sobald kein Gespräch läuft.";
        if (_checking) return "Die Prüfung läuft bereits.";

        _checking = true;
        try
        {
            var source = new UpdateSource(_settings.Source!);
            var manifest = await source.CheckAsync(await Installation.CurrentSha256, _cts.Token);
            if (manifest == null)
            {
                _logger.LogInformation("No update: the exe at {Manifest} is the running one ({Version}).", source.ManifestLocation, Installation.CurrentVersion);
                return $"Version {Installation.CurrentVersion} ist aktuell.";
            }

            _logger.LogInformation("Downloading version {Version} (SHA-256 {Hash}) from {Manifest}, running {Current}.",
                manifest.Version, manifest.Sha256, source.ManifestLocation, Installation.CurrentVersion);
            await source.DownloadAsync(manifest, Installation.PendingExe, _cts.Token);
            if (_disposed)
            {
                return "";
            }

            PendingVersion = manifest.ParsedVersion;
            _logger.LogInformation("Version {Version} downloaded and verified.", manifest.Version);
            UpdateReady?.Invoke(PendingVersion);
            return $"Version {manifest.Version} wurde geladen und wird installiert, sobald kein Gespräch läuft.";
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Update check failed.");
            return "Update fehlgeschlagen: " + ex.Message;
        }
        finally
        {
            _checking = false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _cts.Cancel(); // not disposed: a running check may still hold the token
    }
}
