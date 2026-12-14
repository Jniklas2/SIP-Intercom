using System.Net;
using SIPSorcery.Media;
using SIPSorcery.Net;

namespace SipIntercom.Core;

/// <summary>
/// VoIPMediaSession whose SDP answer looks like the one of a classic SIP phone (as Linphone sends it):
/// no <c>a=ssrc</c> lines and a real address instead of 127.0.0.1 in the <c>o=</c> line.
/// FreePBX/Asterisk relayed no video to us with SIPSorcery's default answer, but did with Linphone's.
/// </summary>
public sealed class IntercomMediaSession : VoIPMediaSession
{
    public IntercomMediaSession(VoIPMediaSessionConfig config) : base(config)
    {
    }

    public override SDP CreateAnswer(IPAddress connectionAddress)
    {
        var answer = base.CreateAnswer(connectionAddress);
        return answer == null ? answer! : MakeClassic(answer);
    }

    internal static SDP MakeClassic(SDP sdp)
    {
        foreach (var media in sdp.Media)
        {
            media.SsrcAttributes.Clear();
            media.SsrcGroupID = null;
        }

        var address = sdp.Connection?.ConnectionAddress
            ?? sdp.Media.Select(m => m.Connection?.ConnectionAddress).FirstOrDefault(a => a != null);
        if (!string.IsNullOrEmpty(address) && (sdp.AddressOrHost == null || sdp.AddressOrHost == IPAddress.Loopback.ToString()))
        {
            sdp.AddressOrHost = address;
        }

        return sdp;
    }
}
