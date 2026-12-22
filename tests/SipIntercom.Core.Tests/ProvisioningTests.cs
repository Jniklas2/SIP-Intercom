using System.Text;
using SipIntercom.Core;
using SipIntercom.Core.Provisioning;
using Xunit;

namespace SipIntercom.Core.Tests;

public sealed class ProvisioningTests
{
    private static SetupProfile Profile() => new()
    {
        ApkPath = @"C:\Releases\SipIntercom.apk",
        Server = "pbx.local",
        Port = 5070,
        LocalPort = 5080,
        KeepAliveSeconds = 0,
        ToneDurationMs = 200,
        Verbose = true,
        StartOnBoot = false,
        UpdateCheckIntervalHours = 12,
        DoorStations = "100 = Haustür\n\n101=Tor",
        DtmfCode = "*9#",
        UpdateSource = "http://intranet/sip/",
        AdminPin = "4711",
        Tablets = { new TabletEntry { Address = "10.0.5.20", Username = "201", Password = "geheim" } },
    };

    [Fact]
    public void Profile_round_trips_and_builds_the_tablet_settings()
    {
        var profile = SetupProfile.Parse(Profile().ToJson());
        var tablet = Assert.Single(profile.Tablets);
        Assert.Equal("10.0.5.20:5555", tablet.Serial);

        var config = profile.BuildConfig(tablet);
        Assert.Equal("pbx.local", config.Sip.Server);
        Assert.Equal(5070, config.Sip.Port);
        Assert.Equal(5080, config.Sip.LocalPort);
        Assert.Equal(0, config.Sip.KeepAliveSeconds);
        Assert.Equal(200, config.Door.ToneDurationMs);
        Assert.True(config.Logging.Verbose);
        Assert.Equal(12, config.Update.CheckIntervalHours);
        Assert.Equal("201", config.Sip.Username);
        Assert.Equal("geheim", config.Sip.Password);
        Assert.Equal(new[] { "Haustür", "Tor" }, config.DoorStations.Select(s => s.Name));
        Assert.Equal("http://intranet/sip/", config.Update.Source);

        var policy = ConfigPolicy.Parse(profile.BuildPolicy(config));
        Assert.True(policy.IsEnforced("Sip.Password"));
        Assert.True(policy.IsEnforced("Sip.LocalPort"));
        Assert.False(policy.SettingsAllowed);
        Assert.Equal(false, policy.EnforcedAutostart);
        Assert.True(policy.IsEnforced("Logging.Verbose"));
    }

    [Fact]
    public void Tablet_schedule_overrides_the_shared_one()
    {
        var profile = Profile();
        profile.DndSchedule = "Mo-Fr 22:00-06:00";
        profile.DndMode = DoNotDisturbMode.Reject;
        var shared = profile.BuildConfig(profile.Tablets[0]);
        Assert.Equal("Mo-Fr 22:00-06:00", shared.DoNotDisturb.Schedule);
        Assert.Equal(DoNotDisturbMode.Reject, shared.DoNotDisturb.Mode);
        Assert.True(ConfigPolicy.Parse(profile.BuildPolicy(shared)).IsEnforced("DoNotDisturb.Schedule"));

        profile.Tablets[0].DndSchedule = "täglich 12:00-13:00";
        Assert.Equal("täglich 12:00-13:00", profile.BuildConfig(profile.Tablets[0]).DoNotDisturb.Schedule);

        profile.Tablets[0].DndShow = false;
        Assert.False(profile.BuildConfig(profile.Tablets[0]).DoNotDisturb.Enabled);

        // Hidden for all, shown again on one tablet.
        profile.DndEnabled = false;
        Assert.False(profile.BuildConfig(new TabletEntry { Address = "10.0.5.21", Username = "202", Password = "x" }).DoNotDisturb.Enabled);
        profile.Tablets[0].DndShow = true;
        Assert.True(profile.BuildConfig(profile.Tablets[0]).DoNotDisturb.Enabled);
        profile.DndEnabled = true;
        profile.Tablets[0].DndShow = false;
        Assert.True(ConfigPolicy.Parse(profile.BuildPolicy(profile.BuildConfig(profile.Tablets[0]))).IsEnforced("DoNotDisturb.Enabled"));

        profile.Tablets[0].DndSchedule = "abends";
        Assert.Throws<ConfigException>(() => profile.BuildConfig(profile.Tablets[0]));
    }

    [Fact]
    public void Old_profiles_with_dnd_off_still_hide_it()
    {
        var profile = SetupProfile.Parse("""{ "Tablets": [ { "Address": "10.0.5.20", "DndOff": true } ] }""");
        Assert.False(profile.Tablets[0].DndShow);
        Assert.DoesNotContain("DndOff", profile.ToJson());
    }

    [Fact]
    public void Nothing_locked_and_settings_visible_means_no_policy()
    {
        var profile = Profile();
        profile.LockValues = false;
        profile.HideSettings = false;
        Assert.Equal("", profile.BuildPolicy(profile.BuildConfig(profile.Tablets[0])));
    }

    [Theory]
    [InlineData("10.0.5.20:5556", "10.0.5.20:5556")]
    [InlineData(" tablet-1 ", "tablet-1:5555")]
    public void Serial_adds_the_default_port(string address, string serial) =>
        Assert.Equal(serial, new TabletEntry { Address = address }.Serial);

    [Theory]
    [InlineData("12")]
    [InlineData("12ab")]
    [InlineData("1234; reboot")]
    public void Bad_pin_is_refused(string pin)
    {
        var profile = Profile();
        profile.AdminPin = pin;
        Assert.Throws<ConfigException>(() => profile.BuildConfig(profile.Tablets[0]));
    }

    [Fact]
    public void Smb_update_source_is_refused_on_android()
    {
        var profile = Profile();
        profile.UpdateSource = @"\\srv\upd";
        Assert.Throws<ConfigException>(() => profile.BuildConfig(profile.Tablets[0]));
    }

    [Theory]
    [InlineData("Broadcasting: Intent { … }\nBroadcast completed: result=-1, data=\"OK: Einstellungen; Geräteeigentümer\"", true, "OK: Einstellungen; Geräteeigentümer")]
    [InlineData("Broadcast completed: result=1, data=\"Fehler: Sip.Server fehlt.\"", false, "Fehler: Sip.Server fehlt.")]
    [InlineData("Broadcast completed: result=0", false, null)]
    [InlineData("Error: Activity not started", false, null)]
    public void Broadcast_result_is_read(string output, bool ok, string? message)
    {
        var result = TabletProvisioner.ParseBroadcastResult(output);
        Assert.Equal(ok, result.Ok);
        if (message != null) Assert.Equal(message, result.Message);
    }

    [Fact]
    public async Task Runs_all_steps_and_sends_the_settings()
    {
        var adb = new FakeAdb();
        var log = new List<string>();
        var provisioner = new TabletProvisioner(adb.Run, log.Add);

        var status = await provisioner.RunAsync(Profile(), Profile().Tablets[0], CancellationToken.None);

        Assert.Equal("Fertig", status);
        var commands = adb.Calls.Select(c => string.Join(' ', c)).ToList();
        Assert.Equal("connect 10.0.5.20:5555", commands[0]);
        Assert.Contains(@"-s 10.0.5.20:5555 install -r C:\Releases\SipIntercom.apk", commands);
        Assert.Contains("-s 10.0.5.20:5555 shell dpm set-device-owner io.github.jniklas2.sipintercom/.AdminReceiver", commands);
        Assert.Contains("-s 10.0.5.20:5555 shell appops set io.github.jniklas2.sipintercom SYSTEM_ALERT_WINDOW allow", commands);
        Assert.Equal("disconnect 10.0.5.20:5555", commands[^1]);

        var broadcast = adb.Calls.Single(c => c.Contains("broadcast")).ToList();
        var config = IntercomConfig.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(broadcast[broadcast.IndexOf("config") + 1])));
        Assert.Equal("201", config.Sip.Username);
        var policy = ConfigPolicy.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(broadcast[broadcast.IndexOf("policy") + 1])));
        Assert.True(policy.IsEnforced("Sip.Server"));
        Assert.Equal("4711", broadcast[broadcast.IndexOf("pin") + 1]);
        Assert.Equal("false", broadcast[broadcast.IndexOf("startOnBoot") + 1]);
        Assert.All(broadcast, arg => Assert.NotEqual("", arg));
    }

    [Fact]
    public async Task Clock_and_time_server_are_set()
    {
        var adb = new FakeAdb();
        var time = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        var provisioner = new TabletProvisioner(adb.Run, _ => { }) { Clock = () => time, TimeZone = () => "Europe/Berlin" };
        var profile = Profile();
        profile.NtpServer = "ntp.firma.local";

        await provisioner.RunAsync(profile, profile.Tablets[0], CancellationToken.None);

        var broadcast = adb.Calls.Single(c => c.Contains("broadcast")).ToList();
        Assert.Equal(time.ToUnixTimeMilliseconds().ToString(), broadcast[broadcast.IndexOf("timeMillis") + 1]);
        Assert.Equal("Europe/Berlin", broadcast[broadcast.IndexOf("timeZone") + 1]);
        var commands = adb.Calls.Select(c => string.Join(' ', c)).ToList();
        int ntp = commands.IndexOf("-s 10.0.5.20:5555 shell settings put global ntp_server ntp.firma.local");
        Assert.True(ntp > commands.FindIndex(c => c.Contains("broadcast")), "NTP after the manual time");
        Assert.Contains("-s 10.0.5.20:5555 shell settings put global auto_time 1", commands);
    }

    [Fact]
    public async Task Without_clock_and_server_nothing_is_sent()
    {
        var adb = new FakeAdb();
        var provisioner = new TabletProvisioner(adb.Run, _ => { });
        var profile = Profile();
        profile.SetClock = false;

        await provisioner.RunAsync(profile, profile.Tablets[0], CancellationToken.None);

        Assert.DoesNotContain("timeMillis", adb.Calls.Single(c => c.Contains("broadcast")));
        Assert.Contains(adb.Calls, c => string.Join(' ', c).EndsWith("settings delete global ntp_server"));
        Assert.DoesNotContain(adb.Calls, c => string.Join(' ', c).Contains("auto_time"));
    }

    [Theory]
    [InlineData("00:00", "00:00")]
    [InlineData(" 3:30 ", "03:30")]
    [InlineData("", "off")]
    [InlineData(null, "off")]
    public async Task Daily_restart_is_sent(string? setting, string sent)
    {
        var adb = new FakeAdb();
        var profile = Profile();
        profile.RestartTime = setting;
        profile = SetupProfile.Parse(profile.ToJson());

        await new TabletProvisioner(adb.Run, _ => { }).RunAsync(profile, profile.Tablets[0], CancellationToken.None);

        var broadcast = adb.Calls.Single(c => c.Contains("broadcast")).ToList();
        Assert.Equal(sent, broadcast[broadcast.IndexOf("restartTime") + 1]);
    }

    [Fact]
    public void Daily_restart_defaults_to_midnight_also_for_older_profiles() =>
        Assert.Equal("00:00", SetupProfile.Parse("{}").RestartTime);

    [Theory]
    [InlineData("24:00")]
    [InlineData("0")]
    [InlineData("00:00; reboot")]
    public void Bad_restart_time_is_refused(string time)
    {
        var profile = Profile();
        profile.RestartTime = time;
        Assert.Throws<ConfigException>(() => profile.BuildConfig(profile.Tablets[0]));
    }

    [Fact]
    public void Next_restart_is_always_in_the_future()
    {
        var midnight = new TimeOnly(0, 0);
        Assert.Equal(new DateTime(2026, 12, 23), DailyRestart.Next(new DateTime(2026, 12, 22, 10, 0, 0), midnight));
        Assert.Equal(new DateTime(2026, 12, 24), DailyRestart.Next(new DateTime(2026, 12, 23), midnight));
        Assert.Equal(new DateTime(2026, 12, 22, 23, 30, 0), DailyRestart.Next(new DateTime(2026, 12, 22, 10, 0, 0), new TimeOnly(23, 30)));
    }

    [Theory]
    [InlineData("ntp.firma.local; reboot")]
    [InlineData("ntp server")]
    [InlineData("$(id)")]
    public void Bad_time_server_is_refused(string server)
    {
        var profile = Profile();
        profile.NtpServer = server;
        Assert.Throws<ConfigException>(() => profile.BuildConfig(profile.Tablets[0]));
    }

    [Fact]
    public async Task Existing_device_owner_and_newer_app_are_fine()
    {
        var adb = new FakeAdb { Owner = true, InstallOutput = "Failure [INSTALL_FAILED_VERSION_DOWNGRADE]" };
        var provisioner = new TabletProvisioner(adb.Run, _ => { });

        var status = await provisioner.RunAsync(Profile(), Profile().Tablets[0], CancellationToken.None);

        Assert.Equal("Fertig (neuere App schon installiert)", status);
        Assert.DoesNotContain(adb.Calls, c => c.Contains("set-device-owner"));
    }

    [Fact]
    public async Task Waits_for_the_debugging_prompt_and_disconnects_on_errors()
    {
        var adb = new FakeAdb { UnauthorizedCount = 2, BroadcastOutput = "Broadcast completed: result=1, data=\"Fehler: kaputt\"" };
        var log = new List<string>();
        var provisioner = new TabletProvisioner(adb.Run, log.Add) { PollInterval = TimeSpan.Zero };

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => provisioner.RunAsync(Profile(), Profile().Tablets[0], CancellationToken.None));

        Assert.Equal("Fehler: kaputt", ex.Message);
        Assert.Single(log, l => l.Contains("zulassen"));
        Assert.Equal("disconnect", adb.Calls[^1][0]);
    }

    [Fact]
    public async Task Unreachable_tablet_is_reported()
    {
        var adb = new FakeAdb { ConnectOutput = "failed to connect to '10.0.5.20:5555': Connection refused" };
        var provisioner = new TabletProvisioner(adb.Run, _ => { });

        var ex = await Assert.ThrowsAsync<ProvisioningException>(() => provisioner.RunAsync(Profile(), Profile().Tablets[0], CancellationToken.None));
        Assert.Contains("Connection refused", ex.Message);
    }

    [Fact]
    public async Task Status_and_diagnostics_are_collected()
    {
        var adb = new FakeAdb { BroadcastOutput = "Broadcast completed: result=-1, data=\"Version: 0.4.2\nAnmeldung: Registered\"" };
        var provisioner = new TabletProvisioner(adb.Run, _ => { });

        var status = await provisioner.QueryStatusAsync(Profile().Tablets[0], CancellationToken.None);
        Assert.Equal("Version: 0.4.2\nAnmeldung: Registered", status);

        adb.BroadcastOutput = "Broadcast completed: result=-1, data=\"/storage/emulated/0/Android/data/io.github.jniklas2.sipintercom/files/logs\"";
        var folder = Path.Combine(Path.GetTempPath(), "sipintercom-diag-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = await provisioner.CollectDiagnosticsAsync(Profile().Tablets[0], folder, CancellationToken.None);
            Assert.Contains(files, f => f.EndsWith("logcat.txt"));
            Assert.Contains(adb.Calls, c => c.Contains("pull") && c.Contains("/storage/emulated/0/Android/data/io.github.jniklas2.sipintercom/files/logs"));
            Assert.Contains(adb.Calls, c => c.Contains("screencap"));
            Assert.Equal("disconnect", adb.Calls[^1][0]);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Only_the_chosen_diagnostics_are_fetched()
    {
        var adb = new FakeAdb();
        var provisioner = new TabletProvisioner(adb.Run, _ => { });
        var folder = Path.Combine(Path.GetTempPath(), "sipintercom-diag-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = await provisioner.CollectDiagnosticsAsync(Profile().Tablets[0], folder, DiagnosticsParts.Screenshot, CancellationToken.None);
            Assert.Single(files);
            Assert.Contains(adb.Calls, c => c.Contains("screencap"));
            Assert.DoesNotContain(adb.Calls, c => c.Contains("logcat") || c.Contains("broadcast"));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Theory]
    [InlineData(QuickChange.KioskOff, "kiosk", "false")]
    [InlineData(QuickChange.ShowSettings, "allowSettings", "true")]
    [InlineData(QuickChange.CheckUpdates, "checkUpdates", "true")]
    public async Task Quick_changes_send_only_that_setting(QuickChange change, string extra, string value)
    {
        var adb = new FakeAdb { BroadcastOutput = "Broadcast completed: result=-1, data=\"OK: Kiosk aus; Geräteeigentümer\"" };
        var provisioner = new TabletProvisioner(adb.Run, _ => { });

        var answer = await provisioner.ApplyQuickChangeAsync(Profile().Tablets[0], change, CancellationToken.None);

        Assert.Equal("Kiosk aus", answer);
        var broadcast = adb.Calls.Single(c => c.Contains("broadcast")).ToList();
        Assert.Equal(value, broadcast[broadcast.IndexOf(extra) + 1]);
        Assert.DoesNotContain("config", broadcast);
        Assert.Equal("disconnect", adb.Calls[^1][0]);
    }

    [Fact]
    public async Task Restart_stops_and_opens_the_app()
    {
        var adb = new FakeAdb();
        var provisioner = new TabletProvisioner(adb.Run, _ => { });
        await provisioner.ApplyQuickChangeAsync(Profile().Tablets[0], QuickChange.RestartApp, CancellationToken.None);
        var commands = adb.Calls.Select(c => string.Join(' ', c)).ToList();
        Assert.True(commands.FindIndex(c => c.Contains("force-stop")) < commands.FindIndex(c => c.Contains("am start")));
    }

    [Fact]
    public async Task Version_check_reads_the_installed_version()
    {
        var adb = new FakeAdb();
        var provisioner = new TabletProvisioner(adb.Run, _ => { });
        Assert.Equal("0.3.3", await provisioner.QueryVersionAsync(Profile().Tablets[0], CancellationToken.None));
        Assert.DoesNotContain(adb.Calls, c => c.Contains("broadcast"));
        Assert.Equal("disconnect", adb.Calls[^1][0]);
    }

    [Fact]
    public async Task Reboot_restarts_the_tablet()
    {
        var adb = new FakeAdb();
        var provisioner = new TabletProvisioner(adb.Run, _ => { });
        var answer = await provisioner.ApplyQuickChangeAsync(Profile().Tablets[0], QuickChange.RebootDevice, CancellationToken.None);
        Assert.Equal("startet neu", answer);
        Assert.Contains(adb.Calls, c => c.SequenceEqual(new[] { "-s", "10.0.5.20:5555", "reboot" }));
    }

    [Fact]
    public async Task Old_app_without_status_reports_its_version()
    {
        var adb = new FakeAdb { BroadcastOutput = "Broadcast completed: result=0" };
        var provisioner = new TabletProvisioner(adb.Run, _ => { });
        Assert.Equal("Version: 0.3.3 (ohne Statusabfrage)", await provisioner.QueryStatusAsync(Profile().Tablets[0], CancellationToken.None));
    }

    [Fact]
    public void Windows_files_carry_the_shared_settings()
    {
        var profile = Profile();
        profile.UpdateSource = @"\\srv\upd"; // a share is fine on Windows
        profile.RingtoneFile = "/sdcard/gong.mp3";
        var files = profile.BuildWindowsFiles();

        var policy = ConfigPolicy.Parse(files.PolicyJson);
        Assert.True(policy.IsEnforced("Sip.Server"));
        Assert.False(policy.IsEnforced("Sip.Username"));
        Assert.False(policy.IsEnforced("Sip.Password"));
        Assert.Equal(@"\\srv\upd", policy.Apply((string?)null).Update.Source);
        Assert.Equal(false, policy.EnforcedAutostart);

        var settings = IntercomConfig.Parse(files.AppSettingsJson, validate: false);
        Assert.Equal("pbx.local", settings.Sip.Server);
        Assert.Equal("", settings.Sip.Username);
        Assert.True(string.IsNullOrEmpty(settings.Ui.RingtoneFile));

        Assert.StartsWith("Windows Registry Editor Version 5.00", files.RegFile);
        Assert.Contains(@"[HKEY_LOCAL_MACHINE\Software\Policies\SipIntercom\Enforced\Sip]", files.RegFile);
        Assert.Contains("\"Server\"=\"pbx.local\"", files.RegFile);
        Assert.Contains("\"Port\"=dword:000013ce", files.RegFile);
        Assert.Contains("\"AllowSettings\"=dword:00000000", files.RegFile);
        Assert.Contains(@"""Source""=""\\\\srv\\upd""", files.RegFile);
        // "100=Haustür" NUL "101=Tor" NUL NUL in UTF-16LE
        Assert.Contains("\"DoorStations\"=hex(7):31,00,30,00,30,00,3d,00,48,00,61,00,75,00,73,00,74,00,fc,00,72,00,00,00,31,00", files.RegFile);
    }

    [Fact]
    public void Without_locking_windows_values_are_only_preset()
    {
        var profile = Profile();
        profile.LockValues = false;
        var policy = ConfigPolicy.Parse(profile.BuildWindowsFiles().PolicyJson);
        Assert.False(policy.IsEnforced("Sip.Server"));
        Assert.Equal("pbx.local", policy.Apply((string?)null).Sip.Server);
        Assert.Contains("[HKEY_LOCAL_MACHINE\\Software\\Policies\\SipIntercom\\Defaults\\Sip]", profile.BuildWindowsFiles().RegFile);
    }

    private sealed class FakeAdb
    {
        public List<IReadOnlyList<string>> Calls { get; } = new();
        public bool Owner { get; set; }
        public int UnauthorizedCount { get; set; }
        public string ConnectOutput { get; set; } = "connected to 10.0.5.20:5555";
        public string InstallOutput { get; set; } = "Performing Streamed Install\nSuccess";
        public string BroadcastOutput { get; set; } = "Broadcast completed: result=-1, data=\"OK: Einstellungen\"";

        public Task<AdbResult> Run(IReadOnlyList<string> args, CancellationToken ct)
        {
            Calls.Add(args);
            var text = string.Join(' ', args);
            AdbResult result = args[0] switch
            {
                "connect" => new(0, ConnectOutput),
                "disconnect" => new(0, "disconnected"),
                _ when text.EndsWith("get-state") => UnauthorizedCount-- > 0
                    ? new(1, "error: device unauthorized.")
                    : new(0, "device"),
                _ when text.Contains(" install ") => new(InstallOutput.Contains("Success") ? 0 : 1, InstallOutput),
                _ when text.Contains("dumpsys device_policy") => new(0, Owner
                    ? "Device Owner: \n  admin=ComponentInfo{io.github.jniklas2.sipintercom/io.github.jniklas2.sipintercom.AdminReceiver}"
                    : "Device Policy Manager"),
                _ when text.Contains("set-device-owner") => new(0, "Success: Device owner set"),
                _ when text.Contains("broadcast") => new(0, BroadcastOutput),
                _ when text.Contains("dumpsys package") => new(0, "Packages:\n    versionCode=303\n    versionName=0.3.3\n"),
                _ when text.Contains("logcat") => new(0, "12-15 15:00:00.000 I/SipIntercom: hallo"),
                _ => new(0, ""),
            };
            return Task.FromResult(result);
        }
    }
}
