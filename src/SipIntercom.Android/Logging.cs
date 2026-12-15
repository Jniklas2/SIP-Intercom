using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using AndroidLog = Android.Util.Log;

namespace SipIntercom.Android;

/// <summary>Log file in the app's storage (7 days) plus logcat, so that <c>adb logcat -s SipIntercom</c> shows it too.</summary>
public static class Logging
{
    private static SerilogLoggerFactory? _factory;

    public static LoggingLevelSwitch Level { get; } = new(LogEventLevel.Information);

    public static string Directory { get; private set; } = "";

    public static Microsoft.Extensions.Logging.ILoggerFactory Factory => _factory ?? throw new InvalidOperationException("Logging not initialised.");

    public static void Initialise(string directory)
    {
        if (_factory != null) return;
        Directory = directory;
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(Level)
            .WriteTo.File(Path.Combine(directory, "sipintercom-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 7)
            .WriteTo.Sink(new LogcatSink())
            .CreateLogger();
        _factory = new SerilogLoggerFactory(Log.Logger);
        SIPSorcery.LogFactory.Set(_factory);
    }

    private sealed class LogcatSink : ILogEventSink
    {
        private const string Tag = "SipIntercom";

        public void Emit(LogEvent logEvent)
        {
            var text = logEvent.RenderMessage();
            if (logEvent.Exception != null)
            {
                text += Environment.NewLine + logEvent.Exception;
            }

            switch (logEvent.Level)
            {
                case LogEventLevel.Error or LogEventLevel.Fatal:
                    AndroidLog.Error(Tag, text);
                    break;
                case LogEventLevel.Warning:
                    AndroidLog.Warn(Tag, text);
                    break;
                case LogEventLevel.Information:
                    AndroidLog.Info(Tag, text);
                    break;
                default:
                    AndroidLog.Debug(Tag, text);
                    break;
            }
        }
    }
}
