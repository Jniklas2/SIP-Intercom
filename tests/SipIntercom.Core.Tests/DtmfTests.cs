using SipIntercom.Core;

namespace SipIntercom.Core.Tests;

public class DtmfTests
{
    [Fact]
    public void Parses_door_code()
    {
        Assert.Equal(new byte[] { 0, 11 }, Dtmf.Parse("0#"));
    }

    [Fact]
    public void Parses_all_tones()
    {
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 0, 10, 11, 12, 13, 14, 15 }, Dtmf.Parse("1234567890*#ABCD"));
        Assert.Equal(new byte[] { 12, 15 }, Dtmf.Parse("a d"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0x")]
    [InlineData("E")]
    public void Rejects_invalid(string code)
    {
        Assert.Throws<FormatException>(() => Dtmf.Parse(code));
    }

    [Fact]
    public void Builds_sip_info_body()
    {
        Assert.Equal("Signal=#\r\nDuration=160\r\n", Dtmf.BuildInfoBody(11, 160));
        Assert.Equal("Signal=0\r\nDuration=250\r\n", Dtmf.BuildInfoBody(0, 250));
    }
}
