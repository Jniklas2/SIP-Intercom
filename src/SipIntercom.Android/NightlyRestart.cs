using Android.App;
using Android.App.Admin;
using Android.Content;
using Android.OS;
using Microsoft.Extensions.Logging;
using SipIntercom.Core;

namespace SipIntercom.Android;

/// <summary>
/// Restarts the tablet every day at the time set by the admin tool (<see cref="Prefs.RestartTime"/>), as device
/// owner. A call in progress is not cut off: the restart waits until it is over.
/// </summary>
public static class NightlyRestart
{
    /// <summary>Check again this often while a call is going on.</summary>
    private static readonly TimeSpan CallRetry = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A tablet that has only just started does not restart again: guards against a loop if the clock was wrong
    /// after booting and the alarm fires a second time.
    /// </summary>
    private static readonly TimeSpan MinUptime = TimeSpan.FromMinutes(30);

    /// <summary>The configured time, or null if off or not device owner.</summary>
    public static TimeOnly? Time(Context context) =>
        DeviceOwner.IsDeviceOwner(context) && DailyRestart.TryParse(Prefs.RestartTime(context), out var time) ? time : null;

    /// <summary>For the status: "täglich 00:00" or "aus".</summary>
    public static string Describe(Context context)
    {
        if (!DailyRestart.TryParse(Prefs.RestartTime(context), out var time) || time == null) return "aus";
        return "täglich " + time.Value.ToString("HH:mm") + (DeviceOwner.IsDeviceOwner(context) ? "" : " (geht nur als Geräteeigentümer)");
    }

    /// <summary>Sets the alarm for the next restart, or removes it. Call after booting and after a change.</summary>
    public static void Schedule(Context context, ILogger logger)
    {
        var alarms = (AlarmManager?)context.GetSystemService(Context.AlarmService);
        if (alarms == null) return;
        var pending = RestartIntent(context);
        alarms.Cancel(pending);
        if (Time(context) is not { } at) return;
        var next = DailyRestart.Next(DateTime.Now, at);
        At(alarms, pending, new DateTimeOffset(next));
        logger.LogInformation("Daily restart scheduled for {Next:dd.MM.yyyy HH:mm}.", next);
    }

    private static void At(AlarmManager alarms, PendingIntent pending, DateTimeOffset when) =>
        alarms.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, when.ToUnixTimeMilliseconds(), pending);

    private static PendingIntent RestartIntent(Context context) =>
        PendingIntent.GetBroadcast(context, 0, new Intent(context, typeof(NightlyRestartReceiver)), PendingIntentFlags.UpdateCurrent)!;

    internal static void Fire(Context context)
    {
        Logging.Initialise(Path.Combine(context.FilesDir!.AbsolutePath, "logs"));
        var logger = Logging.Factory.CreateLogger("Restart");
        if (Time(context) == null)
        {
            Schedule(context, logger); // switched off in the meantime: removes the alarm
            return;
        }
        if (TimeSpan.FromMilliseconds(SystemClock.ElapsedRealtime()) < MinUptime)
        {
            logger.LogInformation("Daily restart skipped: the tablet only just started.");
            Schedule(context, logger);
            return;
        }
        if (IntercomService.Instance is { } service && service.CallState != CallState.Idle)
        {
            logger.LogInformation("Daily restart postponed: call in progress ({State}).", service.CallState);
            var alarms = (AlarmManager)context.GetSystemService(Context.AlarmService)!;
            At(alarms, RestartIntent(context), DateTimeOffset.Now + CallRetry);
            return;
        }

        logger.LogInformation("Daily restart now.");
        try
        {
            var manager = (DevicePolicyManager)context.GetSystemService(Context.DevicePolicyService)!;
            manager.Reboot(DeviceOwner.Admin(context));
        }
        catch (Exception ex)
        {
            // E.g. refused during a phone call of the system; try again tomorrow.
            logger.LogWarning(ex, "Daily restart failed.");
            Schedule(context, logger);
        }
    }
}

/// <summary>Receives the restart alarm; only the system's alarm manager reaches it.</summary>
[BroadcastReceiver(Name = "io.github.jniklas2.sipintercom.NightlyRestartReceiver", Enabled = true, Exported = false)]
public sealed class NightlyRestartReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context != null) NightlyRestart.Fire(context);
    }
}

/// <summary>Sets the alarm again when the clock or the time zone changed, so it stays at the local time.</summary>
[BroadcastReceiver(Name = "io.github.jniklas2.sipintercom.ClockChangedReceiver", Enabled = true, Exported = false)]
[IntentFilter([global::Android.Content.Intent.ActionTimeChanged, global::Android.Content.Intent.ActionTimezoneChanged])]
public sealed class ClockChangedReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null) return;
        Logging.Initialise(Path.Combine(context.FilesDir!.AbsolutePath, "logs"));
        NightlyRestart.Schedule(context, Logging.Factory.CreateLogger("Restart"));
    }
}
