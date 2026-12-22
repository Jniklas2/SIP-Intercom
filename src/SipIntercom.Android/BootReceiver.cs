using Android.App;
using Android.Content;
using Microsoft.Extensions.Logging;

namespace SipIntercom.Android;

/// <summary>
/// Starts the background service after the device booted or the app was updated, and after booting also opens
/// the app (possible with "Über anderen Apps einblenden", otherwise it waits in the background until it rings).
/// </summary>
[BroadcastReceiver(Name = "io.github.jniklas2.sipintercom.BootReceiver", Enabled = true, Exported = true)]
[IntentFilter([Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced])]
public sealed class BootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null) return;
        bool booted = intent?.Action == Intent.ActionBootCompleted;
        bool startOnBoot = AdminPolicy.StartOnBoot(context);
        if (!booted || startOnBoot)
        {
            IntercomService.Start(context);
        }
        else
        {
            // Alarms do not survive a reboot; otherwise the service sets it.
            Logging.Initialise(Path.Combine(context.FilesDir!.AbsolutePath, "logs"));
            NightlyRestart.Schedule(context, Logging.Factory.CreateLogger("Restart"));
        }
        // After booting and after an update (which closes the app) the screen comes back, as on a kiosk.
        if (startOnBoot && Prefs.CanComeToFront(context))
        {
            try
            {
                context.StartActivity(new Intent(context, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask));
            }
            catch (Exception)
            {
                // The service runs anyway and brings the screen to the front when it rings.
            }
        }
    }
}
