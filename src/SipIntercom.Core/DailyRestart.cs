using System.Globalization;

namespace SipIntercom.Core;

/// <summary>
/// Time of the tablets' daily restart ("HH:mm", local time). Keeps a tablet that runs for months fresh: memory,
/// Wi-Fi and the audio stack start clean every night.
/// </summary>
public static class DailyRestart
{
    /// <summary>Value of the setting that switches the restart off.</summary>
    public const string Off = "off";

    /// <summary>
    /// "HH:mm" or "H:mm" (e.g. "00:00", "3:30") → the time; empty or "off" → off (null). Returns false for anything
    /// else.
    /// </summary>
    public static bool TryParse(string? text, out TimeOnly? time)
    {
        time = null;
        var value = text?.Trim() ?? "";
        if (value.Length == 0 || value.Equals(Off, StringComparison.OrdinalIgnoreCase)) return true;
        if (TimeOnly.TryParseExact(value, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            time = parsed;
            return true;
        }
        return false;
    }

    /// <summary>The next moment after <paramref name="now"/> (local time) at <paramref name="at"/>.</summary>
    public static DateTime Next(DateTime now, TimeOnly at)
    {
        var today = now.Date + at.ToTimeSpan();
        return today > now ? today : today.AddDays(1);
    }
}
