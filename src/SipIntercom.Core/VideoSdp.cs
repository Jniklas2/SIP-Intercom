using System.Text;
using System.Text.RegularExpressions;

namespace SipIntercom.Core;

/// <summary>
/// Helpers for the video part of the door station's SDP offer.
/// </summary>
public static partial class VideoSdp
{
    [GeneratedRegex(@"^a=rtpmap:(\d+)\s+H264/", RegexOptions.IgnoreCase)]
    private static partial Regex H264RtpmapRegex();

    [GeneratedRegex(@"^a=fmtp:(\d+)\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex FmtpRegex();

    /// <summary>
    /// Makes an SDP offer acceptable for SIPSorcery without changing its meaning.
    /// SIPSorcery drops every H.264 format that states <c>packetization-mode=0</c>, so the call is answered
    /// without video, although its depacketiser handles single NAL unit packets fine. Mode 0 is the default
    /// (RFC 6184 section 8.1), so the parameter is simply removed: the answer then still means mode 0.
    /// </summary>
    /// <param name="sdp">The SDP body of the INVITE.</param>
    /// <param name="changes">Human readable description of each change, for the log.</param>
    /// <returns>The (possibly) changed SDP.</returns>
    public static string NormalizeOffer(string? sdp, out List<string> changes)
    {
        changes = new List<string>();
        if (string.IsNullOrEmpty(sdp))
        {
            return sdp ?? "";
        }

        string newline = sdp.Contains("\r\n") ? "\r\n" : "\n";
        var lines = sdp.Split(newline);

        var h264PayloadTypes = new HashSet<string>();
        foreach (var line in lines)
        {
            var m = H264RtpmapRegex().Match(line);
            if (m.Success)
            {
                h264PayloadTypes.Add(m.Groups[1].Value);
            }
        }

        if (h264PayloadTypes.Count == 0)
        {
            return sdp;
        }

        var result = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            var m = FmtpRegex().Match(line);
            if (!m.Success || !h264PayloadTypes.Contains(m.Groups[1].Value))
            {
                result.Add(line);
                continue;
            }

            var parameters = m.Groups[2].Value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var kept = parameters.Where(p => !IsPacketizationModeZero(p)).ToList();
            if (kept.Count == parameters.Length)
            {
                result.Add(line);
                continue;
            }

            changes.Add($"H.264 payload {m.Groups[1].Value}: packetization-mode=0 entfernt");
            if (kept.Count > 0)
            {
                result.Add($"a=fmtp:{m.Groups[1].Value} {string.Join(";", kept)}");
            }
            // else: the fmtp line only carried packetization-mode=0, drop it completely.
        }

        return changes.Count == 0 ? sdp : string.Join(newline, result);
    }

    private static bool IsPacketizationModeZero(string parameter)
    {
        var parts = parameter.Split('=', 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2 &&
               parts[0].Equals("packetization-mode", StringComparison.OrdinalIgnoreCase) &&
               parts[1] == "0";
    }

    /// <summary>
    /// Reads the H.264 parameter sets (SPS/PPS) from an fmtp <c>sprop-parameter-sets</c> value and returns them
    /// in Annex B format (each NAL unit prefixed with 00 00 00 01).
    /// </summary>
    public static bool TryGetH264ParameterSets(string? fmtp, out byte[] annexB)
    {
        annexB = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(fmtp))
        {
            return false;
        }

        foreach (var parameter in fmtp.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = parameter.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !parts[0].Equals("sprop-parameter-sets", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var buffer = new MemoryStream();
            foreach (var base64 in parts[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                byte[] nal;
                try
                {
                    nal = Convert.FromBase64String(PadBase64(base64));
                }
                catch (FormatException)
                {
                    return false;
                }

                if (nal.Length == 0)
                {
                    continue;
                }

                buffer.Write(AnnexBStartCode);
                buffer.Write(nal);
            }

            annexB = buffer.ToArray();
            return annexB.Length > 0;
        }

        return false;
    }

    private static string PadBase64(string value)
    {
        int rest = value.Length % 4;
        return rest == 0 ? value : value + new string('=', 4 - rest);
    }

    internal static ReadOnlySpan<byte> AnnexBStartCode => new byte[] { 0, 0, 0, 1 };

    /// <summary>Returns the H.264 NAL unit types (5 = IDR, 7 = SPS, 8 = PPS, …) of an Annex B access unit.</summary>
    public static List<int> GetH264NalTypes(ReadOnlySpan<byte> accessUnit)
    {
        var types = new List<int>();
        for (int i = 0; i + 3 < accessUnit.Length; i++)
        {
            if (accessUnit[i] == 0 && accessUnit[i + 1] == 0 && accessUnit[i + 2] == 1)
            {
                types.Add(accessUnit[i + 3] & 0x1F);
                i += 3;
            }
        }
        return types;
    }

    /// <summary>Short description of the media lines of an SDP body for the log, e.g. "audio 4000 (0 8 101), video 4002 (99)".</summary>
    public static string DescribeMedia(string? sdp)
    {
        if (string.IsNullOrEmpty(sdp))
        {
            return "kein SDP";
        }

        var sb = new StringBuilder();
        foreach (var line in sdp.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (!trimmed.StartsWith("m=", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = trimmed[2..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
            {
                continue;
            }

            if (sb.Length > 0) sb.Append(", ");
            sb.Append(parts[0]).Append(' ').Append(parts[1]).Append(" (").Append(string.Join(' ', parts.Skip(3))).Append(')');
        }

        return sb.Length == 0 ? "keine Medien" : sb.ToString();
    }

    /// <summary>True if the SDP contains an active (port != 0) video media line.</summary>
    public static bool OffersVideo(string? sdp)
    {
        if (string.IsNullOrEmpty(sdp))
        {
            return false;
        }

        foreach (var line in sdp.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.StartsWith("m=video ", StringComparison.OrdinalIgnoreCase))
            {
                var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1 && parts[1] != "0")
                {
                    return true;
                }
            }
        }

        return false;
    }
}
