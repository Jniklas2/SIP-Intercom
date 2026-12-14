using SipIntercom.Core;

namespace SipIntercom.Core.Tests;

public class ConfigTests
{
    private const string ValidJson = """
        {
          // Kommentare sind erlaubt
          "Sip": { "Server": "192.168.1.10", "Username": "620", "Password": "geheim", "Transport": "tcp" },
          "DoorStations": [ { "SipUser": "621", "Name": "Haustür" } ],
          "Door": { "DtmfCode": "0#", "DtmfMode": "info" },
        }
        """;

    [Fact]
    public void Parses_valid_config_with_comments_and_trailing_commas()
    {
        var config = IntercomConfig.Parse(ValidJson);

        Assert.Equal("192.168.1.10", config.Sip.Server);
        Assert.Equal(5060, config.Sip.Port);
        Assert.Equal(SipTransportKind.Tcp, config.Sip.Transport);
        Assert.Equal("620", config.Sip.EffectiveAuthUsername);
        Assert.Equal(DtmfMode.Info, config.Door.DtmfMode);
        Assert.Single(config.DoorStations);
    }

    [Fact]
    public void Defaults_to_rfc2833_and_0_hash()
    {
        var config = IntercomConfig.Parse("""{ "Sip": { "Server": "pbx", "Username": "620" } }""");

        Assert.Equal("0#", config.Door.DtmfCode);
        Assert.Equal(DtmfMode.Rfc2833, config.Door.DtmfMode);
        Assert.Empty(config.DoorStations);
    }

    [Fact]
    public void AuthUsername_overrides_username_for_auth()
    {
        var config = IntercomConfig.Parse("""{ "Sip": { "Server": "pbx", "Username": "620", "AuthUsername": "auth620" } }""");
        Assert.Equal("auth620", config.Sip.EffectiveAuthUsername);
    }

    [Theory]
    [InlineData("""{ "Sip": { "Username": "620" } }""", "Sip.Server")]
    [InlineData("""{ "Sip": { "Server": "pbx" } }""", "Sip.Username")]
    [InlineData("""{ "Sip": { "Server": "pbx", "Username": "620" }, "Door": { "DtmfCode": "0x" } }""", "DtmfCode")]
    public void Rejects_invalid_config(string json, string expectedInMessage)
    {
        var ex = Assert.Throws<ConfigException>(() => IntercomConfig.Parse(json));
        Assert.Contains(expectedInMessage, ex.Message);
    }

    [Fact]
    public void Shipped_appsettings_is_valid()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        var config = IntercomConfig.Load(path);
        Assert.Equal("0#", config.Door.DtmfCode);
    }
}
