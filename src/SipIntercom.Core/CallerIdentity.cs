using System.Text;

namespace SipIntercom.Core;

/// <summary>
/// Who is calling: the door station name sent by the PBX and its number / SIP user.
/// </summary>
public sealed record CallerInfo(string? Name, string? Number)
{
    /// <summary>The text shown in the UI.</summary>
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(Name) ? Name! :
        !string.IsNullOrWhiteSpace(Number) ? Number! :
        "Unbekannte Sprechstelle";
}

/// <summary>
/// A parsed SIP name-addr / addr-spec such as <c>"Haustür" &lt;sip:621@pbx&gt;;tag=1</c>.
/// </summary>
public sealed record NameAddress(string? DisplayName, string? User, string? Uri);

/// <summary>
/// Works out the name of the calling door station from the headers of an INVITE.
/// FreePBX (Asterisk) sends the CallerID name of the door station's extension as display name
/// in P-Asserted-Identity, Remote-Party-ID and/or From.
/// </summary>
public sealed class DoorStationResolver
{
    private readonly Dictionary<string, string> _overrides;

    public DoorStationResolver(IEnumerable<DoorStationSettings>? overrides = null)
    {
        _overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var station in overrides ?? Enumerable.Empty<DoorStationSettings>())
        {
            if (!string.IsNullOrWhiteSpace(station.SipUser) && !string.IsNullOrWhiteSpace(station.Name))
            {
                _overrides[station.SipUser.Trim()] = station.Name.Trim();
            }
        }
    }

    /// <summary>Resolves the caller from a raw SIP request (as text).</summary>
    public CallerInfo ResolveFromRawRequest(string rawRequest) =>
        Resolve(SipHeaderReader.ReadHeaders(rawRequest));

    /// <summary>Resolves the caller from header name/value pairs.</summary>
    public CallerInfo Resolve(IEnumerable<KeyValuePair<string, string>> headers)
    {
        NameAddress? pai = null, rpid = null, from = null;

        foreach (var (rawName, value) in headers)
        {
            var header = rawName.Trim();
            if (pai is null && header.Equals("P-Asserted-Identity", StringComparison.OrdinalIgnoreCase))
            {
                pai = SipHeaderReader.ParseNameAddress(SipHeaderReader.FirstListElement(value));
            }
            else if (rpid is null && header.Equals("Remote-Party-ID", StringComparison.OrdinalIgnoreCase))
            {
                rpid = SipHeaderReader.ParseNameAddress(SipHeaderReader.FirstListElement(value));
            }
            else if (from is null && (header.Equals("From", StringComparison.OrdinalIgnoreCase) || header.Equals("f", StringComparison.OrdinalIgnoreCase)))
            {
                from = SipHeaderReader.ParseNameAddress(value);
            }
        }

        var candidates = new[] { pai, rpid, from };

        string? number = candidates.Select(c => c?.User).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));
        string? name = candidates.Select(c => c?.DisplayName).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));

        foreach (var user in candidates.Select(c => c?.User).Where(u => !string.IsNullOrWhiteSpace(u)))
        {
            if (_overrides.TryGetValue(user!, out var overrideName))
            {
                return new CallerInfo(overrideName, number);
            }
        }

        return new CallerInfo(name, number);
    }
}

/// <summary>
/// Minimal, tolerant parsing of SIP header lines and name-addr values.
/// </summary>
public static class SipHeaderReader
{
    /// <summary>
    /// Returns the header lines of a raw SIP message (start line and body are skipped,
    /// folded lines are joined).
    /// </summary>
    public static List<KeyValuePair<string, string>> ReadHeaders(string rawMessage)
    {
        var result = new List<KeyValuePair<string, string>>();
        if (string.IsNullOrEmpty(rawMessage))
        {
            return result;
        }

        var lines = rawMessage.Replace("\r\n", "\n").Split('\n');
        string? currentName = null;
        var currentValue = new StringBuilder();

        void Flush()
        {
            if (currentName != null)
            {
                result.Add(new KeyValuePair<string, string>(currentName, currentValue.ToString().Trim()));
            }
            currentName = null;
            currentValue.Clear();
        }

        // Line 0 is the request line.
        for (int i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
            {
                break; // End of headers.
            }

            if ((line[0] == ' ' || line[0] == '\t') && currentName != null)
            {
                currentValue.Append(' ').Append(line.Trim());
                continue;
            }

            Flush();
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            currentName = line[..colon].Trim();
            currentValue.Append(line[(colon + 1)..]);
        }

        Flush();
        return result;
    }

    /// <summary>
    /// Returns the first element of a comma separated header value, ignoring commas inside quotes and angle brackets.
    /// </summary>
    public static string FirstListElement(string value)
    {
        bool inQuotes = false;
        int angle = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (inQuotes)
            {
                if (c == '\\') { i++; continue; }
                if (c == '"') inQuotes = false;
                continue;
            }

            switch (c)
            {
                case '"': inQuotes = true; break;
                case '<': angle++; break;
                case '>': if (angle > 0) angle--; break;
                case ',' when angle == 0: return value[..i].Trim();
            }
        }

        return value.Trim();
    }

    /// <summary>
    /// Parses <c>"Display" &lt;sip:user@host&gt;;params</c>, <c>Display &lt;sip:user@host&gt;</c> or
    /// <c>sip:user@host;params</c>.
    /// </summary>
    public static NameAddress? ParseNameAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var s = value.Trim();
        string? display = null;
        string uri;

        int pos = 0;
        if (s.StartsWith('"'))
        {
            var sb = new StringBuilder();
            pos = 1;
            while (pos < s.Length && s[pos] != '"')
            {
                if (s[pos] == '\\' && pos + 1 < s.Length)
                {
                    pos++;
                }
                sb.Append(s[pos]);
                pos++;
            }
            display = sb.ToString();
            pos = Math.Min(pos + 1, s.Length);
        }

        int lt = s.IndexOf('<', pos);
        if (lt >= 0)
        {
            if (display is null)
            {
                display = s[..lt].Trim();
            }
            int gt = s.IndexOf('>', lt);
            uri = gt > lt ? s[(lt + 1)..gt] : s[(lt + 1)..];
        }
        else
        {
            // addr-spec without brackets: header parameters follow the first ';'.
            var rest = s[pos..].Trim();
            int semi = rest.IndexOf(';');
            uri = semi >= 0 ? rest[..semi] : rest;
        }

        display = string.IsNullOrWhiteSpace(display) ? null : display.Trim();
        uri = uri.Trim();

        return new NameAddress(display, ExtractUser(uri), uri.Length == 0 ? null : uri);
    }

    /// <summary>Returns the user part of a sip:, sips: or tel: URI.</summary>
    public static string? ExtractUser(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return null;
        }

        int colon = uri.IndexOf(':');
        if (colon < 0)
        {
            return null;
        }

        var scheme = uri[..colon].ToLowerInvariant();
        var rest = uri[(colon + 1)..];

        if (scheme == "tel")
        {
            int semi = rest.IndexOf(';');
            var tel = semi >= 0 ? rest[..semi] : rest;
            return tel.Length == 0 ? null : tel;
        }

        if (scheme is not ("sip" or "sips"))
        {
            return null;
        }

        int at = rest.IndexOf('@');
        if (at <= 0)
        {
            return null;
        }

        var user = rest[..at];
        int userParams = user.IndexOf(';');
        if (userParams >= 0)
        {
            user = user[..userParams];
        }
        int password = user.IndexOf(':');
        if (password >= 0)
        {
            user = user[..password];
        }

        try
        {
            user = Uri.UnescapeDataString(user);
        }
        catch (UriFormatException)
        {
            // Keep the raw value.
        }

        return user.Length == 0 ? null : user;
    }
}
