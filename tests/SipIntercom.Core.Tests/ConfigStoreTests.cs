using SipIntercom.Core;

namespace SipIntercom.Core.Tests;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sipintercom-tests-" + Guid.NewGuid().ToString("N"));

    public ConfigStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static IntercomConfig Sample() => new()
    {
        Sip = { Server = "pbx.local", Port = 5070, Transport = SipTransportKind.Tcp, Username = "620", Password = "ge\"heim\\ä", LocalPort = 0, KeepAliveSeconds = 15 },
        DoorStations = { new DoorStationSettings { SipUser = "621", Name = "Haustür" }, new DoorStationSettings { SipUser = "622", Name = "Garage" } },
        Door = { DtmfCode = "*9#", DtmfMode = DtmfMode.Info },
        Audio = { InputDevice = "USB" },
        Ui = { StartMinimized = true, TopmostDuringCall = false },
        Logging = { Verbose = true },
    };

    [Fact]
    public void Written_config_reads_back_identically()
    {
        var path = Path.Combine(_dir, "sub", "appsettings.json");
        ConfigStore.Save(Sample(), path);

        var text = File.ReadAllText(path);
        Assert.Contains("// IP oder Hostname der FreePBX", text);
        Assert.Contains("Haustür", text); // umlauts stay readable

        var c = IntercomConfig.Load(path);
        Assert.Equal("pbx.local", c.Sip.Server);
        Assert.Equal(5070, c.Sip.Port);
        Assert.Equal(SipTransportKind.Tcp, c.Sip.Transport);
        Assert.Equal("ge\"heim\\ä", c.Sip.Password);
        Assert.Equal(0, c.Sip.LocalPort);
        Assert.Equal(15, c.Sip.KeepAliveSeconds);
        Assert.Equal(new[] { "621:Haustür", "622:Garage" }, c.DoorStations.Select(d => $"{d.SipUser}:{d.Name}"));
        Assert.Equal("*9#", c.Door.DtmfCode);
        Assert.Equal(DtmfMode.Info, c.Door.DtmfMode);
        Assert.Equal("USB", c.Audio.InputDevice);
        Assert.True(c.Ui.StartMinimized);
        Assert.False(c.Ui.TopmostDuringCall);
        Assert.True(c.Logging.Verbose);
        Assert.False(ConfigStore.NeedsSetup(c));
    }

    [Fact]
    public void Default_config_needs_setup_and_is_written_without_errors()
    {
        var config = new IntercomConfig();
        Assert.True(ConfigStore.NeedsSetup(config));

        var reread = IntercomConfig.Parse(ConfigStore.ToJson(config), validate: false);
        Assert.Empty(reread.DoorStations);
        Assert.Equal("0#", reread.Door.DtmfCode);
    }

    [Fact]
    public void Old_sample_file_without_password_needs_setup()
    {
        var config = IntercomConfig.Parse("""{ "Sip": { "Server": "192.168.1.10", "Username": "620", "Password": "" } }""");
        Assert.True(ConfigStore.NeedsSetup(config));

        config.Sip.Password = "secret";
        Assert.False(ConfigStore.NeedsSetup(config));
    }

    [Fact]
    public void Migrates_legacy_file_once()
    {
        var legacyDir = Path.Combine(_dir, "program");
        Directory.CreateDirectory(legacyDir);
        File.WriteAllText(Path.Combine(legacyDir, "appsettings.json"), "{ \"old\": true }");
        var target = Path.Combine(_dir, "appdata", "appsettings.json");

        Assert.True(ConfigStore.MigrateLegacy(legacyDir, target));
        Assert.Equal("{ \"old\": true }", File.ReadAllText(target));

        File.WriteAllText(Path.Combine(legacyDir, "appsettings.json"), "{ \"newer\": true }");
        Assert.False(ConfigStore.MigrateLegacy(legacyDir, target));
        Assert.Equal("{ \"old\": true }", File.ReadAllText(target));
    }
}
