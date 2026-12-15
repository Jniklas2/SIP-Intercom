using System.Globalization;

namespace SipIntercom.Core.Updates;

/// <summary>
/// Version in the form used by the release workflow: <c>1.2.3</c> or <c>1.2.3-beta.1</c> (semantic versioning).
/// Build metadata after <c>+</c> (as in the informational version of the exe) is ignored.
/// </summary>
public sealed class AppVersion : IComparable<AppVersion>
{
    private readonly int[] _numbers;
    private readonly string[] _preRelease;

    private AppVersion(int[] numbers, string[] preRelease, string text)
    {
        _numbers = numbers;
        _preRelease = preRelease;
        Text = text;
    }

    /// <summary>The version without build metadata, e.g. <c>1.2.3-beta.1</c>.</summary>
    public string Text { get; }

    public bool IsPreRelease => _preRelease.Length > 0;

    public override string ToString() => Text;

    public static AppVersion Parse(string text) =>
        TryParse(text, out var version) ? version : throw new FormatException($"Ungültige Version '{text}'.");

    public static bool TryParse(string? text, out AppVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var value = text.Trim().TrimStart('v', 'V');
        int plus = value.IndexOf('+');
        if (plus >= 0) value = value[..plus];

        int dash = value.IndexOf('-');
        var core = dash >= 0 ? value[..dash] : value;
        var pre = dash >= 0 ? value[(dash + 1)..] : "";

        var parts = core.Split('.');
        if (parts.Length is < 1 or > 4) return false;
        var numbers = new int[3];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int n)) return false;
            if (i < 3) numbers[i] = n;
            else if (n != 0) return false; // 4th part (assembly versions) must be 0
        }

        if (dash >= 0 && pre.Length == 0) return false;
        var preParts = pre.Length == 0 ? Array.Empty<string>() : pre.Split('.');
        if (preParts.Any(p => p.Length == 0)) return false;

        var normalized = string.Join('.', numbers) + (pre.Length > 0 ? "-" + pre : "");
        version = new AppVersion(numbers, preParts, normalized);
        return true;
    }

    public int CompareTo(AppVersion? other)
    {
        if (other is null) return 1;
        for (int i = 0; i < 3; i++)
        {
            int c = _numbers[i].CompareTo(other._numbers[i]);
            if (c != 0) return c;
        }

        // A release is newer than any pre-release of the same version.
        if (_preRelease.Length == 0 || other._preRelease.Length == 0)
        {
            if (_preRelease.Length == other._preRelease.Length) return 0;
            return _preRelease.Length == 0 ? 1 : -1;
        }

        for (int i = 0; i < Math.Min(_preRelease.Length, other._preRelease.Length); i++)
        {
            var a = _preRelease[i];
            var b = other._preRelease[i];
            bool aNum = int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out int an);
            bool bNum = int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out int bn);
            int c = (aNum, bNum) switch
            {
                (true, true) => an.CompareTo(bn),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(a, b),
            };
            if (c != 0) return Math.Sign(c);
        }
        return _preRelease.Length.CompareTo(other._preRelease.Length);
    }

    public static bool operator >(AppVersion a, AppVersion b) => a.CompareTo(b) > 0;
    public static bool operator <(AppVersion a, AppVersion b) => a.CompareTo(b) < 0;
}
