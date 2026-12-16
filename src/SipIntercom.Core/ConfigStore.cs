using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SipIntercom.Core;

/// <summary>
/// Where the configuration lives and how it is written: one file per Windows user under
/// <c>%APPDATA%\SipIntercom\appsettings.json</c>, so it survives updates of the exe.
/// </summary>
public static class ConfigStore
{
    public const string FileName = "appsettings.json";

    /// <summary>Values of the old sample <c>appsettings.json</c> that was shipped next to the exe.</summary>
    private const string SampleServer = "192.168.1.10";
    private const string SampleUsername = "620";

    private static readonly JsonSerializerOptions ReadableJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SipIntercom");

    public static string DefaultPath { get; } = Path.Combine(DefaultDirectory, FileName);

    /// <summary>
    /// Copies an old <c>appsettings.json</c> from the program folder to the central location,
    /// unless the central file already exists. Returns true if something was copied.
    /// </summary>
    public static bool MigrateLegacy(string legacyDirectory, string targetPath)
    {
        var legacy = Path.Combine(legacyDirectory, FileName);
        if (File.Exists(targetPath) || !File.Exists(legacy))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        File.Copy(legacy, targetPath);
        return true;
    }

    /// <summary>
    /// True if the configuration has not been filled in yet: no server or user, or still the
    /// values of the shipped sample file without a password.
    /// </summary>
    public static bool NeedsSetup(IntercomConfig config) =>
        string.IsNullOrWhiteSpace(config.Sip.Server) ||
        string.IsNullOrWhiteSpace(config.Sip.Username) ||
        (config.Sip.Server.Trim() == SampleServer &&
         config.Sip.Username.Trim() == SampleUsername &&
         string.IsNullOrEmpty(config.Sip.Password));

    /// <summary>Writes the configuration atomically (temp file + replace).</summary>
    public static void Save(IntercomConfig config, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, ToJson(config), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The configuration as commented JSON, in the same layout as the documentation.</summary>
    public static string ToJson(IntercomConfig c)
    {
        static string S(string? value) => JsonSerializer.Serialize(value ?? "", ReadableJson);
        static string B(bool value) => value ? "true" : "false";
        static string E(Enum value) => S(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));

        var stations = c.DoorStations.Count == 0
            ? "[]"
            : "[" + Environment.NewLine + string.Join("," + Environment.NewLine,
                  c.DoorStations.Select(d => $"    {{ \"SipUser\": {S(d.SipUser)}, \"Name\": {S(d.Name)} }}")) +
              Environment.NewLine + "  ]";

        var sb = new StringBuilder();
        void L(string code, string comment) => sb.AppendLine(code.PadRight(36) + "// " + comment);
        sb.AppendLine("{");
        sb.AppendLine("  // Anmeldung an der FreePBX als eigene Nebenstelle (Extension).");
        sb.AppendLine("  \"Sip\": {");
        L($"    \"Server\": {S(c.Sip.Server)},", "IP oder Hostname der FreePBX");
        L($"    \"Port\": {c.Sip.Port},", "SIP-Port der FreePBX (PJSIP Standard: 5060)");
        L($"    \"Transport\": {E(c.Sip.Transport)},", "\"udp\" oder \"tcp\"");
        L($"    \"Username\": {S(c.Sip.Username)},", "Extension dieses Programms");
        L($"    \"AuthUsername\": {S(c.Sip.AuthUsername)},", "nur nötig, wenn der Auth-Benutzer von der Extension abweicht");
        L($"    \"Password\": {S(c.Sip.Password)},", "Secret der Extension");
        L($"    \"LocalPort\": {c.Sip.LocalPort},", "lokaler SIP-Port, 0 = beliebiger freier Port");
        sb.AppendLine($"    \"RegisterExpirySeconds\": {c.Sip.RegisterExpirySeconds},");
        L($"    \"KeepAliveSeconds\": {c.Sip.KeepAliveSeconds}", "UDP-Keep-Alive an die FreePBX, hält Firewall/NAT offen (0 = aus)");
        sb.AppendLine("  },");
        sb.AppendLine();
        sb.AppendLine("  // Optional: Namen der Sprechstellen überschreiben.");
        sb.AppendLine("  // Leer lassen, dann wird der CallerID-Name aus der FreePBX angezeigt.");
        sb.AppendLine("  // Beispiel: [ { \"SipUser\": \"621\", \"Name\": \"Haustür\" } ]");
        sb.AppendLine($"  \"DoorStations\": {stations},");
        sb.AppendLine();
        sb.AppendLine("  \"Door\": {");
        L($"    \"DtmfCode\": {S(c.Door.DtmfCode)},", "DTMF-Folge zum Türöffnen");
        L($"    \"DtmfMode\": {E(c.Door.DtmfMode)},", "\"rfc2833\" (RTP-Event) oder \"info\" (SIP INFO)");
        sb.AppendLine($"    \"ToneDurationMs\": {c.Door.ToneDurationMs},");
        sb.AppendLine($"    \"TonePauseMs\": {c.Door.TonePauseMs}");
        sb.AppendLine("  },");
        sb.AppendLine();
        sb.AppendLine("  \"Audio\": {");
        L($"    \"InputDevice\": {S(c.Audio.InputDevice)},", "Teil des Mikrofon-Namens, leer = Windows-Standard");
        L($"    \"OutputDevice\": {S(c.Audio.OutputDevice)}", "Teil des Lautsprecher-Namens, leer = Windows-Standard");
        sb.AppendLine("  },");
        sb.AppendLine();
        sb.AppendLine("  \"Ui\": {");
        L($"    \"RingtoneFile\": {S(c.Ui.RingtoneFile)},", "eigener Klingelton (WAV), leer = eingebauter Ton");
        L($"    \"TopmostDuringCall\": {B(c.Ui.TopmostDuringCall)},", "Fenster beim Klingeln/Gespräch im Vordergrund halten");
        L($"    \"StartMinimized\": {B(c.Ui.StartMinimized)}", "true = beim Start nur im Infobereich (Tray), Fenster erst beim Klingeln");
        sb.AppendLine("  },");
        sb.AppendLine();
        sb.AppendLine("  // Optionales Diagnose-Log für die Fehlersuche (Logdatei siehe README). Normal beides aus lassen.");
        sb.AppendLine("  \"Logging\": {");
        L($"    \"Verbose\": {B(c.Logging.Verbose)},", "true = ausführlich: SDP, Codecs, RTP-Adressen, Video-Statistik");
        L($"    \"SipMessages\": {B(c.Logging.SipMessages)}", "true = alle SIP-Nachrichten vollständig mitschreiben");
        sb.AppendLine("  },");
        sb.AppendLine();
        sb.AppendLine("  // Automatische Updates: Ordner (z. B. \\\\server\\freigabe\\SipIntercom) oder http(s)-Adresse mit version.json und SipIntercom.exe.");
        sb.AppendLine("  \"Update\": {");
        L($"    \"Source\": {S(c.Update.Source)},", "leer = keine automatischen Updates");
        L($"    \"CheckIntervalHours\": {c.Update.CheckIntervalHours}", "Stunden zwischen zwei Prüfungen, 0 = nur nach dem Start");
        sb.AppendLine("  },");
        sb.AppendLine();
        sb.AppendLine("  // Nicht stören nach Zeitplan, z. B. \"Mo-Fr 22:00-06:30; Sa-So 00:00-24:00\". Von Hand schaltbar im Menü.");
        sb.AppendLine("  \"DoNotDisturb\": {");
        L($"    \"Enabled\": {B(c.DoNotDisturb.Enabled)},", "false = Nicht stören gibt es nicht (kein Knopf, kein Zeitplan)");
        L($"    \"Schedule\": {S(c.DoNotDisturb.Schedule)},", "leer = kein Zeitplan");
        L($"    \"Mode\": {E(c.DoNotDisturb.Mode)}", "\"silent\" = ohne Ton anzeigen, \"reject\" = als besetzt abweisen");
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
