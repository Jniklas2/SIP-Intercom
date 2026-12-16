using System.Globalization;

namespace SipIntercom.Core.Updates;

/// <summary>When the update source was last asked (and with what result) and when the next automatic check is due.</summary>
public sealed class UpdateCheckInfo
{
    private readonly object _lock = new();
    private DateTimeOffset? _lastCheck;
    private string? _lastResult;
    private DateTimeOffset? _nextCheck;
    private string? _off;

    public DateTimeOffset? LastCheck { get { lock (_lock) return _lastCheck; } }
    public string? LastResult { get { lock (_lock) return _lastResult; } }
    public DateTimeOffset? NextCheck { get { lock (_lock) return _nextCheck; } }

    /// <summary>A check finished; <paramref name="result"/> is a few words such as "aktuell".</summary>
    public void Checked(DateTimeOffset when, string result)
    {
        lock (_lock)
        {
            _lastCheck = when;
            _lastResult = result;
        }
    }

    /// <summary>The next automatic check (null = none planned).</summary>
    public void Planned(DateTimeOffset? next)
    {
        lock (_lock)
        {
            _nextCheck = next;
            _off = null;
        }
    }

    /// <summary>Automatic checks are off, e.g. "keine Update-Quelle eingestellt".</summary>
    public void Off(string reason)
    {
        lock (_lock)
        {
            _nextCheck = null;
            _off = reason;
        }
    }

    /// <summary>Short result for a sentence returned by a check.</summary>
    public static string Summarize(string sentence)
    {
        if (sentence.StartsWith("Update fehlgeschlagen", StringComparison.Ordinal)) return "fehlgeschlagen";
        if (sentence.Contains("ist aktuell", StringComparison.Ordinal)) return "aktuell";
        if (sentence.Contains("geladen", StringComparison.Ordinal)) return "neue Version geladen";
        return sentence.TrimEnd('.');
    }

    /// <summary>E.g. "zuletzt geprüft 14:05 (aktuell), nächste Prüfung 18:05".</summary>
    public string Describe(DateTimeOffset now)
    {
        lock (_lock)
        {
            var last = _lastCheck is { } l ? $"zuletzt geprüft {When(l, now)} ({_lastResult})" : "noch nicht geprüft";
            var next = _off ?? (_nextCheck is { } n ? $"nächste Prüfung {When(n, now)}" : "keine automatische Prüfung");
            return $"{last}, {next}";
        }
    }

    private static string When(DateTimeOffset time, DateTimeOffset now)
    {
        var local = time.ToOffset(now.Offset);
        var days = (local.Date - now.Date).Days;
        var clock = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        return days switch
        {
            0 => clock,
            1 => "morgen " + clock,
            -1 => "gestern " + clock,
            _ => local.ToString("dd.MM. HH:mm", CultureInfo.InvariantCulture),
        };
    }
}
