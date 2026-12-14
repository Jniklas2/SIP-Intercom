namespace SipIntercom.Core;

/// <summary>
/// Helpers for DTMF tones: mapping to RTP event codes (RFC 4733) and SIP INFO bodies.
/// </summary>
public static class Dtmf
{
    /// <summary>
    /// Parses a DTMF sequence such as "0#" into RTP event codes.
    /// Whitespace is ignored.
    /// </summary>
    public static bool TryParse(string sequence, out IReadOnlyList<byte> codes, out char invalid)
    {
        var result = new List<byte>();
        invalid = '\0';

        foreach (var c in sequence)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            if (!TryGetEventCode(c, out var code))
            {
                invalid = c;
                codes = Array.Empty<byte>();
                return false;
            }

            result.Add(code);
        }

        codes = result;
        return result.Count > 0;
    }

    public static IReadOnlyList<byte> Parse(string sequence)
    {
        if (!TryParse(sequence, out var codes, out var invalid))
        {
            throw new FormatException(invalid == '\0'
                ? "Leere DTMF-Folge."
                : $"Ungültiges DTMF-Zeichen '{invalid}'.");
        }

        return codes;
    }

    public static bool TryGetEventCode(char c, out byte code)
    {
        switch (char.ToUpperInvariant(c))
        {
            case >= '0' and <= '9':
                code = (byte)(c - '0');
                return true;
            case '*':
                code = 10;
                return true;
            case '#':
                code = 11;
                return true;
            case >= 'A' and <= 'D':
                code = (byte)(12 + char.ToUpperInvariant(c) - 'A');
                return true;
            default:
                code = 0;
                return false;
        }
    }

    public static char ToChar(byte code) => code switch
    {
        <= 9 => (char)('0' + code),
        10 => '*',
        11 => '#',
        >= 12 and <= 15 => (char)('A' + code - 12),
        _ => throw new ArgumentOutOfRangeException(nameof(code)),
    };

    public const string InfoContentType = "application/dtmf-relay";

    /// <summary>
    /// Body of a SIP INFO request carrying one tone (application/dtmf-relay, as used by Asterisk).
    /// </summary>
    public static string BuildInfoBody(byte code, int durationMs) =>
        $"Signal={ToChar(code)}\r\nDuration={durationMs}\r\n";
}
