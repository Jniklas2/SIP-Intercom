using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SipIntercom.Core.Provisioning;

/// <summary>
/// What the admin tool sets up: the settings shared by all tablets and the list of tablets with their own
/// extension. Saved as a JSON file by the tool, so the same set-up can be repeated after a reset or an update.
/// </summary>
public sealed class SetupProfile
{
    /// <summary>The app to install (SipIntercom.apk); empty = only change the settings.</summary>
    public string? ApkPath { get; set; }

    public string Server { get; set; } = "";
    public int Port { get; set; } = 5060;
    public SipTransportKind Transport { get; set; } = SipTransportKind.Udp;

    /// <summary>Local SIP port (source port) of the app on the tablet, 0 = any free port.</summary>
    public int LocalPort { get; set; } = 5060;

    /// <summary>Seconds of a registration.</summary>
    public int RegisterExpirySeconds { get; set; } = 300;

    /// <summary>UDP keep-alive to the PBX in seconds, 0 = off.</summary>
    public int KeepAliveSeconds { get; set; } = 25;

    /// <summary>One "SIP user = Name" per line.</summary>
    public string DoorStations { get; set; } = "";

    public string DtmfCode { get; set; } = "0#";
    public DtmfMode DtmfMode { get; set; } = DtmfMode.Rfc2833;
    public int ToneDurationMs { get; set; } = 160;
    public int TonePauseMs { get; set; } = 120;

    /// <summary>Sound file on the tablet; empty = the device's ringtone.</summary>
    public string? RingtoneFile { get; set; }

    /// <summary>Detailed diagnostic log.</summary>
    public bool Verbose { get; set; }

    /// <summary>Every SIP message in the log.</summary>
    public bool SipMessages { get; set; }

    /// <summary>"Nicht stören" schedule for all tablets without their own (see <see cref="TabletEntry.DndSchedule"/>).</summary>
    public string? DndSchedule { get; set; }

    public DoNotDisturbMode DndMode { get; set; } = DoNotDisturbMode.Silent;

    /// <summary>"Nicht stören" available on the tablets (each tablet can differ, see <see cref="TabletEntry.DndShow"/>).</summary>
    public bool DndEnabled { get; set; } = true;

    /// <summary>Set the tablet's date, time and time zone from this PC (device owner only).</summary>
    public bool SetClock { get; set; } = true;

    /// <summary>Time server for the tablets (host name or IP); empty = Android's default.</summary>
    public string? NtpServer { get; set; }

    /// <summary>
    /// Daily restart of the tablets at this local time ("HH:mm", device owner only); empty = never.
    /// </summary>
    public string? RestartTime { get; set; } = "00:00";

    /// <summary>Start after the tablet booted.</summary>
    public bool StartOnBoot { get; set; } = true;

    /// <summary>http(s) address of the update folder (with version.json); empty = no automatic updates.</summary>
    public string? UpdateSource { get; set; }

    /// <summary>Hours between two update checks, 0 = only after the start.</summary>
    public int UpdateCheckIntervalHours { get; set; } = 4;

    /// <summary>Admin PIN on the tablets; empty = leave as it is.</summary>
    public string? AdminPin { get; set; }

    /// <summary>Fix the values above, so they cannot be changed on the tablet.</summary>
    public bool LockValues { get; set; } = true;

    /// <summary>Hide "Einstellungen" on the tablet (the admin can still open them with the PIN).</summary>
    public bool HideSettings { get; set; } = true;

    public bool Kiosk { get; set; } = true;

    /// <summary>Make the app device owner (needed for kiosk mode and silent updates).</summary>
    public bool DeviceOwner { get; set; } = true;

    public List<TabletEntry> Tablets { get; set; } = new();

    public const int MinPinLength = 4;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static SetupProfile Parse(string json)
    {
        try
        {
            var profile = JsonSerializer.Deserialize<SetupProfile>(json, Json) ?? new SetupProfile();
            profile.Tablets ??= new();
            return profile;
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"Profil ist kein gültiges JSON: {ex.Message}", ex);
        }
    }

    public void Save(string path) => File.WriteAllText(path, ToJson(), new UTF8Encoding(false));

    public static SetupProfile Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>The door stations; throws <see cref="ConfigException"/> for a line without "=".</summary>
    public List<DoorStationSettings> ParseDoorStations()
    {
        var stations = new List<DoorStationSettings>();
        foreach (var raw in DoorStations.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            int separator = line.IndexOf('=');
            if (separator <= 0 || separator == line.Length - 1)
            {
                throw new ConfigException($"Sprechstelle „{line}“: bitte als „SIP-Benutzer = Name“ eintragen.");
            }
            stations.Add(new DoorStationSettings { SipUser = line[..separator].Trim(), Name = line[(separator + 1)..].Trim() });
        }
        return stations;
    }

    /// <summary>The app settings for one tablet. Throws <see cref="ConfigException"/> if something is missing.</summary>
    public IntercomConfig BuildConfig(TabletEntry tablet)
    {
        var config = BuildShared(android: true);
        config.Sip.Username = (tablet.Username ?? "").Trim();
        config.Sip.Password = tablet.Password ?? "";
        config.Sip.AuthUsername = string.IsNullOrWhiteSpace(tablet.AuthUsername) ? null : tablet.AuthUsername.Trim();
        if (tablet.DndShow is bool show)
        {
            config.DoNotDisturb.Enabled = show;
        }
        if (!string.IsNullOrWhiteSpace(tablet.DndSchedule))
        {
            config.DoNotDisturb.Schedule = tablet.DndSchedule.Trim();
        }
        config.Validate();
        if (!string.IsNullOrWhiteSpace(NtpServer) && !IsHostName(NtpServer.Trim()))
        {
            throw new ConfigException("NTP-Server: bitte nur einen Hostnamen oder eine IP-Adresse eintragen, z. B. ntp.firma.local.");
        }
        if (!DailyRestart.TryParse(RestartTime, out _))
        {
            throw new ConfigException("Täglicher Neustart: bitte als Uhrzeit „HH:mm“ eintragen (z. B. 00:00), leer = nie.");
        }
        if (!string.IsNullOrWhiteSpace(AdminPin) && (AdminPin.Trim().Length < MinPinLength || !AdminPin.Trim().All(char.IsAsciiDigit)))
        {
            throw new ConfigException($"Die Admin-PIN muss aus mindestens {MinPinLength} Ziffern bestehen.");
        }
        return config;
    }

    /// <summary>Host name, IPv4 or IPv6 address; nothing a shell would interpret.</summary>
    internal static bool IsHostName(string text) =>
        text.Length is > 0 and <= 253 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']');

    /// <summary>The shared settings without extension and password, checked except for those.</summary>
    private IntercomConfig BuildShared(bool android)
    {
        var config = new IntercomConfig();
        config.Sip.Server = Server.Trim();
        config.Sip.Port = Port;
        config.Sip.Transport = Transport;
        config.Sip.LocalPort = LocalPort;
        config.Sip.RegisterExpirySeconds = RegisterExpirySeconds;
        config.Sip.KeepAliveSeconds = KeepAliveSeconds;
        config.DoorStations = ParseDoorStations();
        config.Door.DtmfCode = DtmfCode.Trim();
        config.Door.DtmfMode = DtmfMode;
        config.Door.ToneDurationMs = ToneDurationMs;
        config.Door.TonePauseMs = TonePauseMs;
        // A sound file on the tablet means nothing on a PC.
        config.Ui.RingtoneFile = !android || string.IsNullOrWhiteSpace(RingtoneFile) ? null : RingtoneFile.Trim();
        config.Logging.Verbose = Verbose;
        config.Logging.SipMessages = SipMessages;
        config.Update.CheckIntervalHours = UpdateCheckIntervalHours;
        config.DoNotDisturb.Schedule = string.IsNullOrWhiteSpace(DndSchedule) ? null : DndSchedule.Trim();
        config.DoNotDisturb.Mode = DndMode;
        config.DoNotDisturb.Enabled = DndEnabled;
        config.Update.Source = string.IsNullOrWhiteSpace(UpdateSource) ? null : UpdateSource.Trim();
        if (android && config.Update.Source != null &&
            !(Uri.TryCreate(config.Update.Source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
        {
            throw new ConfigException("Update-Quelle: auf Android geht nur eine http(s)-Adresse.");
        }
        if (ToneDurationMs is < 40 or > 2000 || TonePauseMs is < 0 or > 2000)
        {
            throw new ConfigException("Tondauer (40–2000 ms) bzw. Tonpause (0–2000 ms) außerhalb des Bereichs.");
        }

        // Check everything else with a placeholder extension.
        var check = IntercomConfig.Parse(System.Text.Json.JsonSerializer.Serialize(config, IntercomConfig.JsonOptions), validate: false);
        check.Sip.Username = "check";
        check.Validate();
        return config;
    }

    /// <summary>
    /// Files for the Windows app with the shared settings: <c>policy.json</c> (for
    /// <c>%ProgramData%\SipIntercom</c>), the same as <c>.reg</c> for HKLM or a GPO, and an <c>appsettings.json</c>
    /// whose extension and password the user enters in the set-up dialog. With <see cref="LockValues"/> the values are
    /// enforced, otherwise only preset.
    /// </summary>
    public WindowsFiles BuildWindowsFiles()
    {
        var config = BuildShared(android: false);
        var paths = LockedPaths.Where(p => p is not ("Sip.Username" or "Sip.Password" or "Sip.AuthUsername" or "Ui.RingtoneFile"));
        var policy = ConfigPolicy.Build(config, paths, StartOnBoot, allowSettings: !HideSettings, enforce: LockValues);
        return new WindowsFiles(policy, ConfigPolicy.ToRegFile(policy), ConfigStore.ToJson(config));
    }

    /// <summary>Paths fixed with <see cref="LockValues"/>: everything the tool sets.</summary>
    public static readonly string[] LockedPaths =
    [
        "Sip.Server", "Sip.Port", "Sip.Transport", "Sip.LocalPort", "Sip.Username", "Sip.Password", "Sip.AuthUsername",
        "Sip.RegisterExpirySeconds", "Sip.KeepAliveSeconds",
        "DoorStations", "Door.DtmfCode", "Door.DtmfMode", "Door.ToneDurationMs", "Door.TonePauseMs",
        "Ui.RingtoneFile", "Logging.Verbose", "Logging.SipMessages", "Update.Source", "Update.CheckIntervalHours",
        "DoNotDisturb.Enabled", "DoNotDisturb.Schedule", "DoNotDisturb.Mode",
    ];

    /// <summary>policy.json for the tablet ("" = no administrator settings).</summary>
    public string BuildPolicy(IntercomConfig config) =>
        !LockValues && !HideSettings
            ? ""
            : ConfigPolicy.Build(config, LockValues ? LockedPaths : [], LockValues ? StartOnBoot : null, allowSettings: !HideSettings);
}

/// <summary>Configuration files for the Windows app.</summary>
public sealed record WindowsFiles(string PolicyJson, string RegFile, string AppSettingsJson);

public sealed class TabletEntry
{
    /// <summary>IP address or host name, optionally with ":port" (adb default 5555).</summary>
    public string Address { get; set; } = "";

    /// <summary>Extension (SIP user) of this tablet.</summary>
    public string Username { get; set; } = "";

    public string Password { get; set; } = "";

    public string? AuthUsername { get; set; }

    /// <summary>Free text, e.g. the room.</summary>
    public string? Note { get; set; }

    /// <summary>Own "Nicht stören" schedule of this tablet; empty = the shared one.</summary>
    public string? DndSchedule { get; set; }

    /// <summary>"Nicht stören" on this tablet: true = show, false = hide, null = as set for all (<see cref="SetupProfile.DndEnabled"/>).</summary>
    public bool? DndShow { get; set; }

    /// <summary>Older profiles: "NS aus" ticked.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DndOff
    {
        get => false;
        set { if (value) DndShow ??= false; }
    }

    /// <summary>adb serial: "host:port".</summary>
    [JsonIgnore]
    public string Serial
    {
        get
        {
            var address = Address.Trim();
            // IPv6 without port is not expected here; a single ':' means host:port.
            return address.Count(c => c == ':') == 1 ? address : address + ":5555";
        }
    }
}
