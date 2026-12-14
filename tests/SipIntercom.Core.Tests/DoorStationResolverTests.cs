using SipIntercom.Core;

namespace SipIntercom.Core.Tests;

public class DoorStationResolverTests
{
    private static string Invite(params string[] headers) =>
        "INVITE sip:620@192.168.1.50:5060 SIP/2.0\r\n" +
        "Via: SIP/2.0/UDP 192.168.1.10:5060;branch=z9hG4bK1\r\n" +
        string.Join("", headers.Select(h => h + "\r\n")) +
        "Content-Type: application/sdp\r\n" +
        "\r\n" +
        "v=0\r\nFrom: \"Body\" <sip:999@x>\r\n";

    [Fact]
    public void Uses_from_display_name_sent_by_freepbx()
    {
        var caller = new DoorStationResolver().ResolveFromRawRequest(
            Invite("From: \"Haustür\" <sip:621@192.168.1.10>;tag=as1234", "To: <sip:620@192.168.1.10>"));

        Assert.Equal("Haustür", caller.Name);
        Assert.Equal("621", caller.Number);
        Assert.Equal("Haustür", caller.DisplayName);
    }

    [Fact]
    public void Prefers_p_asserted_identity_over_remote_party_id_and_from()
    {
        var caller = new DoorStationResolver().ResolveFromRawRequest(Invite(
            "From: \"621\" <sip:621@192.168.1.10>;tag=1",
            "Remote-Party-ID: \"Tor RPID\" <sip:622@192.168.1.10>;party=calling;privacy=off;screen=no",
            "P-Asserted-Identity: \"Gartentor\" <sip:622@192.168.1.10>"));

        Assert.Equal("Gartentor", caller.Name);
        Assert.Equal("622", caller.Number);
    }

    [Fact]
    public void Uses_remote_party_id_when_no_pai()
    {
        var caller = new DoorStationResolver().ResolveFromRawRequest(Invite(
            "From: <sip:623@192.168.1.10>;tag=1",
            "Remote-Party-ID: \"Hintereingang\" <sip:623@192.168.1.10>;party=calling"));

        Assert.Equal("Hintereingang", caller.Name);
    }

    [Fact]
    public void Falls_back_to_number_without_display_name()
    {
        var caller = new DoorStationResolver().ResolveFromRawRequest(Invite("From: <sip:624@192.168.1.10>;tag=1"));

        Assert.Null(caller.Name);
        Assert.Equal("624", caller.DisplayName);
    }

    [Fact]
    public void Unknown_caller_without_headers()
    {
        var caller = new DoorStationResolver().ResolveFromRawRequest("INVITE sip:620@x SIP/2.0\r\n\r\n");
        Assert.Equal("Unbekannte Sprechstelle", caller.DisplayName);
    }

    [Fact]
    public void Config_override_wins()
    {
        var resolver = new DoorStationResolver(new[] { new DoorStationSettings { SipUser = "621", Name = "Eingang Nord" } });
        var caller = resolver.ResolveFromRawRequest(Invite("From: \"Haustür\" <sip:621@192.168.1.10>;tag=1"));

        Assert.Equal("Eingang Nord", caller.Name);
        Assert.Equal("621", caller.Number);
    }

    [Fact]
    public void Handles_unquoted_display_name_compact_from_and_escapes()
    {
        var resolver = new DoorStationResolver();

        Assert.Equal("Haus Tür", resolver.ResolveFromRawRequest(Invite("f: Haus Tür <sip:621@pbx>;tag=1")).Name);
        Assert.Equal("Tür \"A\"", resolver.ResolveFromRawRequest(Invite("From: \"Tür \\\"A\\\"\" <sip:621@pbx>;tag=1")).Name);
    }

    [Fact]
    public void Takes_first_pai_entry()
    {
        var caller = new DoorStationResolver().ResolveFromRawRequest(Invite(
            "From: <sip:621@pbx>;tag=1",
            "P-Asserted-Identity: \"Tor, links\" <sip:625@pbx>, <tel:+4930123>"));

        Assert.Equal("Tor, links", caller.Name);
        Assert.Equal("625", caller.Number);
    }

    [Theory]
    [InlineData("sip:621@pbx", "621")]
    [InlineData("sips:621;user=phone@pbx", "621")]
    [InlineData("sip:621:secret@pbx", "621")]
    [InlineData("tel:+4930123;phone-context=x", "+4930123")]
    [InlineData("sip:pbx", null)]
    [InlineData("http://x", null)]
    public void Extracts_user_from_uri(string uri, string? expected)
    {
        Assert.Equal(expected, SipHeaderReader.ExtractUser(uri));
    }

    [Fact]
    public void Joins_folded_header_lines()
    {
        var headers = SipHeaderReader.ReadHeaders("INVITE sip:x SIP/2.0\r\nFrom: \"Haustür\"\r\n <sip:621@pbx>;tag=1\r\n\r\n");
        var from = Assert.Single(headers);
        Assert.Equal("\"Haustür\" <sip:621@pbx>;tag=1", from.Value);
    }
}
