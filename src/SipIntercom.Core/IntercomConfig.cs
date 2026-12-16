using System.Text.Json;
using System.Text.Json.Serialization;

namespace SipIntercom.Core;

/// <summary>
/// Root of <c>appsettings.json</c>.
/// </summary>
public sealed class IntercomConfig
{
    public SipSettings Sip { get; set; } = new();

    /// <summary>
    /// Optional. Overrides the name sent by the PBX for a given SIP user / number.
    /// Leave empty to always use the caller name sent by FreePBX.
    /// </summary>
    public List<DoorStationSettings> DoorStations { get; set; } = new();

    public DoorSettings Door { get; set; } = new();

    public AudioSettings Audio { get; set; } = new();

    public UiSettings Ui { get; set; } = new();

    public LoggingSettings Logging { get; set; } = new();

    public UpdateSettings Update { get; set; } = new();

    public DoNotDisturbSettings DoNotDisturb { get; set; } = new();

    internal static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public static IntercomConfig Parse(string json, bool validate = true)
    {
        var config = JsonSerializer.Deserialize<IntercomConfig>(json, JsonOptions)
            ?? throw new ConfigException("Die Konfiguration ist leer.");
        config.DoorStations ??= new();
        if (validate)
        {
            config.Validate();
        }
        return config;
    }

    /// <summary>Reads the file; with <paramref name="validate"/> false only JSON errors are reported.</summary>
    public static IntercomConfig Load(string path, bool validate = true)
    {
        if (!File.Exists(path))
        {
            throw new ConfigException($"Konfigurationsdatei nicht gefunden: {path}");
        }

        try
        {
            return Parse(File.ReadAllText(path), validate);
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"Konfigurationsdatei ist kein gültiges JSON: {ex.Message}", ex);
        }
    }

    public void Validate()
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(Sip.Server)) errors.Add("Sip.Server fehlt.");
        if (string.IsNullOrWhiteSpace(Sip.Username)) errors.Add("Sip.Username fehlt.");
        if (Sip.Port is < 1 or > 65535) errors.Add("Sip.Port muss zwischen 1 und 65535 liegen.");
        if (Sip.LocalPort is < 0 or > 65535) errors.Add("Sip.LocalPort muss zwischen 0 und 65535 liegen.");
        if (Sip.RegisterExpirySeconds < 60) errors.Add("Sip.RegisterExpirySeconds muss mindestens 60 sein.");
        if (Sip.KeepAliveSeconds is < 0 or > 3600) errors.Add("Sip.KeepAliveSeconds muss zwischen 0 und 3600 liegen.");

        if (string.IsNullOrWhiteSpace(Door.DtmfCode))
        {
            errors.Add("Door.DtmfCode fehlt.");
        }
        else if (!Dtmf.TryParse(Door.DtmfCode, out _, out var invalid))
        {
            errors.Add($"Door.DtmfCode enthält ungültige Zeichen: '{invalid}'. Erlaubt sind 0-9, *, #, A-D.");
        }

        foreach (var station in DoorStations)
        {
            if (string.IsNullOrWhiteSpace(station.SipUser) || string.IsNullOrWhiteSpace(station.Name))
            {
                errors.Add("Jeder Eintrag in DoorStations braucht SipUser und Name.");
                break;
            }
        }

        if (Update.CheckIntervalHours < 0) errors.Add("Update.CheckIntervalHours darf nicht negativ sein.");
        if (!string.IsNullOrWhiteSpace(Update.Source) && !Updates.UpdateSource.IsValid(Update.Source))
        {
            errors.Add("Update.Source muss ein Ordner (z. B. \\\\server\\freigabe\\SipIntercom) oder eine http(s)-Adresse sein.");
        }

        if (!QuietSchedule.TryParse(DoNotDisturb.Schedule, out _, out var scheduleError))
        {
            errors.Add(scheduleError!);
        }

        if (errors.Count > 0)
        {
            throw new ConfigException("Fehler in der Konfiguration:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
        }
    }
}

public enum SipTransportKind
{
    Udp,
    Tcp,
}

public sealed class SipSettings
{
    /// <summary>Host name or IP address of the FreePBX.</summary>
    public string Server { get; set; } = "";

    public int Port { get; set; } = 5060;

    public SipTransportKind Transport { get; set; } = SipTransportKind.Udp;

    /// <summary>Extension of this program in FreePBX.</summary>
    public string Username { get; set; } = "";

    /// <summary>Optional, if the auth user differs from the extension.</summary>
    public string? AuthUsername { get; set; }

    public string Password { get; set; } = "";

    /// <summary>Local SIP port. 0 = choose a free port.</summary>
    public int LocalPort { get; set; } = 5060;

    public int RegisterExpirySeconds { get; set; } = 300;

    /// <summary>
    /// Interval of the UDP keep-alive (CRLF) to the PBX in seconds, 0 = off. Keeps firewall/NAT entries open,
    /// otherwise calls stop coming in after a few idle minutes until the next registration.
    /// </summary>
    public int KeepAliveSeconds { get; set; } = 25;

    public string EffectiveAuthUsername =>
        string.IsNullOrWhiteSpace(AuthUsername) ? Username : AuthUsername!;
}

public sealed class DoorStationSettings
{
    public string SipUser { get; set; } = "";
    public string Name { get; set; } = "";
}

public enum DtmfMode
{
    /// <summary>RTP events as per RFC 2833 / RFC 4733.</summary>
    Rfc2833,

    /// <summary>SIP INFO with application/dtmf-relay.</summary>
    Info,
}

public sealed class DoorSettings
{
    /// <summary>DTMF sequence that opens the door, e.g. "0#".</summary>
    public string DtmfCode { get; set; } = "0#";

    public DtmfMode DtmfMode { get; set; } = DtmfMode.Rfc2833;

    /// <summary>Duration of each tone in milliseconds.</summary>
    public int ToneDurationMs { get; set; } = 160;

    /// <summary>Pause between two tones in milliseconds.</summary>
    public int TonePauseMs { get; set; } = 120;
}

public sealed class AudioSettings
{
    /// <summary>Name (or part of it) of the microphone. Empty = Windows default.</summary>
    public string? InputDevice { get; set; }

    /// <summary>Name (or part of it) of the speaker. Empty = Windows default.</summary>
    public string? OutputDevice { get; set; }
}

public sealed class UiSettings
{
    /// <summary>Optional WAV file to use as ringtone. Empty = built-in tone.</summary>
    public string? RingtoneFile { get; set; }

    /// <summary>Keep the window on top of other windows while a call rings or is active.</summary>
    public bool TopmostDuringCall { get; set; } = true;

    /// <summary>Start minimized; the window pops up when a call comes in.</summary>
    public bool StartMinimized { get; set; } = false;
}

public sealed class LoggingSettings
{
    /// <summary>
    /// Detailed diagnostic log (debug level): SDP, negotiated codecs, RTP endpoints, video statistics,
    /// key frame requests and SIPSorcery internals. Off by default.
    /// </summary>
    public bool Verbose { get; set; } = false;

    /// <summary>Writes every SIP message sent and received to the log. Off by default.</summary>
    public bool SipMessages { get; set; } = false;
}

public sealed class UpdateSettings
{
    /// <summary>
    /// Where new versions are published: a folder (UNC path such as <c>\\server\share\SipIntercom</c>) or an
    /// http(s) URL, each containing <c>version.json</c> and the exe. A path or URL ending in <c>.json</c> names the
    /// manifest itself. Empty = no automatic updates.
    /// </summary>
    public string? Source { get; set; }

    /// <summary>Hours between two checks. 0 = only check once after the start.</summary>
    public int CheckIntervalHours { get; set; } = 4;
}

public sealed class DoNotDisturbSettings
{
    /// <summary>False removes "Nicht stören" completely (no button, no schedule), e.g. by an administrator.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Quiet times, e.g. "Mo-Fr 22:00-06:30; Sa-So 00:00-24:00"; empty = none.</summary>
    public string? Schedule { get; set; }

    /// <summary>What a call does while it is quiet.</summary>
    public DoNotDisturbMode Mode { get; set; } = DoNotDisturbMode.Silent;
}

public sealed class ConfigException : Exception
{
    public ConfigException(string message) : base(message) { }
    public ConfigException(string message, Exception inner) : base(message, inner) { }
}
