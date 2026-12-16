using Android;
using Android.App;
using Android.App.Admin;
using Android.Content;
using Microsoft.Extensions.Logging;

namespace SipIntercom.Android;

/// <summary>
/// Device administrator component. Made device owner once with
/// <c>adb shell dpm set-device-owner io.github.jniklas2.sipintercom/.AdminReceiver</c>, the app may install its
/// updates without asking, grant itself the microphone and stay the home screen.
/// </summary>
[BroadcastReceiver(Name = "io.github.jniklas2.sipintercom.AdminReceiver", Exported = true,
    Permission = "android.permission.BIND_DEVICE_ADMIN")]
[MetaData("android.app.device_admin", Resource = "@xml/device_admin")]
[IntentFilter(["android.app.action.DEVICE_ADMIN_ENABLED"])]
public sealed class AdminReceiver : DeviceAdminReceiver
{
}

public static class DeviceOwner
{
    private static DevicePolicyManager? Manager(Context context) =>
        (DevicePolicyManager?)context.GetSystemService(Context.DevicePolicyService);

    public static ComponentName Admin(Context context) => new(context, Java.Lang.Class.FromType(typeof(AdminReceiver)));

    public static bool IsDeviceOwner(Context context) => Manager(context)?.IsDeviceOwnerApp(context.PackageName) == true;

    /// <summary>As device owner: microphone granted and this app fixed as home screen.</summary>
    public static void Apply(Context context, ILogger logger)
    {
        var manager = Manager(context);
        if (manager == null || !IsDeviceOwner(context)) return;
        var admin = Admin(context);
        try
        {
            manager.SetPermissionGrantState(admin, context.PackageName!, Manifest.Permission.RecordAudio, PermissionGrantState.Granted);

            var home = new IntentFilter(Intent.ActionMain);
            home.AddCategory(Intent.CategoryHome);
            home.AddCategory(Intent.CategoryDefault);
            manager.AddPersistentPreferredActivity(admin, home, new ComponentName(context, Java.Lang.Class.FromType(typeof(MainActivity))));
            ApplyKiosk(context, Prefs.Kiosk(context));
            logger.LogInformation("Device owner: microphone granted, fixed as home screen, kiosk mode {Kiosk}.",
                Prefs.Kiosk(context) ? "on" : "off");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Applying the device owner settings failed.");
        }
    }

    /// <summary>
    /// Kiosk mode: only this app may pin itself (lock task) and then nothing else is reachable: no home or
    /// overview button, no status bar or notifications, no lock screen. The call screen pins itself in OnResume.
    /// </summary>
    public static void ApplyKiosk(Context context, bool on)
    {
        var manager = Manager(context);
        if (manager == null || !IsDeviceOwner(context)) return;
        var admin = Admin(context);
        manager.SetLockTaskPackages(admin, on ? [context.PackageName!] : []);
        manager.SetLockTaskFeatures(admin, LockTaskFeatures.None);
        manager.SetStatusBarDisabled(admin, on);
        manager.SetKeyguardDisabled(admin, on); // false if the device has a screen lock PIN; then it stays
    }

    /// <summary>
    /// Sets date, time and (if given) time zone, e.g. from the admin tool's PC. Only as device owner; switches the
    /// automatic time off, because Android refuses a manual time otherwise. Returns false if not possible.
    /// </summary>
    /// <summary>
    /// Sets the clock to <paramref name="time"/> but keeps "automatic time" as it was. Switching it back on also makes
    /// Android ask its own time server at once.
    /// </summary>
    public static bool CorrectClock(Context context, DateTimeOffset time)
    {
        var manager = Manager(context);
        if (manager == null || !IsDeviceOwner(context)) return false;
        var admin = Admin(context);
        var resolver = context.ContentResolver;
        var auto = global::Android.Provider.Settings.Global.GetString(resolver, global::Android.Provider.Settings.Global.AutoTime) ?? "1";
#pragma warning disable CA1422 // see SetClock
        manager.SetGlobalSetting(admin, global::Android.Provider.Settings.Global.AutoTime, "0"); // setTime refuses otherwise
        bool ok = manager.SetTime(admin, time.ToUnixTimeMilliseconds());
        if (auto != "0") manager.SetGlobalSetting(admin, global::Android.Provider.Settings.Global.AutoTime, auto);
#pragma warning restore CA1422
        return ok;
    }

    public static bool SetClock(Context context, DateTimeOffset time, string? timeZone)
    {
        var manager = Manager(context);
        if (manager == null || !IsDeviceOwner(context)) return false;
        var admin = Admin(context);
#pragma warning disable CA1422 // AUTO_TIME via setGlobalSetting: deprecated from Android 11, fine on the Android 10 tablets
        manager.SetGlobalSetting(admin, global::Android.Provider.Settings.Global.AutoTime, "0");
        if (!string.IsNullOrWhiteSpace(timeZone))
        {
            manager.SetGlobalSetting(admin, global::Android.Provider.Settings.Global.AutoTimeZone, "0");
            manager.SetTimeZone(admin, timeZone);
        }
#pragma warning restore CA1422
        return manager.SetTime(admin, time.ToUnixTimeMilliseconds());
    }

    /// <summary>True if the app should pin itself now.</summary>
    public static bool KioskActive(Context context) => IsDeviceOwner(context) && Prefs.Kiosk(context);

    /// <summary>Gives up the device owner role (the home screen setting is removed with it).</summary>
    public static void Remove(Context context)
    {
        var manager = Manager(context);
        if (manager == null || !IsDeviceOwner(context)) return;
        ApplyKiosk(context, false);
        manager.ClearPackagePersistentPreferredActivities(Admin(context), context.PackageName);
#pragma warning disable CA1422 // deprecated, but still the only way for a device owner to give up the role
        manager.ClearDeviceOwnerApp(context.PackageName);
#pragma warning restore CA1422
    }
}
