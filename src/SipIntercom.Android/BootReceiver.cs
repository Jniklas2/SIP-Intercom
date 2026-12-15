using Android.App;
using Android.Content;

namespace SipIntercom.Android;

/// <summary>Starts the background service after the device booted or the app was updated.</summary>
[BroadcastReceiver(Name = "io.github.jniklas2.sipintercom.BootReceiver", Enabled = true, Exported = true)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]
public sealed class BootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null) return;
        if (intent?.Action == Intent.ActionMyPackageReplaced || Prefs.StartOnBoot(context))
        {
            IntercomService.Start(context);
        }
    }
}
