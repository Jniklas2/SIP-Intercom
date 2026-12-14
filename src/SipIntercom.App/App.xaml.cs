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
    private MainWindow? _window;
    private IntercomConfig? _config;
    private string _configPath = "";
    private string? _configArgument;
    private bool _videoAvailable;
    private bool _trayHintShown;
    private bool _exiting;

    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SipIntercom", "logs");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Optional argument: path of a configuration file, otherwise the per-user file in %APPDATA%.
        _configArgument = e.Args.Length > 0 ? Path.GetFullPath(e.Args[0]) : null;
        _configPath = _configArgument ?? ConfigStore.DefaultPath;

        _instance = SingleInstance.TryStart(_configPath, () => Dispatcher.BeginInvoke(ShowMainWindow));
        if (_instance == null)
        {
            Shutdown(0); // Already running; that instance shows its window.
            return;
        }

        // Information by default; Logging.Verbose in appsettings.json switches to Debug once the config is loaded.
        _levelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(_levelSwitch)
            .WriteTo.File(Path.Combine(LogDirectory, "sipintercom-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7)
            .CreateLogger();
        _loggerFactory = new SerilogLoggerFactory(Log.Logger);
        SIPSorcery.LogFactory.Set(_loggerFactory);
        _logger = _loggerFactory.CreateLogger("SipIntercom");

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        SessionEnding += (_, _) => ExitApplication();
        _logger.LogInformation("SIP-Intercom {Version} starting, configuration {Path}.", typeof(App).Assembly.GetName().Version, _configPath);

        if (e.Args.Length == 0)
        {
            MigrateLegacyConfig();
        }

        var config = LoadOrSetUp();
        if (config == null)
        {
            Shutdown(0);
            return;
        }

        _videoAvailable = InitialiseFFmpeg();

        _tray = new TrayIcon(_configPath, LogDirectory);
        _tray.OpenRequested += ShowMainWindow;
        _tray.SettingsRequested += OpenSettings;
        _tray.ExitRequested += ExitApplication;

        StartIntercom(config, showWindow: !config.Ui.StartMinimized);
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

    /// <summary>
    /// Loads the configuration. If it is missing, still the sample or invalid, the setup dialog is shown.
    /// Returns null if the user cancels.
    /// </summary>
    private IntercomConfig? LoadOrSetUp()
    {
        IntercomConfig? existing = null;
        if (File.Exists(_configPath))
        {
            try
            {
                existing = IntercomConfig.Load(_configPath, validate: false);
            }
            catch (ConfigException ex)
            {
                _logger.LogError(ex, "Configuration file cannot be read.");
                if (!Ask($"{ex.Message}{Environment.NewLine}{Environment.NewLine}{_configPath}{Environment.NewLine}{Environment.NewLine}" +
                         "Neu einrichten? Die alte Datei wird als .bak gesichert."))
                {
                    return null;
                }
                File.Copy(_configPath, _configPath + ".bak", overwrite: true);
            }

            if (existing != null && !ConfigStore.NeedsSetup(existing))
            {
                try
                {
                    existing.Validate();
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
        }

        _logger.LogInformation("Showing the setup dialog.");
        var setup = new SetupWindow(existing ?? new IntercomConfig(), _configPath, firstRun: true);
        if (setup.ShowDialog() != true)
        {
            return null;
        }

        if (!SaveConfig(setup.Result))
        {
            return null;
        }
        ApplyAutostart(setup.AutostartEnabled);
        return setup.Result;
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

    private bool SaveConfig(IntercomConfig config)
    {
        try
        {
            ConfigStore.Save(config, _configPath);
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
        var window = new MainWindow(phone, config, _videoAvailable);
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

        try
        {
            phone.Start();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Starting the SIP stack failed.");
            _tray?.SetRegistration(RegistrationState.Failed, "SIP konnte nicht gestartet werden");
            if (Ask($"SIP konnte nicht gestartet werden:{Environment.NewLine}{ex.Message}{Environment.NewLine}{Environment.NewLine}" +
                    $"Ist der lokale Port ({config.Sip.LocalPort}) schon von einem anderen Programm belegt?{Environment.NewLine}{Environment.NewLine}" +
                    "Einstellungen öffnen?"))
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
        if (_config == null || _exiting) return;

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
        var setup = new SetupWindow(copy, _configPath, firstRun: false);
        if (_window is { IsVisible: true })
        {
            setup.Owner = _window;
            setup.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        if (setup.ShowDialog() != true || !SaveConfig(setup.Result))
        {
            return;
        }
        ApplyAutostart(setup.AutostartEnabled);

        bool wasVisible = _window?.IsVisible ?? true;
        _logger.LogInformation("Restarting the SIP stack with the new settings.");
        StopIntercom();
        StartIntercom(setup.Result, wasVisible);
    }

    private void StopIntercom()
    {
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
