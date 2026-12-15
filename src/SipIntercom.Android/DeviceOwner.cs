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
            logger.LogInformation("Device owner: microphone granted, fixed as home screen.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Applying the device owner settings failed.");
        }
    }

    /// <summary>Gives up the device owner role (the home screen setting is removed with it).</summary>
    public static void Remove(Context context)
    {
        var manager = Manager(context);
        if (manager == null || !IsDeviceOwner(context)) return;
        manager.ClearPackagePersistentPreferredActivities(Admin(context), context.PackageName);
#pragma warning disable CA1422 // deprecated, but still the only way for a device owner to give up the role
        manager.ClearDeviceOwnerApp(context.PackageName);
#pragma warning restore CA1422
    }
}
