using SipIntercom.Core.Updates;

namespace SipIntercom.Core.Tests;

public class UpdateCheckInfoTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 14, 30, 0, TimeSpan.FromHours(1));

    [Fact]
    public void Before_the_first_check()
    {
        var info = new UpdateCheckInfo();
        info.Planned(Now.AddMinutes(1));
        Assert.Equal("noch nicht geprüft, nächste Prüfung 14:31", info.Describe(Now));
    }

    [Fact]
    public void After_a_check_with_the_next_one_tomorrow()
    {
        var info = new UpdateCheckInfo();
        info.Checked(Now.AddHours(-1), UpdateCheckInfo.Summarize("Version 0.4.8 ist aktuell."));
        info.Planned(Now.AddHours(12));
        Assert.Equal("zuletzt geprüft 13:30 (aktuell), nächste Prüfung morgen 02:30", info.Describe(Now));
    }

    [Fact]
    public void Off_without_source()
    {
        var info = new UpdateCheckInfo();
        info.Off("keine Update-Quelle eingestellt");
        Assert.Equal("noch nicht geprüft, keine Update-Quelle eingestellt", info.Describe(Now));
    }

    [Theory]
    [InlineData("Update fehlgeschlagen: Zeitüberschreitung", "fehlgeschlagen")]
    [InlineData("Version 0.5.0 wurde geladen und wird installiert, sobald kein Gespräch läuft.", "neue Version geladen")]
    [InlineData("Die Prüfung läuft bereits.", "Die Prüfung läuft bereits")]
    public void Summaries(string sentence, string expected) => Assert.Equal(expected, UpdateCheckInfo.Summarize(sentence));
}
