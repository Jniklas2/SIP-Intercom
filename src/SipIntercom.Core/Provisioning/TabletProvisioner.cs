using System.Text;

namespace SipIntercom.Core.Provisioning;

/// <summary>Result of one adb call: exit code and everything it printed.</summary>
public readonly record struct AdbResult(int ExitCode, string Output)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>Runs adb with the given arguments (without "adb").</summary>
public delegate Task<AdbResult> AdbRunner(IReadOnlyList<string> arguments, CancellationToken cancellationToken);

/// <summary>
/// Sets up one tablet over the network with adb: connect, install the app, make it device owner, grant
/// "Über anderen Apps einblenden" and the battery exemption, send the settings, open the app.
/// </summary>
public sealed class TabletProvisioner
{
    public const string Package = "io.github.jniklas2.sipintercom";
    public const string AdminComponent = Package + "/.AdminReceiver";
    public const string ProvisionComponent = Package + "/.ProvisionReceiver";
    public const string MainComponent = Package + "/.MainActivity";

    /// <summary>FLAG_RECEIVER_FOREGROUND | FLAG_INCLUDE_STOPPED_PACKAGES: also reaches a freshly installed app.</summary>
    private const string BroadcastFlags = "0x10000020";

    private readonly AdbRunner _adb;
    private readonly Action<string> _log;

    /// <summary>How long to wait for "USB-Debugging zulassen?" on the tablet.</summary>
    public TimeSpan AuthorizationTimeout { get; init; } = TimeSpan.FromSeconds(90);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    public TabletProvisioner(AdbRunner adb, Action<string> log)
    {
        _adb = adb;
        _log = log;
    }

    /// <summary>Sets up the tablet; returns the status text for the list. Throws <see cref="ProvisioningException"/>.</summary>
    public async Task<string> RunAsync(SetupProfile profile, TabletEntry tablet, CancellationToken ct)
    {
        // Check the settings before touching the device.
        var config = profile.BuildConfig(tablet);
        var policy = profile.BuildPolicy(config);
        var serial = tablet.Serial;
        var warnings = new List<string>();

        await ConnectAsync(serial, ct);
        try
        {
            if (!string.IsNullOrWhiteSpace(profile.ApkPath))
            {
                _log("App wird installiert …");
                var install = await _adb(["-s", serial, "install", "-r", profile.ApkPath], ct);
                if (install.Output.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.Ordinal))
                {
                    warnings.Add("neuere App schon installiert");
                    _log("Auf dem Tablet ist schon eine neuere Version, sie bleibt.");
                }
                else if (!install.Ok || !install.Output.Contains("Success", StringComparison.Ordinal))
                {
                    throw new ProvisioningException("Installation fehlgeschlagen: " + LastLine(install.Output));
                }
            }
            else if (!(await Shell(serial, ct, "pm", "path", Package)).Output.Contains("package:", StringComparison.Ordinal))
            {
                throw new ProvisioningException("Die App ist nicht installiert und keine APK ausgewählt.");
            }

            if (profile.DeviceOwner)
            {
                if (await IsDeviceOwnerAsync(serial, ct))
                {
                    _log("App ist schon Geräteeigentümer.");
                }
                else
                {
                    _log("App wird Geräteeigentümer …");
                    var owner = await Shell(serial, ct, "dpm", "set-device-owner", AdminComponent);
                    if (!owner.Output.Contains("Success", StringComparison.Ordinal))
                    {
                        warnings.Add("kein Geräteeigentümer");
                        _log("Geräteeigentümer ging nicht (Kiosk und stille Updates fehlen): " + LastLine(owner.Output));
                    }
                }
            }

            _log("Rechte werden gesetzt …");
            await Shell(serial, ct, "pm", "grant", Package, "android.permission.RECORD_AUDIO");
            await Shell(serial, ct, "appops", "set", Package, "SYSTEM_ALERT_WINDOW", "allow");
            await Shell(serial, ct, "dumpsys", "deviceidle", "whitelist", "+" + Package);

            _log("Einstellungen werden übertragen …");
            var args = new List<string>
            {
                "am", "broadcast", "-f", BroadcastFlags, "-n", ProvisionComponent,
                "--es", "config", Base64(ConfigStore.ToJson(config)),
                "--ez", "kiosk", profile.Kiosk ? "true" : "false",
                "--ez", "startOnBoot", "true",
            };
            // An empty extra would get lost on the device's shell, so "no policy" has its own flag.
            args.AddRange(policy.Length == 0 ? ["--ez", "clearPolicy", "true"] : ["--es", "policy", Base64(policy)]);
            if (!string.IsNullOrWhiteSpace(profile.AdminPin))
            {
                args.AddRange(["--es", "pin", profile.AdminPin.Trim()]);
            }
            var broadcast = await Shell(serial, ct, args.ToArray());
            var (ok, message) = ParseBroadcastResult(broadcast.Output);
            if (!ok)
            {
                throw new ProvisioningException(message);
            }
            _log(message);

            await Shell(serial, ct, "am", "start", "-n", MainComponent);
            return warnings.Count == 0 ? "Fertig" : "Fertig (" + string.Join(", ", warnings) + ")";
        }
        finally
        {
            await _adb(["disconnect", serial], CancellationToken.None);
        }
    }

    private async Task ConnectAsync(string serial, CancellationToken ct)
    {
        _log($"Verbinde mit {serial} …");
        var connect = await _adb(["connect", serial], ct);
        if (!connect.Output.Contains("connected", StringComparison.OrdinalIgnoreCase) ||
            connect.Output.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
            connect.Output.Contains("cannot", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProvisioningException("Keine Verbindung: " + LastLine(connect.Output) +
                " (adb übers Netzwerk an, Port 5555 in der Firewall frei?)");
        }

        var deadline = DateTime.UtcNow + AuthorizationTimeout;
        bool asked = false;
        while (true)
        {
            var state = await _adb(["-s", serial, "get-state"], ct);
            var text = state.Output.Trim();
            if (state.Ok && text.EndsWith("device", StringComparison.Ordinal))
            {
                return;
            }
            if (DateTime.UtcNow >= deadline)
            {
                throw new ProvisioningException(text.Contains("unauthorized", StringComparison.Ordinal)
                    ? "Am Tablet wurde „USB-Debugging zulassen?“ nicht bestätigt."
                    : "Tablet antwortet nicht: " + LastLine(text));
            }
            if (!asked && text.Contains("unauthorized", StringComparison.Ordinal))
            {
                _log("Bitte am Tablet „USB-Debugging zulassen?“ bestätigen (Haken bei „Immer von diesem Computer zulassen“).");
                asked = true;
            }
            await Task.Delay(PollInterval, ct);
        }
    }

    private async Task<bool> IsDeviceOwnerAsync(string serial, CancellationToken ct)
    {
        var output = (await Shell(serial, ct, "dumpsys", "device_policy")).Output;
        int index = output.IndexOf("Device Owner", StringComparison.Ordinal);
        return index >= 0 && output.IndexOf("ComponentInfo{" + Package + "/", index, StringComparison.Ordinal) is var at &&
            at >= 0 && at - index < 400;
    }

    private Task<AdbResult> Shell(string serial, CancellationToken ct, params string[] command) =>
        _adb(["-s", serial, "shell", .. command], ct);

    /// <summary>
    /// Reads the answer of "am broadcast": <c>Broadcast completed: result=-1, data="OK: …"</c>.
    /// </summary>
    public static (bool Ok, string Message) ParseBroadcastResult(string output)
    {
        const string marker = "result=";
        int index = output.LastIndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return (false, "Keine Antwort der App: " + LastLine(output));
        }
        var rest = output[(index + marker.Length)..];
        int end = 0;
        while (end < rest.Length && (rest[end] == '-' || char.IsAsciiDigit(rest[end]))) end++;
        int.TryParse(rest[..end], out int code);

        string? data = null;
        int dataIndex = rest.IndexOf("data=\"", StringComparison.Ordinal);
        if (dataIndex >= 0)
        {
            var start = dataIndex + 6;
            var close = rest.LastIndexOf('"');
            data = close > start ? rest[start..close] : rest[start..];
        }

        return code switch
        {
            -1 => (true, data ?? "OK"),
            0 => (false, "Die App hat nicht geantwortet (zu alte Version auf dem Tablet?)."),
            _ => (false, data ?? $"Fehler {code}"),
        };
    }

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static string LastLine(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "(keine Ausgabe)" : lines[^1];
    }
}

public sealed class ProvisioningException(string message) : Exception(message);
