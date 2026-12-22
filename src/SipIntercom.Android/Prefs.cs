using Android.Content;

namespace SipIntercom.Android;

/// <summary>Device settings that are not part of appsettings.json.</summary>
public static class Prefs
{
    private const string Name = "device";

    private static ISharedPreferences Get(Context context) => context.GetSharedPreferences(Name, FileCreationMode.Private)!;

    /// <summary>Start after the device booted (default on: a wall tablet should come back by itself after a power cut).</summary>
    public static bool StartOnBoot(Context context) => Get(context).GetBoolean("startOnBoot", true);

    public static void SetStartOnBoot(Context context, bool value) => Get(context).Edit()!.PutBoolean("startOnBoot", value)!.Apply();

    public static string? GetString(Context context, string key) => Get(context).GetString(key, null);

    public static void SetString(Context context, string key, string value) => Get(context).Edit()!.PutString(key, value)!.Apply();

    /// <summary>Asked once to exclude the app from battery optimisation.</summary>
    public static bool AskedBattery(Context context) => Get(context).GetBoolean("askedBattery", false);

    public static void SetAskedBattery(Context context) => Get(context).Edit()!.PutBoolean("askedBattery", true)!.Apply();

    /// <summary>Kiosk mode (only as device owner): the app pins itself, nothing else can be opened. Default on.</summary>
    public static bool Kiosk(Context context) => Get(context).GetBoolean("kiosk", true);

    public static void SetKiosk(Context context, bool value) => Get(context).Edit()!.PutBoolean("kiosk", value)!.Apply();

    /// <summary>Daily restart time "HH:mm" (only as device owner); null = never (until the admin tool sets one).</summary>
    public static string? RestartTime(Context context) => Get(context).GetString("restartTime", null);

    public static void SetRestartTime(Context context, string? value) => Get(context).Edit()!.PutString("restartTime", value)!.Apply();

    /// <summary>Asked once for "Über anderen Apps einblenden".</summary>
    public static bool AskedOverlay(Context context) => Get(context).GetBoolean("askedOverlay", false);

    public static void SetAskedOverlay(Context context) => Get(context).Edit()!.PutBoolean("askedOverlay", true)!.Apply();

    /// <summary>
    /// Android 10 only lets an app open its screen from the background (after booting, when it rings) with the
    /// permission "Über anderen Apps einblenden".
    /// </summary>
    public static bool CanComeToFront(Context context) => global::Android.Provider.Settings.CanDrawOverlays(context);
}
