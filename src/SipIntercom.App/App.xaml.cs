using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using SipIntercom.Core;
using SIPSorceryMedia.FFmpeg;

namespace SipIntercom.App;

public partial class App : Application
{
    private const string Caption = "SIP-Intercom";

    private SingleInstance? _instance;
    private SerilogLoggerFactory? _loggerFactory;
    private LoggingLevelSwitch? _levelSwitch;
    private Microsoft.Extensions.Logging.ILogger _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    private TrayIcon? _tray;
    private IntercomPhone? _phone;

    /// <summary>"Nicht stören": kept across new settings, ends with the program.</summary>
    private readonly DoNotDisturb _dnd = new();
    private System.Windows.Threading.DispatcherTimer? _dndTimer;
    private MainWindow? _window;
    private IntercomConfig? _config;
    /// <summary>The user's own file without administrator settings, so that saving keeps their values.</summary>
    private IntercomConfig? _userConfig;
    private ConfigPolicy _policy = ConfigPolicy.Empty;
    private string _configPath = "";
    private string? _configArgument;
    private StartupOptions _options = StartupOptions.Parse([]);
    private UpdateService? _updates;
    private DispatcherTimer? _updateWait;
    private bool _videoAvailable;
    private bool _trayHintShown;
    private bool _exiting;

    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SipIntercom", "logs");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Optional argument: path of a configuration file, otherwise the per-user file in %APPDATA%.
        _options = StartupOptions.Parse(e.Args);
        _configArgument = _options.ConfigArgument;
        _configPath = _configArgument ?? ConfigStore.DefaultPath;

        // Information by default; Logging.Verbose in appsettings.json switches to Debug once the config is loaded.
        // Shared, because during an installation or update two processes write to it for a moment.
        _levelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(_levelSwitch)
            .WriteTo.File(Path.Combine(LogDirectory, "sipintercom-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                shared: true)
            .CreateLogger();
        _loggerFactory = new SerilogLoggerFactory(Log.Logger);
        SIPSorcery.LogFactory.Set(_loggerFactory);
        _logger = _loggerFactory.CreateLogger("SipIntercom");

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        _logger.LogInformation("SIP-Intercom {Version} starting from {Exe}, configuration {Path}.",
            Installation.CurrentVersion, Environment.ProcessPath, _configPath);

        // Before the hand-over: an old appsettings.json is looked for next to this exe, not the installed one.
        if (_configArgument == null)
        {
            MigrateLegacyConfig();
        }

        if (!_options.PortableMode &&
            Installation.TryHandOff(_options.ForRestart(_options.StartHidden ? [StartupOptions.Hidden] : []).ToList(), _logger))
        {
            Shutdown(0); // The installed exe takes over.
            return;
        }

        _instance = SingleInstance.TryStart(_configPath,
            () => Dispatcher.BeginInvoke(ShowMainWindow),
            () => Dispatcher.BeginInvoke(OnExitRequested),
            _options.ReplaceRunning);
        if (_instance == null)
        {
            _logger.LogInformation("Already running, bringing that window to the front.");
            Shutdown(0); // Already running; that instance shows its window.
            return;
        }

        SessionEnding += (_, _) => ExitApplication();
        Installation.CleanUp();
        RepairAutostart();

        if (!LoadPolicy())
        {
            Shutdown(1);
            return;
        }

        var config = LoadOrSetUp();
        if (config == null)
        {
            Shutdown(0);
            return;
        }
        EnforceAutostart();

        _videoAvailable = InitialiseFFmpeg();

        _tray = new TrayIcon(_configPath, LogDirectory, _dnd, _policy.SettingsAllowed);
        _tray.OpenRequested += ShowMainWindow;
        _tray.SettingsRequested += OpenSettings;
        _tray.ExitRequested += ExitApplication;
        _tray.UpdateCheckRequested += CheckForUpdatesNow;
        _dnd.Changed += () => Dispatcher.BeginInvoke(ShowDoNotDisturb);
        _dndTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _dndTimer.Tick += (_, _) => ShowDoNotDisturb();
        _dndTimer.Start();

        StartIntercom(config, showWindow: !config.Ui.StartMinimized && !_options.StartHidden);
        if (_options.WasUpdated)
        {
            _tray.ShowInfo(Caption, $"Aktualisiert auf Version {Installation.CurrentVersion}.");
        }
    }

    private string? _lastDnd;

    /// <summary>Windows notification for calls during "Nicht stören"; one for the whole run.</summary>
    private CallToast? _callToast;

    private void ShowDoNotDisturb()
    {
        var state = _dnd.Describe();
        if (state != _lastDnd)
        {
            _logger.LogInformation("Do not disturb: {State}.", state ?? "off");
            _lastDnd = state;
        }
        _tray?.SetDoNotDisturb(state);
    }

    /// <summary>The start with Windows points to the exe that set it; after installing or moving it, follow along.</summary>
    private void RepairAutostart()
    {
        if (!Installation.IsSingleFile || !Autostart.IsEnabled() || Autostart.PointsTo(Environment.ProcessPath))
        {
            return;
        }
        _logger.LogInformation("Start with Windows pointed to another exe, now {Exe}.", Environment.ProcessPath);
        ApplyAutostart(true);
    }

    /// <summary>A newer version was started and asks this one to make room.</summary>
    private void OnExitRequested()
    {
        if (_phone != null && _phone.State != CallState.Idle)
        {
            _logger.LogInformation("Another start asked this instance to exit, but a call is active.");
            return;
        }
        _logger.LogInformation("Exiting for a newer version that was started.");
        ExitApplication();
    }

    private async void CheckForUpdatesNow()
    {
        if (_updates == null || _exiting) return;
        var text = await _updates.CheckAsync();
        if (!string.IsNullOrEmpty(text) && !_exiting)
        {
            _tray?.ShowInfo(Caption, text);
        }
    }

    private void StartUpdates(IntercomConfig config)
    {
        _updates = new UpdateService(config.Update, _loggerFactory!.CreateLogger("Update"));
        _updates.UpdateReady += _ => InstallUpdateWhenIdle();
        _updates.Start();
    }

    private void StopUpdates()
    {
        _updateWait?.Stop();
        _updateWait = null;
        _updates?.Dispose();
        _updates = null;
    }

    /// <summary>Restarts with the downloaded version, but never while it rings or a call is active.</summary>
    private void InstallUpdateWhenIdle()
    {
        if (TryInstallUpdate() || _updateWait != null) return;
        _updateWait = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _updateWait.Tick += (_, _) =>
        {
            if (TryInstallUpdate())
            {
                _updateWait?.Stop();
                _updateWait = null;
            }
        };
        _updateWait.Start();
    }

    private bool TryInstallUpdate()
    {
        if (_exiting || _updates?.PendingVersion is not { } version) return true;
        if (_phone != null && _phone.State != CallState.Idle) return false;
        if (Windows.OfType<SetupWindow>().Any()) return false; // settings are being edited

        try
        {
            _logger.LogInformation("Installing version {Version} and restarting.", version);
            Installation.Swap(Installation.PendingExe);
            var hidden = _window is not { IsVisible: true };
            Installation.Start(Installation.InstalledExe,
                _options.ForRestart(hidden ? [StartupOptions.Replace, StartupOptions.Updated, StartupOptions.Hidden]
                                           : [StartupOptions.Replace, StartupOptions.Updated]));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Installing the update failed.");
            _tray?.ShowInfo(Caption, $"Update auf Version {version} fehlgeschlagen: {ex.Message}");
            StopUpdates(); // try again with the next start
            return true;
        }

        ExitApplication();
        return true;
    }

    /// <summary>Earlier versions kept appsettings.json next to the exe; take it over once.</summary>
    private void MigrateLegacyConfig()
    {
        try
        {
            if (ConfigStore.MigrateLegacy(AppContext.BaseDirectory, _configPath))
            {
                _logger.LogInformation("Copied the configuration from the program folder to {Path}.", _configPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Copying the old configuration from the program folder failed.");
        }
    }

    /// <summary>Reads the administrator settings (policy.json, registry). False if they are broken.</summary>
    private bool LoadPolicy()
    {
        try
        {
            _policy = PolicyLoader.Load();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _logger.LogError(ex, "Administrator settings cannot be read.");
            MessageBox.Show($"Die Vorgaben des Administrators sind fehlerhaft:{Environment.NewLine}{Environment.NewLine}{ex.Message}" +
                            $"{Environment.NewLine}{Environment.NewLine}Bitte an den Administrator wenden.",
                Caption, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }

        if (!_policy.IsEmpty)
        {
            _logger.LogInformation("Administrator settings from {Sources}; settings dialog {Allowed}.",
                string.Join(", ", _policy.Sources), _policy.SettingsAllowed ? "allowed" : "hidden");
        }
        return true;
    }

    /// <summary>
    /// Loads the configuration (with the administrator settings applied). If it is missing, still the sample or
    /// invalid, the setup dialog is shown. Returns null if the user cancels.
    /// </summary>
    private IntercomConfig? LoadOrSetUp()
    {
        string? userJson = null;
        if (File.Exists(_configPath))
        {
            try
            {
                userJson = File.ReadAllText(_configPath);
                _userConfig = IntercomConfig.Parse(userJson, validate: false);
            }
            catch (Exception ex) when (ex is ConfigException or System.Text.Json.JsonException)
            {
                var message = ex is ConfigException ? ex.Message : $"Konfigurationsdatei ist kein gültiges JSON: {ex.Message}";
                _logger.LogError(ex, "Configuration file cannot be read.");
                if (!Ask($"{message}{Environment.NewLine}{Environment.NewLine}{_configPath}{Environment.NewLine}{Environment.NewLine}" +
                         "Neu einrichten? Die alte Datei wird als .bak gesichert."))
                {
                    return null;
                }
                File.Copy(_configPath, _configPath + ".bak", overwrite: true);
                userJson = null;
                _userConfig = null;
            }
        }

        // Without a file, the administrator settings alone may already be complete.
        var existing = _policy.Apply(userJson);
        bool sourceAdopted = AdoptUpdateSource(existing);
        if (!ConfigStore.NeedsSetup(existing))
        {
            try
            {
                existing.Validate();
                if (sourceAdopted && !SaveConfig(existing))
                {
                    return null;
                }
                return existing;
            }
            catch (ConfigException ex)
            {
                _logger.LogError(ex, "Invalid configuration.");
                if (!Ask($"{ex.Message}{Environment.NewLine}{Environment.NewLine}Einstellungen jetzt korrigieren?"))
                {
                    return null;
                }
            }
        }

        _logger.LogInformation("Showing the setup dialog.");
        var setup = new SetupWindow(existing, _configPath, firstRun: true, _policy);
        if (setup.ShowDialog() != true)
        {
            return null;
        }

        if (!SaveConfig(setup.Result))
        {
            return null;
        }
        if (_policy.EnforcedAutostart == null)
        {
            ApplyAutostart(setup.AutostartEnabled);
        }
        return _policy.Apply(setup.Result);
    }

    /// <summary>
    /// Installed from a folder with a <c>version.json</c>: use it as update source, unless one is already set
    /// (by the user or as administrator default) or the administrator fixed it.
    /// </summary>
    private bool AdoptUpdateSource(IntercomConfig config)
    {
        var hint = _options.UpdateSourceHint;
        if (hint == null || !string.IsNullOrWhiteSpace(config.Update.Source) || _policy.IsEnforced("Update.Source") ||
            !Core.Updates.UpdateSource.IsValid(hint))
        {
            return false;
        }
        _logger.LogInformation("Using the folder the program was installed from as update source: {Source}.", hint);
        config.Update.Source = hint;
        return true;
    }

    /// <summary>If the administrator fixed "Mit Windows starten", set it on every start (e.g. after the exe moved).</summary>
    private void EnforceAutostart()
    {
        if (_policy.EnforcedAutostart is bool enabled)
        {
            try
            {
                Autostart.Set(enabled, _configArgument);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Applying the start with Windows set by the administrator failed.");
            }
        }
    }

    private void ApplyAutostart(bool enabled)
    {
        try
        {
            Autostart.Set(enabled, _configArgument);
            _logger.LogInformation("Start with Windows {State}.", enabled ? "on" : "off");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Changing the start with Windows failed.");
            MessageBox.Show($"„Mit Windows starten“ konnte nicht geändert werden:{Environment.NewLine}{ex.Message}",
                Caption, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Saves the user's file; values set by the administrator are not written into it.</summary>
    private bool SaveConfig(IntercomConfig config)
    {
        try
        {
            var own = _policy.WithoutEnforced(config, _userConfig);
            ConfigStore.Save(own, _configPath);
            _userConfig = own;
            _logger.LogInformation("Configuration saved to {Path}.", _configPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Saving the configuration failed.");
            MessageBox.Show($"Die Einstellungen konnten nicht gespeichert werden:{Environment.NewLine}{ex.Message}",
                Caption, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void StartIntercom(IntercomConfig config, bool showWindow)
    {
        _config = config;
        _levelSwitch!.MinimumLevel = config.Logging.Verbose ? LogEventLevel.Debug : LogEventLevel.Information;
        if (config.Logging.Verbose)
        {
            _logger.LogInformation("Verbose diagnostic log is on (Logging.Verbose).");
        }

        var mediaFactory = new WindowsMediaFactory(config.Audio, _videoAvailable, _loggerFactory!.CreateLogger("Media"));
        var phone = new IntercomPhone(config, mediaFactory, _loggerFactory.CreateLogger("Phone"));
        _dnd.Configure(config.DoNotDisturb);
        phone.DoNotDisturb = _dnd;
        ShowDoNotDisturb();
        _callToast ??= new CallToast(_loggerFactory!.CreateLogger("Notification"));
        var window = new MainWindow(phone, config, _videoAvailable, _dnd, _callToast);
        window.HiddenToTray += OnHiddenToTray;
        phone.RegistrationChanged += (state, detail) => Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(phone, _phone)) _tray?.SetRegistration(state, detail);
        });

        _phone = phone;
        _window = window;
        MainWindow = window;
        _tray?.SetRegistration(RegistrationState.Registering, null);

        if (showWindow)
        {
            window.Show();
        }

        StartUpdates(config);

        try
        {
            phone.Start();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Starting the SIP stack failed.");
            _tray?.SetRegistration(RegistrationState.Failed, "SIP konnte nicht gestartet werden");
            var message = $"SIP konnte nicht gestartet werden:{Environment.NewLine}{ex.Message}{Environment.NewLine}{Environment.NewLine}" +
                          $"Ist der lokale Port ({config.Sip.LocalPort}) schon von einem anderen Programm belegt?";
            if (!_policy.SettingsAllowed)
            {
                MessageBox.Show(message, Caption, MessageBoxButton.OK, MessageBoxImage.Error);
                ExitApplication();
            }
            else if (Ask(message + Environment.NewLine + Environment.NewLine + "Einstellungen öffnen?"))
            {
                OpenSettings();
            }
            else
            {
                ExitApplication();
            }
        }
    }

    private void OnHiddenToTray()
    {
        if (_trayHintShown || _exiting) return;
        _trayHintShown = true;
        _tray?.ShowInfo(Caption, "Läuft im Hintergrund weiter. Beenden über das Symbol im Infobereich (Rechtsklick → Beenden).");
    }

    private void ShowMainWindow()
    {
        if (!_exiting) _window?.ShowFromTray();
    }

    private void OpenSettings()
    {
        if (_config == null || _exiting || !_policy.SettingsAllowed) return;

        if (_phone != null && _phone.State != CallState.Idle)
        {
            MessageBox.Show("Während eines Anrufs können die Einstellungen nicht geändert werden.", Caption,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        foreach (Window open in Windows)
        {
            if (open is SetupWindow)
            {
                open.Activate();
                return;
            }
        }

        // Edit a copy, so that Cancel leaves the running configuration untouched.
        var copy = IntercomConfig.Parse(ConfigStore.ToJson(_config), validate: false);
        var setup = new SetupWindow(copy, _configPath, firstRun: false, _policy)
        {
            CheckForUpdates = () => _updates?.CheckAsync()
                ?? Task.FromResult("Es ist keine Update-Quelle eingestellt (Update.Source)."),
            UpdateInfo = () => UpdateService.Info.Describe(DateTimeOffset.Now),
        };
        if (_window is { IsVisible: true })
        {
            setup.Owner = _window;
            setup.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        if (setup.ShowDialog() != true || !SaveConfig(setup.Result))
        {
            return;
        }
        if (_policy.EnforcedAutostart == null)
        {
            ApplyAutostart(setup.AutostartEnabled);
        }

        bool wasVisible = _window?.IsVisible ?? true;
        _logger.LogInformation("Restarting the SIP stack with the new settings.");
        StopIntercom();
        StartIntercom(_policy.Apply(setup.Result), wasVisible);
    }

    private void StopIntercom()
    {
        StopUpdates();
        _window?.CloseForGood();
        _window = null;
        _phone?.Dispose();
        _phone = null;
    }

    private void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        StopIntercom();
        _tray?.Dispose();
        _tray = null;
        Shutdown(0);
    }

    private bool InitialiseFFmpeg()
    {
        try
        {
            FFmpegInit.Initialise(null, FFmpegLocator.Prepare(_logger), _logger);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FFmpeg could not be loaded, video is disabled.");
            return false;
        }
    }

    private static bool Ask(string text) =>
        MessageBox.Show(text, Caption, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled exception.");
        MessageBox.Show(e.Exception.Message, "SIP-Intercom – Fehler", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _phone?.Dispose();
        _tray?.Dispose();
        _loggerFactory?.Dispose();
        Log.CloseAndFlush();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
