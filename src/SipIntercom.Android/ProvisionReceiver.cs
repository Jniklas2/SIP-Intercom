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
/// <item><c>restartTime</c>: daily restart at "HH:mm", <c>off</c> = never (device owner only).</item>
/// <item><c>timeMillis</c> (<c>--el</c>, Unix ms) and <c>timeZone</c> (IANA, e.g. Europe/Berlin): set the clock (device owner only).</item>
/// <item><c>allowSettings</c> (<c>--ez</c>): show or hide "Einstellungen" without touching the other administrator settings.</item>
/// <item><c>status</c> (<c>--ez</c>): only report the state (version, registration, device owner, …).</item>
/// <item><c>checkUpdates</c> (<c>--ez</c>): ask the update source at once (as "Nach Updates suchen").</item>
/// <item><c>exportLogs</c> (<c>--ez</c>): copy the logs to the app's shared folder, so adb can pull them.</item>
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

            string? restartTime = intent.GetStringExtra("restartTime");
            if (!DailyRestart.TryParse(restartTime, out _))
            {
                throw new ConfigException($"Neustart-Uhrzeit „{restartTime}“ ist ungültig (HH:mm).");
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

            if (restartTime != null)
            {
                Prefs.SetRestartTime(context, restartTime);
                done.Add("Neustart " + NightlyRestart.Describe(context));
            }
            if (intent.HasExtra("allowSettings"))
            {
                bool allow = intent.GetBooleanExtra("allowSettings", true);
                AdminPolicy.SetAllowSettings(context, allow);
                done.Add("Einstellungen " + (allow ? "sichtbar" : "ausgeblendet"));
            }
            if (intent.HasExtra("timeMillis"))
            {
                var time = DateTimeOffset.FromUnixTimeMilliseconds(intent.GetLongExtra("timeMillis", 0));
                var zone = intent.GetStringExtra("timeZone");
                done.Add(DeviceOwner.SetClock(context, time, zone)
                    ? "Uhrzeit" + (string.IsNullOrEmpty(zone) ? "" : " (" + zone + ")")
                    : "Uhrzeit nicht gesetzt (nur als Geräteeigentümer)");
            }

            if (done.Count > 0)
            {
                DeviceOwner.Apply(context, logger);
                NightlyRestart.Schedule(context, logger); // after the clock and time zone were set
                MainActivity.KioskChanged();
                IntercomService.Restart(context);
                var owner = DeviceOwner.IsDeviceOwner(context) ? "Geräteeigentümer" : "kein Geräteeigentümer";
                var text = $"OK: {string.Join(", ", done)}; {owner}";
                logger.LogInformation("Set up by the admin tool: {Result}", text);
                SetResult(Result.Ok, text, null);
            }
            else if (intent.GetBooleanExtra("checkUpdates", false))
            {
                CheckUpdates(logger);
            }
            else if (intent.GetBooleanExtra("exportLogs", false))
            {
                SetResult(Result.Ok, ExportLogs(context), null);
            }
            else
            {
                SetResult(Result.Ok, Status(context), null);
            }
        }
        catch (Exception ex) when (ex is ConfigException or FormatException or IOException or System.Text.Json.JsonException)
        {
            logger.LogWarning("Set-up by the admin tool refused: {Message}", ex.Message);
            SetResult(Result.FirstUser, "Fehler: " + ex.Message, null);
        }
    }

    /// <summary>
    /// Checks for updates now and answers with the result, or after a few seconds (a broadcast may not take longer)
    /// with a note that the check goes on.
    /// </summary>
    private void CheckUpdates(ILogger logger)
    {
        var service = IntercomService.Instance;
        if (service == null)
        {
            SetResult(Result.FirstUser, "Fehler: Der Dienst der App läuft nicht.", null);
            return;
        }
        logger.LogInformation("Update check requested by the admin tool.");
        var pending = GoAsync()!;
        var check = service.CheckForUpdatesAsync();
        _ = Task.Run(async () =>
        {
            string text;
            if (await Task.WhenAny(check, Task.Delay(TimeSpan.FromSeconds(8))) == check)
            {
                text = check.IsCompletedSuccessfully ? check.Result : "Prüfung fehlgeschlagen (siehe Log).";
            }
            else
            {
                text = "Prüfung läuft noch, das Ergebnis steht gleich unter „Status abfragen“.";
            }
            pending.SetResult(Result.Ok, "OK: " + (text.Length > 0 ? text : "Prüfung abgebrochen"), null);
            pending.Finish();
        });
    }

    /// <summary>State for the admin tool, one "Name: value" per line.</summary>
    private static string Status(Context context)
    {
        var info = context.PackageManager!.GetPackageInfo(context.PackageName!, 0)!;
        var service = IntercomService.Instance;
        var config = service?.Config;
        var lines = new List<string>
        {
            "Version: " + info.VersionName,
            "Android: " + global::Android.OS.Build.VERSION.Release + " (" + global::Android.OS.Build.Model + ")",
            "Dienst: " + (service == null ? "läuft nicht" : "läuft"),
        };
        if (service != null)
        {
            lines.Add("Anmeldung: " + service.Registration + (string.IsNullOrEmpty(service.RegistrationDetail) ? "" : " – " + service.RegistrationDetail));
            lines.Add("Anruf: " + service.CallState);
            if (config != null) lines.Add($"SIP: {config.Sip.Username}@{config.Sip.Server}:{config.Sip.Port} (lokal {config.Sip.LocalPort})");
            if (service.StartError != null) lines.Add("Fehler: " + service.StartError);
            if (service.LastEvent != null) lines.Add("Zuletzt: " + service.LastEvent);
            lines.Add("Video: " + (service.VideoAvailable ? "Hardware-Decoder vorhanden" : "kein Decoder"));
            lines.Add("Diagnose-Log: " + (config?.Logging.Verbose == true ? "an" : "aus"));
        }
        var ntp = global::Android.Provider.Settings.Global.GetString(context.ContentResolver, "ntp_server");
        var auto = global::Android.Provider.Settings.Global.GetInt(context.ContentResolver, global::Android.Provider.Settings.Global.AutoTime, 1) == 1;
        lines.Add($"Uhrzeit: {DateTime.Now:dd.MM.yyyy HH:mm:ss} ({Java.Util.TimeZone.Default!.ID}), " +
                  (auto ? "automatisch" + (string.IsNullOrEmpty(ntp) ? "" : " über " + ntp) : "von Hand gestellt") +
                  (IntercomService.LastClockSync is { } sync ? $"; Abgleich nach Anmeldung: {sync}" : ""));
        lines.Add("Updates: " + (string.IsNullOrWhiteSpace(config?.Update.Source)
            ? "keine Update-Quelle eingestellt"
            : AppUpdater.Info.Describe(DateTimeOffset.Now)));
        lines.Add("Nicht stören: " + (!IntercomService.Dnd.Allowed ? "abgeschaltet" : IntercomService.Dnd.Describe() ?? "aus"));
        lines.Add("Geräteeigentümer: " + (DeviceOwner.IsDeviceOwner(context) ? "ja" : "nein") +
                  ", Kiosk: " + (DeviceOwner.KioskActive(context) ? "an" : "aus") +
                  ", Autostart: " + (AdminPolicy.StartOnBoot(context) ? "an" : "aus"));
        lines.Add("Neustart: " + NightlyRestart.Describe(context));
        lines.Add("Vorgaben: " + (File.Exists(AdminPolicy.PolicyPath(context)) ? "ja" : "keine") +
                  ", Admin-PIN: " + (AdminPolicy.HasPin(context) ? "gesetzt" : "keine") +
                  ", Über anderen Apps: " + (Prefs.CanComeToFront(context) ? "ja" : "nein"));
        return string.Join("\n", lines);
    }

    /// <summary>Copies the log files to the app's folder on the shared storage; returns that folder.</summary>
    private static string ExportLogs(Context context)
    {
        var target = Path.Combine(context.GetExternalFilesDir(null)!.AbsolutePath, "logs");
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(Logging.Directory))
        {
            // The current file is open for writing; share it for reading.
            using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var copy = File.Create(Path.Combine(target, Path.GetFileName(file)));
            source.CopyTo(copy);
        }
        return target;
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
