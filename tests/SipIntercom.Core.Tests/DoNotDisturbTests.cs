using SipIntercom.Core;
using Xunit;

namespace SipIntercom.Core.Tests;

public sealed class DoNotDisturbTests
{
    // 2026-12-14 is a Monday.
    private static DateTime At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0);

    [Theory]
    [InlineData(14, 23, 0, true)]   // Mo night
    [InlineData(15, 5, 59, true)]   // Tue morning, from Monday's range
    [InlineData(15, 6, 30, false)]  // end is exclusive
    [InlineData(15, 12, 0, false)]
    [InlineData(19, 12, 0, true)]   // Saturday all day
    [InlineData(20, 23, 59, true)]  // Sunday
    [InlineData(19, 5, 0, true)]    // Saturday morning from Friday night
    [InlineData(14, 5, 0, false)]   // Monday morning: Sunday has no night range
    public void Schedule_covers_nights_and_weekends(int day, int hour, int minute, bool quiet)
    {
        var schedule = QuietSchedule.Parse("Mo-Fr 22:00-06:30; Sa-So 00:00-24:00");
        Assert.Equal(quiet, schedule.IsActive(At(day, hour, minute)));
    }

    [Theory]
    [InlineData("täglich 12:00-13:00")]
    [InlineData("12:00-13:00")]
    [InlineData("Mo,Mi,Fr 8:00-9:30")]
    [InlineData("Fr-Mo 20:00-07:00")]
    [InlineData("Montag-Freitag 22:00-06:00")]
    [InlineData("")]
    public void Valid_schedules(string text) => QuietSchedule.Parse(text);

    [Theory]
    [InlineData("Mo-Fr")]
    [InlineData("Xy 10:00-11:00")]
    [InlineData("Mo 25:00-26:00")]
    [InlineData("Mo 10:00-10:00")]
    public void Invalid_schedules_are_reported(string text)
    {
        var ex = Assert.Throws<ConfigException>(() => QuietSchedule.Parse(text));
        Assert.Contains(text.Split(' ')[0], ex.Message);
    }

    [Fact]
    public void Invalid_schedule_fails_the_config_check()
    {
        var config = new IntercomConfig();
        config.Sip.Server = "pbx";
        config.Sip.Username = "201";
        config.DoNotDisturb.Schedule = "nachts";
        Assert.Throws<ConfigException>(() => config.Validate());
    }

    [Fact]
    public void Manual_for_a_while_and_until_off()
    {
        var now = At(15, 10);
        var dnd = new DoNotDisturb(() => now);
        Assert.False(dnd.IsActive);

        dnd.EnableFor(TimeSpan.FromHours(1));
        Assert.Equal("Nicht stören bis 11:00", dnd.Describe());
        now = At(15, 11, 1);
        Assert.False(dnd.IsActive);

        dnd.EnableUntilOff();
        now = At(20, 11);
        Assert.Equal("Nicht stören an", dnd.Describe());
        dnd.Disable();
        Assert.Null(dnd.Describe());
    }

    [Fact]
    public void Switching_off_skips_the_current_quiet_time_only()
    {
        var now = At(14, 23);
        var dnd = new DoNotDisturb(() => now);
        dnd.Configure(new DoNotDisturbSettings { Schedule = "Mo-Fr 22:00-06:30" });
        Assert.Equal("Nicht stören bis morgen 06:30", dnd.Describe());

        dnd.Disable();
        Assert.False(dnd.IsActive);

        now = At(15, 22, 30); // next night
        Assert.True(dnd.IsActive);
    }

    [Fact]
    public void Switched_off_by_the_settings_it_never_applies()
    {
        var now = At(14, 23);
        var dnd = new DoNotDisturb(() => now);
        dnd.EnableUntilOff();
        dnd.Configure(new DoNotDisturbSettings { Enabled = false, Schedule = "täglich 00:00-24:00" });

        Assert.False(dnd.Allowed);
        Assert.False(dnd.IsActive);
        dnd.EnableFor(TimeSpan.FromHours(1));
        Assert.False(dnd.IsActive);
    }

    [Fact]
    public void Config_json_keeps_the_settings()
    {
        var config = new IntercomConfig();
        config.Sip.Server = "pbx";
        config.Sip.Username = "201";
        config.DoNotDisturb.Schedule = "Sa-So 00:00-24:00";
        config.DoNotDisturb.Mode = DoNotDisturbMode.Reject;
        config.DoNotDisturb.Enabled = false;

        var back = IntercomConfig.Parse(ConfigStore.ToJson(config));
        Assert.Equal("Sa-So 00:00-24:00", back.DoNotDisturb.Schedule);
        Assert.Equal(DoNotDisturbMode.Reject, back.DoNotDisturb.Mode);
        Assert.False(back.DoNotDisturb.Enabled);
    }
}
