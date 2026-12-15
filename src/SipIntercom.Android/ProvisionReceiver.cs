using System.Text;
using Android.App;
using Android.Content;
using Microsoft.Extensions.Logging;
using SipIntercom.Core;

namespace SipIntercom.Android;

/// <summary>
/// Set-up over the network by the admin tool (SipIntercomAdmin.exe) via adb. Only adb/the shell may send it
/// (permission DUMP, which apps cannot get). Extras, all optional:
/// <list type="bullet">
/// <item><c>config</c>: appsettings.json, Base64 (UTF-8); replaces the settings.</item>
/// <item><c>policy</c>: policy.json, Base64 (UTF-8); <c>--ez clearPolicy true</c> removes the administrator settings.</item>
/// <item><c>pin</c>: new admin PIN (at least four digits).</item>
/// <item><c>kiosk</c>, <c>startOnBoot</c>: booleans (<c>--ez</c>).</item>
/// </list>
/// <code>adb shell am broadcast -f 32 -n io.github.jniklas2.sipintercom/.ProvisionReceiver --es config &lt;base64&gt; …</code>
/// Result code -1 (OK) or 1 (error), the data text says what happened.
/// </summary>
[BroadcastReceiver(Name = "io.github.jniklas2.sipintercom.ProvisionReceiver", Enabled = true, Exported = true,
    Permission = "android.permission.DUMP")]
public sealed class ProvisionReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null || intent == null) return;
        Logging.Initialise(Path.Combine(context.FilesDir!.AbsolutePath, "logs"));
        var logger = Logging.Factory.CreateLogger<ProvisionReceiver>();

        try
        {
            var done = new List<string>();

            // Check everything first, so a mistake changes nothing.
            string? configJson = Decode(intent.GetStringExtra("config"), "config");
            IntercomConfig? config = configJson != null ? IntercomConfig.Parse(configJson) : null;
            string? policyJson = intent.GetBooleanExtra("clearPolicy", false) ? "" : Decode(intent.GetStringExtra("policy"), "policy");
            if (!string.IsNullOrWhiteSpace(policyJson)) ConfigPolicy.Parse(policyJson);
            string? pin = intent.GetStringExtra("pin");
            if (pin != null && (pin.Length < AdminPolicy.MinPinLength || !pin.All(char.IsAsciiDigit)))
            {
                throw new ConfigException($"Die PIN muss aus mindestens {AdminPolicy.MinPinLength} Ziffern bestehen.");
            }

            if (config != null)
            {
                ConfigStore.Save(config, IntercomService.ConfigPath(context));
                done.Add("Einstellungen");
            }
            if (policyJson != null)
            {
                AdminPolicy.SaveJson(context, policyJson);
                done.Add(string.IsNullOrWhiteSpace(policyJson) ? "Vorgaben entfernt" : "Vorgaben");
            }
            if (pin != null)
            {
                AdminPolicy.SetPin(context, pin);
                done.Add("PIN");
            }
            if (intent.HasExtra("kiosk"))
            {
                Prefs.SetKiosk(context, intent.GetBooleanExtra("kiosk", true));
                done.Add("Kiosk " + (Prefs.Kiosk(context) ? "an" : "aus"));
            }
            if (intent.HasExtra("startOnBoot"))
            {
                Prefs.SetStartOnBoot(context, intent.GetBooleanExtra("startOnBoot", true));
                done.Add("Autostart " + (Prefs.StartOnBoot(context) ? "an" : "aus"));
            }

            DeviceOwner.Apply(context, logger);
            MainActivity.KioskChanged();
            IntercomService.Restart(context);

            var owner = DeviceOwner.IsDeviceOwner(context) ? "Geräteeigentümer" : "kein Geräteeigentümer";
            var text = $"OK: {(done.Count == 0 ? "nichts geändert" : string.Join(", ", done))}; {owner}";
            logger.LogInformation("Set up by the admin tool: {Result}", text);
            SetResult(Result.Ok, text, null);
        }
        catch (Exception ex) when (ex is ConfigException or FormatException or IOException or System.Text.Json.JsonException)
        {
            logger.LogWarning("Set-up by the admin tool refused: {Message}", ex.Message);
            SetResult(Result.FirstUser, "Fehler: " + ex.Message, null);
        }
    }

    private static string? Decode(string? base64, string name)
    {
        if (base64 == null) return null;
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            throw new ConfigException($"{name} ist kein gültiges Base64.");
        }
    }
}
