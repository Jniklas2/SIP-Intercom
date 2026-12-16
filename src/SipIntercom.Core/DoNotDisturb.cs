using System.Globalization;

namespace SipIntercom.Core;

/// <summary>What a call does while "Nicht stören" is on.</summary>
public enum DoNotDisturbMode
{
    /// <summary>The call screen appears as usual, only without ringtone.</summary>
    Silent,

    /// <summary>The call is rejected as busy, nothing is shown.</summary>
    Reject,
}

/// <summary>
/// Quiet times, e.g. <c>"Mo-Fr 22:00-06:30; Sa-So 00:00-24:00"</c>: entries separated by ';', each with days
/// (Mo Di Mi Do Fr Sa So, ranges with '-', lists with ',', or "täglich") and a time range. A range past midnight
/// (22:00-06:30) belongs to the day it starts on.
/// </summary>
public sealed class QuietSchedule
{
    private static readonly string[] DayNames = ["so", "mo", "di", "mi", "do", "fr", "sa"]; // DayOfWeek order

    private readonly List<Rule> _rules;

    private QuietSchedule(List<Rule> rules) => _rules = rules;

    public static QuietSchedule Empty { get; } = new([]);

    public bool IsEmpty => _rules.Count == 0;

    /// <summary>Reads the schedule; throws <see cref="ConfigException"/> with the faulty entry.</summary>
    public static QuietSchedule Parse(string? text)
    {
        var rules = new List<Rule>();
        foreach (var raw in (text ?? "").Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            rules.Add(ParseRule(raw));
        }
        return new QuietSchedule(rules);
    }

    public static bool TryParse(string? text, out QuietSchedule schedule, out string? error)
    {
        try
        {
            schedule = Parse(text);
            error = null;
            return true;
        }
        catch (ConfigException ex)
        {
            schedule = Empty;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>The end of the quiet time that contains <paramref name="local"/>, or null if it is not quiet.</summary>
    public DateTime? ActiveUntil(DateTime local)
    {
        DateTime? end = null;
        foreach (var rule in _rules)
        {
            // The rule may have started today or (past midnight) yesterday.
            foreach (var day in new[] { local.Date, local.Date.AddDays(-1) })
            {
                if (!rule.Days.Contains(day.DayOfWeek)) continue;
                var from = day + rule.Start;
                var to = day + rule.End + (rule.End <= rule.Start ? TimeSpan.FromDays(1) : TimeSpan.Zero);
                if (local >= from && local < to && (end == null || to > end)) end = to;
            }
        }
        return end;
    }

    public bool IsActive(DateTime local) => ActiveUntil(local) != null;

    private static Rule ParseRule(string text)
    {
        var parts = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string daysText = parts.Length == 2 ? parts[0] : "täglich";
        string timeText = parts.Length == 2 ? parts[1] : parts[0];

        var days = ParseDays(daysText) ?? throw Error(text);
        var times = timeText.Split('-', StringSplitOptions.TrimEntries);
        if (times.Length != 2 || !TryTime(times[0], out var start) || !TryTime(times[1], out var end) || start == end)
        {
            throw Error(text);
        }
        return new Rule(days, start, end);
    }

    private static HashSet<DayOfWeek>? ParseDays(string text)
    {
        var lower = text.ToLowerInvariant();
        if (lower is "täglich" or "taeglich" or "mo-so" or "*") return [.. Enum.GetValues<DayOfWeek>()];

        var days = new HashSet<DayOfWeek>();
        foreach (var item in lower.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var range = item.Split('-', StringSplitOptions.TrimEntries);
            int first = Array.IndexOf(DayNames, Short(range[0]));
            int last = range.Length == 2 ? Array.IndexOf(DayNames, Short(range[1])) : first;
            if (range.Length > 2 || first < 0 || last < 0) return null;
            // Walk in week order Monday..Sunday, wrapping (e.g. Fr-Mo).
            for (int d = first; ; d = (d + 1) % 7)
            {
                days.Add((DayOfWeek)d);
                if (d == last) break;
            }
        }
        return days.Count == 0 ? null : days;
    }

    private static string Short(string day) => day.Length >= 2 ? day[..2] : day;

    private static bool TryTime(string text, out TimeSpan time)
    {
        if (text == "24:00")
        {
            time = TimeSpan.FromDays(1);
            return true;
        }
        return TimeSpan.TryParseExact(text, ["h\\:mm", "hh\\:mm"], CultureInfo.InvariantCulture, out time) && time < TimeSpan.FromDays(1);
    }

    private static ConfigException Error(string entry) =>
        new($"Nicht-stören-Zeitplan: „{entry}“ verstehe ich nicht. Beispiel: „Mo-Fr 22:00-06:30; Sa-So 00:00-24:00“.");

    private sealed record Rule(HashSet<DayOfWeek> Days, TimeSpan Start, TimeSpan End);
}

/// <summary>
/// "Nicht stören": switched on by hand for a while or until switched off (an app restart also ends it), or by the
/// schedule from the settings. Thread-safe; shared by the phone (to reject calls) and the screen (no ringtone).
/// </summary>
public sealed class DoNotDisturb
{
    private readonly object _lock = new();
    private readonly Func<DateTime> _now;
    private QuietSchedule _schedule = QuietSchedule.Empty;
    private DateTime? _manualUntil;          // DateTime.MaxValue = until switched off
    private DateTime? _scheduleSkippedUntil; // switched off by hand during a scheduled quiet time

    public DoNotDisturb(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.Now);

    /// <summary>Raised when it was switched on or off by hand or the settings changed.</summary>
    public event Action? Changed;

    public DoNotDisturbMode Mode { get; private set; } = DoNotDisturbMode.Silent;

    /// <summary>False if the settings switched the feature off: never active, nothing to show.</summary>
    public bool Allowed { get; private set; } = true;

    /// <summary>Applies the settings (schedule and behaviour); keeps a manual state.</summary>
    public void Configure(DoNotDisturbSettings settings)
    {
        var schedule = QuietSchedule.TryParse(settings.Schedule, out var parsed, out _) ? parsed : QuietSchedule.Empty;
        lock (_lock)
        {
            Allowed = settings.Enabled;
            _schedule = settings.Enabled ? schedule : QuietSchedule.Empty;
            Mode = settings.Mode;
            if (!settings.Enabled)
            {
                _manualUntil = null;
                _scheduleSkippedUntil = null;
            }
        }
        Changed?.Invoke();
    }

    public bool HasSchedule
    {
        get { lock (_lock) return !_schedule.IsEmpty; }
    }

    /// <summary>On for the given time.</summary>
    public void EnableFor(TimeSpan duration) => SetManual(_now() + duration);

    /// <summary>On until switched off or the app restarts.</summary>
    public void EnableUntilOff() => SetManual(DateTime.MaxValue);

    /// <summary>Off now; during a scheduled quiet time until its end.</summary>
    public void Disable()
    {
        lock (_lock)
        {
            var now = _now();
            _manualUntil = null;
            _scheduleSkippedUntil = _schedule.ActiveUntil(now);
        }
        Changed?.Invoke();
    }

    public bool IsActive => Until != null;

    /// <summary>When it ends (DateTime.MaxValue = until switched off), or null if it is off.</summary>
    public DateTime? Until
    {
        get
        {
            lock (_lock)
            {
                var now = _now();
                DateTime? manual = _manualUntil > now ? _manualUntil : null;
                var scheduled = _schedule.ActiveUntil(now);
                if (scheduled != null && _scheduleSkippedUntil is { } skipped && skipped >= scheduled && now < skipped) scheduled = null;
                if (manual == null) return scheduled;
                if (scheduled == null) return manual;
                return manual > scheduled ? manual : scheduled;
            }
        }
    }

    /// <summary>Text for the screen, e.g. "Nicht stören bis 14:30", or null if it is off.</summary>
    public string? Describe()
    {
        var until = Until;
        if (until == null) return null;
        if (until == DateTime.MaxValue) return "Nicht stören an";
        var now = _now();
        var time = until.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
        return until.Value.Date == now.Date ? $"Nicht stören bis {time}"
             : until.Value.Date == now.Date.AddDays(1) ? $"Nicht stören bis morgen {time}"
             : $"Nicht stören bis {until.Value.ToString("dd.MM. HH:mm", CultureInfo.InvariantCulture)}";
    }

    private void SetManual(DateTime until)
    {
        lock (_lock)
        {
            if (!Allowed) return;
            _manualUntil = until;
            _scheduleSkippedUntil = null;
        }
        Changed?.Invoke();
    }
}
