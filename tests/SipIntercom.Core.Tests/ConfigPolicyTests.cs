using SipIntercom.Core;

namespace SipIntercom.Core.Tests;

public sealed class ConfigPolicyTests
{
    private const string PolicyJson = """
        {
          // Kommentare sind erlaubt
          "Enforced": {
            "Sip": { "Server": "pbx.firma.local", "Port": 5070 },
            "Door": { "DtmfCode": "*9#" },
            "Autostart": true
          },
          "Defaults": {
            "Sip": { "Server": "ignored-default", "Transport": "tcp" },
            "Ui": { "StartMinimized": true },
            "Autostart": false
          },
          "AllowSettings": false,
        }
        """;

    private const string UserJson = """
        { "Sip": { "Server": "own.server", "Port": 5060, "Username": "620", "Password": "pw" }, "Door": { "DtmfCode": "0#" } }
        """;

    [Fact]
    public void Enforced_wins_over_user_and_defaults_fill_gaps()
    {
        var policy = ConfigPolicy.Parse(PolicyJson);
        var c = policy.Apply(UserJson);

        Assert.Equal("pbx.firma.local", c.Sip.Server);
        Assert.Equal(5070, c.Sip.Port);
        Assert.Equal("*9#", c.Door.DtmfCode);
        Assert.Equal("620", c.Sip.Username);           // user value
        Assert.Equal(SipTransportKind.Tcp, c.Sip.Transport); // default, not in user file
        Assert.True(c.Ui.StartMinimized);
        Assert.False(policy.SettingsAllowed);
        Assert.True(policy.EnforcedAutostart);
        Assert.False(policy.DefaultAutostart);
    }

    [Fact]
    public void Defaults_and_enforced_values_apply_without_user_file()
    {
        var c = ConfigPolicy.Parse(PolicyJson).Apply((string?)null);
        Assert.Equal("pbx.firma.local", c.Sip.Server);
        Assert.Equal(SipTransportKind.Tcp, c.Sip.Transport);
        Assert.True(ConfigStore.NeedsSetup(c)); // user and password still missing
    }

    [Fact]
    public void Paths_are_case_insensitive()
    {
        var policy = ConfigPolicy.Parse("""{ "enforced": { "sip": { "server": "x" }, "doorStations": [] } }""");
        Assert.True(policy.IsEnforced("Sip.Server"));
        Assert.True(policy.IsEnforced("DoorStations"));
        Assert.False(policy.IsEnforced("Sip.Port"));
        Assert.Equal("x", policy.Apply("""{ "Sip": { "Server": "y" } }""").Sip.Server);
    }

    [Fact]
    public void Saving_keeps_the_users_own_value_for_enforced_settings()
    {
        var policy = ConfigPolicy.Parse(PolicyJson);
        var previousUser = IntercomConfig.Parse(UserJson, validate: false);
        var edited = policy.Apply(UserJson);
        edited.Sip.Username = "621";

        var toSave = policy.WithoutEnforced(edited, previousUser);

        Assert.Equal("own.server", toSave.Sip.Server);
        Assert.Equal(5060, toSave.Sip.Port);
        Assert.Equal("0#", toSave.Door.DtmfCode);
        Assert.Equal("621", toSave.Sip.Username);

        // Read back with the policy: enforced values win again.
        var reloaded = policy.Apply(ConfigStore.ToJson(toSave));
        Assert.Equal("pbx.firma.local", reloaded.Sip.Server);
        Assert.Equal("621", reloaded.Sip.Username);
    }

    [Fact]
    public void Enforced_list_replaces_user_list()
    {
        var policy = ConfigPolicy.Parse("""{ "Enforced": { "DoorStations": [ { "SipUser": "621", "Name": "Haustür" } ] } }""");
        var c = policy.Apply("""{ "DoorStations": [ { "SipUser": "1", "Name": "a" }, { "SipUser": "2", "Name": "b" } ] }""");
        Assert.Equal(new[] { "621:Haustür" }, c.DoorStations.Select(d => $"{d.SipUser}:{d.Name}"));
    }

    [Theory]
    [InlineData("""{ "Enforced": { "Sip": { "Port": "abc" } } }""", "Enforced")]
    [InlineData("""{ "Defaults": { "Door": { "DtmfMode": "telepathie" } } }""", "Defaults")]
    [InlineData("""{ "Enforced": { "Autostart": "ja" } }""", "Autostart")]
    [InlineData("""{ "Enforced": [] }""", "Objekt")]
    [InlineData("""{ nicht json""", "JSON")]
    public void Invalid_policy_gives_a_clear_error(string json, string expected)
    {
        var ex = Assert.Throws<ConfigException>(() => ConfigPolicy.Parse(json, "policy.json"));
        Assert.Contains("Admin-Vorgaben", ex.Message);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Missing_file_is_an_empty_policy()
    {
        var policy = ConfigPolicy.LoadFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "policy.json"));
        Assert.True(policy.IsEmpty);
        Assert.True(policy.SettingsAllowed);
        Assert.Equal("a", policy.Apply("""{ "Sip": { "Server": "a" } }""").Sip.Server);
    }

    [Fact]
    public void Registry_values_are_converted_to_the_setting_types()
    {
        var root = new FakeKey
        {
            Values = { ["AllowSettings"] = 0 },
            SubKeys =
            {
                ["Enforced"] = new FakeKey
                {
                    Values =
                    {
                        ["Autostart"] = 1,
                        ["DoorStations"] = new[] { "621=Haustür", "622 = Garage" },
                    },
                    SubKeys =
                    {
                        ["Sip"] = new FakeKey { Values = { ["Server"] = "reg.pbx", ["Port"] = 5080, ["Transport"] = "tcp", ["LocalPort"] = "0" } },
                        ["Ui"] = new FakeKey { Values = { ["TopmostDuringCall"] = 0, ["StartMinimized"] = "true" } },
                    },
                },
                ["Defaults"] = new FakeKey
                {
                    SubKeys = { ["Door"] = new FakeKey { Values = { ["DtmfCode"] = "1#", ["DtmfMode"] = "info" } } },
                },
            },
        };

        var policy = ConfigPolicy.FromRegistry(root, @"HKLM\Software\Policies\SipIntercom");
        var c = policy.Apply((string?)null);

        Assert.False(policy.SettingsAllowed);
        Assert.True(policy.EnforcedAutostart);
        Assert.Equal("reg.pbx", c.Sip.Server);
        Assert.Equal(5080, c.Sip.Port);
        Assert.Equal(SipTransportKind.Tcp, c.Sip.Transport);
        Assert.Equal(0, c.Sip.LocalPort);
        Assert.False(c.Ui.TopmostDuringCall);
        Assert.True(c.Ui.StartMinimized);
        Assert.Equal(new[] { "621:Haustür", "622:Garage" }, c.DoorStations.Select(d => $"{d.SipUser}:{d.Name}"));
        Assert.Equal("1#", c.Door.DtmfCode);
        Assert.Equal(DtmfMode.Info, c.Door.DtmfMode);
        Assert.False(policy.IsEnforced("Door.DtmfCode"));
        Assert.Equal(new[] { @"HKLM\Software\Policies\SipIntercom" }, policy.Sources);
    }

    [Fact]
    public void Registry_with_wrong_type_gives_a_clear_error()
    {
        var root = new FakeKey
        {
            SubKeys = { ["Enforced"] = new FakeKey { SubKeys = { ["Sip"] = new FakeKey { Values = { ["Port"] = "fünf" } } } } },
        };
        var ex = Assert.Throws<ConfigException>(() => ConfigPolicy.FromRegistry(root, "HKLM"));
        Assert.Contains(@"HKLM\Enforced\Sip\Port", ex.Message);
    }

    [Fact]
    public void Later_sources_win()
    {
        var file = ConfigPolicy.Parse("""{ "Enforced": { "Sip": { "Server": "file", "Port": 1 } }, "AllowSettings": false }""");
        var hklm = ConfigPolicy.FromRegistry(new FakeKey
        {
            Values = { ["AllowSettings"] = 1 },
            SubKeys = { ["Enforced"] = new FakeKey { SubKeys = { ["Sip"] = new FakeKey { Values = { ["Server"] = "registry" } } } } },
        }, "HKLM");

        var combined = ConfigPolicy.Combine(file, ConfigPolicy.Empty, hklm);
        var c = combined.Apply((string?)null);

        Assert.Equal("registry", c.Sip.Server);
        Assert.Equal(1, c.Sip.Port);
        Assert.True(combined.SettingsAllowed);
        Assert.Equal(new[] { "policy.json", "HKLM" }, combined.Sources);
    }

    [Fact]
    public void Update_source_can_be_enforced_by_file_and_registry()
    {
        var file = ConfigPolicy.Parse("""{ "Enforced": { "Update": { "Source": "\\\\srv\\upd" } } }""");
        Assert.Equal(@"\\srv\upd", file.Apply("""{ "Update": { "Source": "" } }""").Update.Source);
        Assert.True(file.IsEnforced("Update.Source"));

        var reg = ConfigPolicy.FromRegistry(new FakeKey
        {
            SubKeys = { ["Enforced"] = new FakeKey { SubKeys = { ["Update"] = new FakeKey { Values = { ["Source"] = "http://intranet/sip/", ["CheckIntervalHours"] = 6 } } } } },
        }, "HKLM");
        var c = reg.Apply((string?)null);
        Assert.Equal("http://intranet/sip/", c.Update.Source);
        Assert.Equal(6, c.Update.CheckIntervalHours);
    }

    [Fact]
    public void Build_enforces_only_the_locked_values()
    {
        var config = new IntercomConfig();
        config.Sip.Server = "pbx.local";
        config.Sip.Port = 5070;
        config.Sip.Username = "201";
        config.Door.DtmfCode = "*9#";
        config.DoorStations.Add(new DoorStationSettings { SipUser = "100", Name = "Haustür" });

        var json = ConfigPolicy.Build(config, new[] { "Sip.Server", "Sip.Port", "DoorStations", "Sip.Missing" }, autostart: true, allowSettings: false);
        var policy = ConfigPolicy.Parse(json);

        Assert.False(policy.SettingsAllowed);
        Assert.Equal(true, policy.EnforcedAutostart);
        Assert.True(policy.IsEnforced("Sip.Server"));
        Assert.False(policy.IsEnforced("Sip.Username"));
        Assert.False(policy.IsEnforced("Door.DtmfCode"));

        var c = policy.Apply("""{ "Sip": { "Server": "other", "Username": "202" } }""");
        Assert.Equal("pbx.local", c.Sip.Server);
        Assert.Equal(5070, c.Sip.Port);
        Assert.Equal("202", c.Sip.Username);
        Assert.Equal("Haustür", Assert.Single(c.DoorStations).Name);
    }

    private sealed class FakeKey : IPolicyKey
    {
        public Dictionary<string, object> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, FakeKey> SubKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<string> GetValueNames() => Values.Keys;
        public object? GetValue(string name) => Values.GetValueOrDefault(name);
        public IEnumerable<string> GetSubKeyNames() => SubKeys.Keys;
        public IPolicyKey? OpenSubKey(string name) => SubKeys.GetValueOrDefault(name);
        public void Dispose() { }
    }
}
