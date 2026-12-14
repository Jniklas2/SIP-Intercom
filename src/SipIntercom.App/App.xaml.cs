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
    private IntercomPhone? _phone;
    private SerilogLoggerFactory? _loggerFactory;

    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SipIntercom", "logs");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Information by default; Logging.Verbose in appsettings.json switches to Debug once the config is loaded.
        var levelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(levelSwitch)
            .WriteTo.File(Path.Combine(LogDirectory, "sipintercom-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7)
            .CreateLogger();
        _loggerFactory = new SerilogLoggerFactory(Log.Logger);
        SIPSorcery.LogFactory.Set(_loggerFactory);
        var logger = _loggerFactory.CreateLogger("SipIntercom");

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        logger.LogInformation("SIP-Intercom {Version} starting.", typeof(App).Assembly.GetName().Version);

        var configPath = e.Args.Length > 0 ? e.Args[0] : Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        IntercomConfig config;
        try
        {
            config = IntercomConfig.Load(configPath);
        }
        catch (ConfigException ex)
        {
            logger.LogError(ex, "Invalid configuration.");
            MessageBox.Show(ex.Message + Environment.NewLine + Environment.NewLine + configPath,
                "SIP-Intercom – Konfiguration", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        if (config.Logging.Verbose)
        {
            levelSwitch.MinimumLevel = LogEventLevel.Debug;
            logger.LogInformation("Verbose diagnostic log is on (Logging.Verbose).");
        }

        bool videoAvailable = InitialiseFFmpeg(logger);

        var mediaFactory = new WindowsMediaFactory(config.Audio, videoAvailable, _loggerFactory.CreateLogger("Media"));
        _phone = new IntercomPhone(config, mediaFactory, _loggerFactory.CreateLogger("Phone"));

        var window = new MainWindow(_phone, config, videoAvailable);
        MainWindow = window;
        window.Show();

        try
        {
            _phone.Start();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Starting the SIP stack failed.");
            MessageBox.Show($"SIP konnte nicht gestartet werden:{Environment.NewLine}{ex.Message}{Environment.NewLine}{Environment.NewLine}" +
                "Ist der lokale Port (Sip.LocalPort) schon von einem anderen Programm belegt?",
                "SIP-Intercom", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static bool InitialiseFFmpeg(Microsoft.Extensions.Logging.ILogger logger)
    {
        try
        {
            var ffmpegDir = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
            FFmpegInit.Initialise(null, Directory.Exists(ffmpegDir) ? ffmpegDir : null, logger);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "FFmpeg could not be loaded, video is disabled.");
            return false;
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unhandled exception.");
        MessageBox.Show(e.Exception.Message, "SIP-Intercom – Fehler", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _phone?.Dispose();
        _loggerFactory?.Dispose();
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
