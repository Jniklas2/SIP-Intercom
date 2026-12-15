using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SIPSorcery.Media;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;

namespace SipIntercom.Core;

public enum CallState
{
    Idle,
    Ringing,
    Connecting,
    InCall,
}

/// <summary>What is known about the door station's video during a call.</summary>
public enum VideoStatus
{
    /// <summary>The call has no video (not offered by the PBX/door station or no common codec).</summary>
    NotNegotiated,

    /// <summary>Video was negotiated, waiting for the first picture.</summary>
    Waiting,

    /// <summary>Video was negotiated, but no video packets arrive.</summary>
    NoData,

    /// <summary>Video packets arrive, but no picture could be decoded yet.</summary>
    NotDecodable,

    /// <summary>Pictures are being decoded and shown.</summary>
    Playing,
}

public enum RegistrationState
{
    NotRegistered,
    Registering,
    Registered,
    Failed,
}

/// <summary>A decoded video frame of the door station (BGR24 unless stated otherwise).</summary>
public sealed record VideoFrame(byte[] Buffer, int Width, int Height, int Stride, VideoPixelFormatsEnum PixelFormat);

/// <summary>
/// Creates the audio/video end points for one call. Implemented by the Windows app
/// (microphone, speaker, FFmpeg video decoder) and by tests.
/// </summary>
/// <summary>
/// For video decoders that cannot hide decoding errors, such as Android's hardware decoder: after a lost packet
/// they show broken (green) pictures until the next key frame. The phone tells them about lost video packets,
/// and they can ask for a new key frame instead of waiting for the door station's next one.
/// </summary>
public interface IKeyFrameAwareVideoSink
{
    /// <summary>Raised when the decoder needs a key frame; the argument says why (for the log).</summary>
    event Action<string>? KeyFrameNeeded;

    /// <summary>A video RTP packet was lost, the frame it belonged to is incomplete.</summary>
    void OnVideoPacketLoss();
}

public interface ICallMediaFactory
{
    /// <param name="audioEncoder">Encoder that must be used by the audio source/sink (handles mute).</param>
    MediaEndPoints CreateMediaEndPoints(IAudioEncoder audioEncoder);
}

/// <summary>
/// SIP phone for door stations: registers at the PBX, accepts one call at a time,
/// receives video and can send the door opener DTMF code.
/// </summary>
public sealed class IntercomPhone : IDisposable
{
    private const SIPResponseStatusCodesEnum RejectStatus = SIPResponseStatusCodesEnum.Decline;

    // Video fast update request (RFC 5168), understood by Asterisk/FreePBX and many SIP video devices.
    private const string MediaControlContentType = "application/media_control+xml";
    private const string PictureFastUpdateBody =
        "<?xml version=\"1.0\" encoding=\"utf-8\" ?>\r\n" +
        "<media_control><vc_primitive><to_encoder><picture_fast_update/></to_encoder></vc_primitive></media_control>\r\n";

    /// <summary>Seconds after answering at which a key frame is requested while no picture was decoded.</summary>
    private static readonly int[] KeyFrameRequestSeconds = { 1, 3, 6, 10 };

    /// <summary>Seconds without a picture after which the problem is reported.</summary>
    private const int VideoProblemSeconds = 5;

    /// <summary>Video state of one call.</summary>
    private sealed class CallVideo
    {
        public VideoSinkAdapter? Sink;
        public readonly CancellationTokenSource Watch = new();
        public long RtpPackets;
        public long DecodedFrames;
        public uint RemoteSsrc;
        public int LastWidth;
        public int LastHeight;
        public int LastSequence = -1;
        public long LastOnDemandRequest;
        public int KeyFrameRequests;
    }

    /// <summary>Minimum time between two key frame requests from the decoder.</summary>
    private static readonly TimeSpan OnDemandKeyFrameInterval = TimeSpan.FromSeconds(1);

    private readonly IntercomConfig _config;
    private readonly ICallMediaFactory _mediaFactory;
    private readonly DoorStationResolver _resolver;
    private readonly ILogger _logger;
    private readonly object _lock = new();

    private SIPTransport? _transport;
    private SIPRegistrationUserAgent? _registration;
    // A new user agent for every call: SIPSorcery's SIPUserAgent can keep a stale dialog after a call that
    // failed while being answered, and then silently ignores every later INVITE until the program restarts.
    private SIPUserAgent? _callAgent;
    private string? _callId;
    private SIPServerUserAgent? _pendingCall;
    private VoIPMediaSession? _mediaSession;
    private MutableAudioEncoder? _audioEncoder;
    private CallVideo? _video;
    private CallState _state = CallState.Idle;
    private CallerInfo? _caller;
    private volatile bool _localHangup;
    private bool _disposed;
    private readonly CancellationTokenSource _stopping = new();

    public IntercomPhone(IntercomConfig config, ICallMediaFactory mediaFactory, ILogger? logger = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _mediaFactory = mediaFactory ?? throw new ArgumentNullException(nameof(mediaFactory));
        _resolver = new DoorStationResolver(config.DoorStations);
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Registration state changed (state, human readable detail).</summary>
    public event Action<RegistrationState, string?>? RegistrationChanged;

    /// <summary>"Nicht stören"; in mode Reject calls are rejected as busy while it is on.</summary>
    public DoNotDisturb? DoNotDisturb { get; set; }

    /// <summary>A door station is calling.</summary>
    public event Action<CallerInfo>? IncomingCall;

    /// <summary>The call has been answered and media is flowing.</summary>
    public event Action<CallerInfo>? CallConnected;

    /// <summary>The call is over (reason).</summary>
    public event Action<string>? CallEnded;

    /// <summary>A decoded video frame was received. Raised on a background thread.</summary>
    public event Action<VideoFrame>? VideoFrameReceived;

    /// <summary>The video state of the active call changed. Raised on a background thread.</summary>
    public event Action<VideoStatus>? VideoStatusChanged;

    public CallState State
    {
        get { lock (_lock) return _state; }
    }

    public CallerInfo? Caller
    {
        get { lock (_lock) return _caller; }
    }

    public bool IsMuted => _audioEncoder?.Muted ?? false;

    /// <summary>The local SIP port actually in use (useful when LocalPort is 0).</summary>
    public int LocalSipPort { get; private set; }

    /// <summary>Starts the SIP stack and (optionally) the registration at the PBX.</summary>
    public void Start(bool register = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_transport != null)
        {
            throw new InvalidOperationException("Already started.");
        }

        var sip = _config.Sip;
        _transport = new SIPTransport();

        var localEndPoint = new IPEndPoint(IPAddress.Any, sip.LocalPort);
        SIPChannel channel = sip.Transport == SipTransportKind.Tcp
            ? new SIPTCPChannel(localEndPoint)
            : new SIPUDPChannel(localEndPoint);
        _transport.AddSIPChannel(channel);
        LocalSipPort = channel.ListeningEndPoint.Port;

        _transport.SIPTransportRequestReceived += OnSipRequestReceived;

        if (_config.Logging.SipMessages)
        {
            EnableSipTrace(_transport);
        }

        _logger.LogInformation("SIP stack listening on {EndPoint} ({Transport}).", channel.ListeningEndPoint, sip.Transport);

        if (register)
        {
            StartRegistration();
        }

        if (sip.Transport == SipTransportKind.Udp && sip.KeepAliveSeconds > 0)
        {
            _ = KeepAliveAsync(channel.ListeningSIPEndPoint, sip.KeepAliveSeconds, _stopping.Token);
        }
    }

    /// <summary>
    /// Sends a CRLF keep-alive (RFC 5626) from the SIP port to the PBX at a fixed interval. Stateful firewalls and
    /// NAT forget an idle UDP "connection" after a few minutes; until the next REGISTER the PBX's INVITEs are
    /// then dropped and calls no longer ring. The PBX ignores the empty datagram.
    /// </summary>
    private async Task KeepAliveAsync(SIPEndPoint localEndPoint, int intervalSeconds, CancellationToken ct)
    {
        var sip = _config.Sip;
        var payload = "\r\n\r\n"u8.ToArray();
        System.Net.Sockets.SocketError? lastResult = null;
        _logger.LogInformation("SIP keep-alive to {Server}:{Port} every {Seconds} s.", sip.Server, sip.Port, intervalSeconds);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), ct).ConfigureAwait(false);
                try
                {
                    var addresses = await Dns.GetHostAddressesAsync(sip.Server, ct).ConfigureAwait(false);
                    var address = addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        ?? addresses.FirstOrDefault();
                    if (address == null || _transport == null)
                    {
                        continue;
                    }

                    var destination = new SIPEndPoint(SIPProtocolsEnum.udp, new IPEndPoint(address, sip.Port));
                    var result = await _transport.SendRawAsync(localEndPoint, destination, payload).ConfigureAwait(false);
                    if (result != lastResult)
                    {
                        _logger.Log(result == System.Net.Sockets.SocketError.Success ? LogLevel.Debug : LogLevel.Warning,
                            "SIP keep-alive to {Destination}: {Result}.", destination, result);
                        lastResult = result;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "SIP keep-alive failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
    }

    private void EnableSipTrace(SIPTransport transport)
    {
        _logger.LogInformation("SIP message trace is on (Logging.SipMessages).");
        transport.SIPRequestInTraceEvent += (local, remote, req) =>
            _logger.LogInformation("SIP << {Remote} -> {Local}{NewLine}{Message}", remote, local, Environment.NewLine, req);
        transport.SIPRequestOutTraceEvent += (local, remote, req) =>
            _logger.LogInformation("SIP >> {Local} -> {Remote}{NewLine}{Message}", local, remote, Environment.NewLine, req);
        transport.SIPResponseInTraceEvent += (local, remote, resp) =>
            _logger.LogInformation("SIP << {Remote} -> {Local}{NewLine}{Message}", remote, local, Environment.NewLine, resp);
        transport.SIPResponseOutTraceEvent += (local, remote, resp) =>
            _logger.LogInformation("SIP >> {Local} -> {Remote}{NewLine}{Message}", local, remote, Environment.NewLine, resp);
        transport.SIPBadRequestInTraceEvent += (local, remote, msg, error, raw) =>
            _logger.LogWarning("SIP << {Remote}: invalid request ({Error}){NewLine}{Message}", remote, error, Environment.NewLine, raw);
        transport.SIPBadResponseInTraceEvent += (local, remote, msg, error, raw) =>
            _logger.LogWarning("SIP << {Remote}: invalid response ({Error}){NewLine}{Message}", remote, error, Environment.NewLine, raw);
    }

    private void StartRegistration()
    {
        var sip = _config.Sip;
        var protocol = sip.Transport == SipTransportKind.Tcp ? SIPProtocolsEnum.tcp : SIPProtocolsEnum.udp;

        var registrar = sip.Port == 5060 ? sip.Server : $"{sip.Server}:{sip.Port}";
        var aor = new SIPURI(sip.Username, registrar, null, SIPSchemesEnum.sip, protocol);

        // A contact of 0.0.0.0 is filled in with the local address by the transport at send time.
        var contact = new SIPURI(SIPSchemesEnum.sip, IPAddress.Any, 0) { User = sip.Username };
        if (protocol == SIPProtocolsEnum.tcp)
        {
            contact.Protocol = SIPProtocolsEnum.tcp;
        }

        _registration = new SIPRegistrationUserAgent(
            _transport,
            null,
            aor,
            sip.EffectiveAuthUsername,
            sip.Password,
            null,
            registrar,
            contact,
            sip.RegisterExpirySeconds,
            null,
            exitOnUnequivocalFailure: false);

        _registration.RegistrationSuccessful += (uri, resp) =>
        {
            _logger.LogInformation("Registered at {Uri}.", uri);
            RegistrationChanged?.Invoke(RegistrationState.Registered, $"Angemeldet als {sip.Username}");
        };
        _registration.RegistrationFailed += (uri, resp, err) =>
        {
            _logger.LogWarning("Registration failed for {Uri}: {Error}", uri, err);
            RegistrationChanged?.Invoke(RegistrationState.Failed, err);
        };
        _registration.RegistrationTemporaryFailure += (uri, resp, err) =>
        {
            _logger.LogWarning("Registration temporarily failed for {Uri}: {Error}", uri, err);
            RegistrationChanged?.Invoke(RegistrationState.Failed, err);
        };
        _registration.RegistrationRemoved += (uri, resp) =>
        {
            RegistrationChanged?.Invoke(RegistrationState.NotRegistered, "Abgemeldet");
        };

        RegistrationChanged?.Invoke(RegistrationState.Registering, $"Anmeldung an {registrar} …");
        _registration.Start();
    }

    /// <summary>
    /// Handles every SIP request that arrives. Requests of the active call are processed by that call's
    /// user agent; this answers new calls, OPTIONS (qualify) and requests for calls that no longer exist.
    /// </summary>
    private Task OnSipRequestReceived(SIPEndPoint localEndPoint, SIPEndPoint remoteEndPoint, SIPRequest request)
    {
        try
        {
            string? activeCallId;
            lock (_lock) activeCallId = _callId;

            if (activeCallId != null && request.Header.CallId == activeCallId)
            {
                // In-dialog request (BYE, INFO, re-INVITE, ACK) or CANCEL of the active call: its user agent does that.
                if (request.Method == SIPMethodsEnum.INVITE)
                {
                    PrepareOffer(request, reInvite: true);
                }
                return Task.CompletedTask;
            }

            switch (request.Method)
            {
                case SIPMethodsEnum.INVITE when string.IsNullOrEmpty(request.Header.To?.ToTag):
                    OnIncomingCall(request);
                    break;

                case SIPMethodsEnum.ACK:
                    break; // Never answered.

                case SIPMethodsEnum.OPTIONS:
                    return _transport!.SendResponseAsync(SIPResponse.GetResponse(request, SIPResponseStatusCodesEnum.Ok, null));

                case SIPMethodsEnum.BYE:
                case SIPMethodsEnum.CANCEL:
                case SIPMethodsEnum.INFO:
                case SIPMethodsEnum.INVITE:
                    _logger.LogDebug("{Method} for unknown call {CallId} answered with 481.", request.Method, request.Header.CallId);
                    return _transport!.SendResponseAsync(SIPResponse.GetResponse(request, SIPResponseStatusCodesEnum.CallLegTransactionDoesNotExist, null));

                default:
                    return _transport!.SendResponseAsync(SIPResponse.GetResponse(request, SIPResponseStatusCodesEnum.MethodNotAllowed, null));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Handling the SIP {Method} request failed.", request.Method);
        }

        return Task.CompletedTask;
    }

    private void OnIncomingCall(SIPRequest invite)
    {
        var caller = _resolver.ResolveFromRawRequest(invite.ToString());

        lock (_lock)
        {
            if (_state != CallState.Idle || _disposed || _transport == null)
            {
                _logger.LogInformation("Rejecting call from {Caller} as busy.", caller.DisplayName);
                var tx = new UASInviteTransaction(_transport, invite, null);
                var busy = new SIPServerUserAgent(_transport, null, tx, null);
                busy.Reject(SIPResponseStatusCodesEnum.BusyHere, null);
                return;
            }

            if (DoNotDisturb is { IsActive: true, Mode: DoNotDisturbMode.Reject })
            {
                _logger.LogInformation("Rejecting call from {Caller}: do not disturb.", caller.DisplayName);
                var tx = new UASInviteTransaction(_transport, invite, null);
                var busy = new SIPServerUserAgent(_transport, null, tx, null);
                busy.Reject(SIPResponseStatusCodesEnum.BusyHere, null);
                return;
            }

            _localHangup = false;
            PrepareOffer(invite, reInvite: false);
            DisableReliableProvisionalResponses(invite);

            var agent = new SIPUserAgent(_transport, null, isTransportExclusive: false);
            agent.ServerCallCancelled += (uas, cancel) => EndCall(agent, "Die Sprechstelle hat aufgelegt.");
            agent.ServerCallRingTimeout += uas => EndCall(agent, "Niemand hat abgenommen.");
            agent.OnCallHungup += dialogue =>
                EndCall(agent, _localHangup ? "Aufgelegt." : "Die Sprechstelle hat aufgelegt.");

            _callAgent = agent;
            _callId = invite.Header.CallId;
            _pendingCall = agent.AcceptCall(invite); // Sends 100 Trying + 180 Ringing.
            _caller = caller;
            _state = CallState.Ringing;
        }

        _logger.LogInformation("Incoming call from {Name} ({Number}), Call-ID {CallId}.", caller.Name, caller.Number, invite.Header.CallId);
        IncomingCall?.Invoke(caller);
    }

    /// <summary>
    /// Answers with a plain 180 Ringing instead of a reliable one (100rel + PRACK), like Linphone does.
    /// SIPSorcery uses 100rel whenever the INVITE supports it, which FreePBX always announces.
    /// </summary>
    private void DisableReliableProvisionalResponses(SIPRequest invite)
    {
        if (invite.Header.RequiredExtensions.Contains(SIPExtensions.Prack))
        {
            return; // The caller insists on it.
        }

        if (invite.Header.SupportedExtensions.Remove(SIPExtensions.Prack) && invite.Header.Supported != null)
        {
            invite.Header.Supported = string.Join(", ", invite.Header.Supported
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(e => !e.Equals("100rel", StringComparison.OrdinalIgnoreCase)));
        }
    }

    /// <summary>Logs the SDP offer and fixes what would make SIPSorcery drop the video.</summary>
    private void PrepareOffer(SIPRequest invite, bool reInvite)
    {
        if (string.IsNullOrEmpty(invite.Body))
        {
            return;
        }

        var kind = reInvite ? "re-INVITE SDP" : "SDP offer";
        _logger.LogInformation("{Kind}: {Media}", kind, VideoSdp.DescribeMedia(invite.Body));
        _logger.LogDebug("{Kind}:{NewLine}{Sdp}", kind, Environment.NewLine, invite.Body);

        var normalized = VideoSdp.NormalizeOffer(invite.Body, out var changes);
        if (changes.Count > 0)
        {
            invite.Body = normalized;
            _logger.LogInformation("{Kind} adjusted: {Changes}", kind, string.Join("; ", changes));
        }
    }

    /// <summary>Answers the ringing call.</summary>
    public async Task<bool> AcceptAsync()
    {
        SIPServerUserAgent? uas;
        SIPUserAgent? agent;
        CallerInfo? caller;
        VoIPMediaSession session;
        CallVideo? video;

        lock (_lock)
        {
            if (_state != CallState.Ringing || _pendingCall == null || _callAgent == null)
            {
                return false;
            }

            uas = _pendingCall;
            agent = _callAgent;
            caller = _caller;
            _state = CallState.Connecting;
        }

        try
        {
            var encoder = CreateAudioEncoder();
            (session, video) = CreateMediaSession(encoder);
            lock (_lock)
            {
                _audioEncoder = encoder;
                _mediaSession = session;
                _video = video;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Creating the audio/video devices failed.");
            EndCall($"Audio/Video konnte nicht gestartet werden: {ex.Message}", rejectIfPending: true);
            return false;
        }

        bool answered;
        try
        {
            answered = await agent.Answer(uas, session).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Answering the call failed.");
            answered = false;
        }

        if (!answered)
        {
            _logger.LogWarning("Answering the call failed (no common codec?).");
            EndCall("Annehmen fehlgeschlagen (kein gemeinsamer Codec?).", rejectIfPending: true);
            return false;
        }

        lock (_lock)
        {
            if (_state != CallState.Connecting)
            {
                return false; // Hung up in the meantime.
            }
            _state = CallState.InCall;
            _pendingCall = null;
        }

        _logger.LogInformation("Call answered. Audio: {Audio}, video from the door station: {Video}.", session.HasAudio, ReceivesVideo(session));
        LogNegotiatedMedia(session);
        CallConnected?.Invoke(caller!);

        if (video != null)
        {
            bool offered = VideoSdp.OffersVideo(uas.CallRequest?.Body);
            _ = WatchVideoAsync(session, video, offered, video.Watch.Token);
            _ = KeepVideoPortOpenAsync(session, video.Watch.Token);
        }

        return true;
    }

    internal static MutableAudioEncoder CreateAudioEncoder() => new(new AudioEncoder(
        new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMA),
        new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU),
        new AudioFormat(SDPWellKnownMediaFormatsEnum.G722)));

    private (VoIPMediaSession Session, CallVideo? Video) CreateMediaSession(IAudioEncoder encoder)
    {
        var endPoints = _mediaFactory.CreateMediaEndPoints(encoder);

        CallVideo? video = null;
        var keyFrameAware = endPoints.VideoSink as IKeyFrameAwareVideoSink;
        if (endPoints.VideoSink != null)
        {
            video = new CallVideo { Sink = new VideoSinkAdapter(endPoints.VideoSink, _logger) };
            endPoints.VideoSink = video.Sink;
        }

        var session = new IntercomMediaSession(new VoIPMediaSessionConfig { MediaEndPoint = endPoints })
        {
            // FreePBX may send media from a different address than announced (e.g. with direct media / NAT).
            AcceptRtpFromAny = true,
        };

        if (video != null)
        {
            // We only show the door station's video, we don't send any.
            var sink = endPoints.VideoSink!;
            var formats = sink.GetVideoSinkFormats();
            session.addTrack(new MediaStreamTrack(formats, MediaStreamStatusEnum.RecvOnly));

            // VoIPMediaSession only tells a video *source* about the negotiated format, the sink would keep its default.
            session.OnVideoFormatsNegotiated += negotiated =>
            {
                var format = negotiated.FirstOrDefault();
                _logger.LogInformation("Video format negotiated: {Codec} (payload {PayloadType}) {Parameters}",
                    format.FormatName, format.FormatID, format.Parameters);
                if (!format.IsEmpty())
                {
                    sink.SetVideoSinkFormat(format);
                }
            };

            session.OnRtpPacketReceived += (remote, mediaType, packet) =>
            {
                if (mediaType != SDPMediaTypesEnum.video)
                {
                    return;
                }

                if (Interlocked.Increment(ref video.RtpPackets) == 1)
                {
                    video.RemoteSsrc = packet.Header.SyncSource;
                    _logger.LogInformation("First video RTP packet from {RemoteEndPoint}: payload type {PayloadType}, SSRC {Ssrc}.",
                        remote, packet.Header.PayloadType, packet.Header.SyncSource);
                }

                int last = video.LastSequence;
                video.LastSequence = packet.Header.SequenceNumber;
                if (keyFrameAware != null && last >= 0 && IsSequenceGap((ushort)last, packet.Header.SequenceNumber))
                {
                    _logger.LogDebug("Video packet loss: sequence {Last} -> {Current}.", last, packet.Header.SequenceNumber);
                    keyFrameAware.OnVideoPacketLoss();
                }
            };

            if (keyFrameAware != null)
            {
                keyFrameAware.KeyFrameNeeded += reason =>
                {
                    long now = Stopwatch.GetTimestamp();
                    long last = Interlocked.Read(ref video.LastOnDemandRequest);
                    if (last != 0 && Stopwatch.GetElapsedTime(last, now) < OnDemandKeyFrameInterval)
                    {
                        return;
                    }
                    Interlocked.Exchange(ref video.LastOnDemandRequest, now);
                    _ = Task.Run(() => RequestKeyFrameAsync(session, video, Interlocked.Increment(ref video.KeyFrameRequests), reason));
                };
            }

            session.OnVideoSinkSample += (sample, width, height, stride, pixelFormat) =>
            {
                if (Interlocked.Increment(ref video.DecodedFrames) == 1)
                {
                    _logger.LogInformation("First video picture decoded: {Width}x{Height} {PixelFormat}.", width, height, pixelFormat);
                    VideoStatusChanged?.Invoke(VideoStatus.Playing);
                }
                else if (width != video.LastWidth || height != video.LastHeight)
                {
                    _logger.LogInformation("Video resolution changed to {Width}x{Height}.", width, height);
                }

                video.LastWidth = (int)width;
                video.LastHeight = (int)height;
                VideoFrameReceived?.Invoke(new VideoFrame(sample, (int)width, (int)height, stride, pixelFormat));
            };
        }

        session.OnRtpClosed += reason => _logger.LogDebug("RTP session closed: {Reason}", reason);
        return (session, video);
    }

    private void LogNegotiatedMedia(VoIPMediaSession session)
    {
        try
        {
            _logger.LogDebug("SDP answer:{NewLine}{Sdp}", Environment.NewLine, CurrentAgent?.Dialogue?.SDP);

            if (session.AudioStream != null)
            {
                _logger.LogInformation("Audio: remote RTP {Remote}, formats {Formats}.",
                    session.AudioStream.DestinationEndPoint, DescribeFormats(session.AudioStream.LocalTrack));
            }

            if (session.VideoStream != null && ReceivesVideo(session))
            {
                _logger.LogInformation("Video: remote RTP {Remote}, formats {Formats}, direction {Direction}.",
                    session.VideoStream.DestinationEndPoint, DescribeFormats(session.VideoStream.LocalTrack),
                    session.VideoStream.LocalTrack?.StreamStatus);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Logging the negotiated media failed.");
        }
    }

    private static string DescribeFormats(MediaStreamTrack? track) =>
        track?.Capabilities == null
            ? "-"
            : string.Join(", ", track.Capabilities.Select(f => $"{f.ID} {f.Rtpmap}{(string.IsNullOrEmpty(f.Fmtp) ? "" : $" [{f.Fmtp}]")}"));

    /// <summary>
    /// Watches the video of a call: requests key frames until a picture was decoded, reports what is wrong
    /// if no picture arrives and writes statistics to the debug log.
    /// </summary>
    private async Task WatchVideoAsync(VoIPMediaSession session, CallVideo video, bool offered, CancellationToken ct)
    {
        try
        {
            if (!ReceivesVideo(session))
            {
                if (offered)
                {
                    _logger.LogWarning("The door station offers video, but no common video codec could be negotiated. Supported: {Formats}.",
                        string.Join(", ", video.Sink!.GetVideoSinkFormats().Select(f => f.FormatName)));
                }
                else
                {
                    _logger.LogWarning("The call has no video: the SDP offer contains no video. Enable video in FreePBX " +
                        "(Video Support, codec h264 for all extensions involved) and at the door station.");
                }
                VideoStatusChanged?.Invoke(VideoStatus.NotNegotiated);
                return;
            }

            VideoStatusChanged?.Invoke(VideoStatus.Waiting);

            var elapsed = Stopwatch.StartNew();
            int nextRequest = 0;
            bool problemReported = false;
            double lastStats = 0;

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                double seconds = elapsed.Elapsed.TotalSeconds;
                bool decoding = Interlocked.Read(ref video.DecodedFrames) > 0;

                if (!decoding && nextRequest < KeyFrameRequestSeconds.Length && seconds >= KeyFrameRequestSeconds[nextRequest])
                {
                    nextRequest++;
                    await RequestKeyFrameAsync(session, video, Interlocked.Increment(ref video.KeyFrameRequests), "no video picture yet")
                        .ConfigureAwait(false);
                }

                if (!decoding && !problemReported && seconds >= VideoProblemSeconds)
                {
                    problemReported = true;
                    long packets = Interlocked.Read(ref video.RtpPackets);
                    var status = packets == 0 ? VideoStatus.NoData : VideoStatus.NotDecodable;
                    if (packets == 0)
                    {
                        _logger.LogWarning("No video after {Seconds} s: no video RTP packets received on port {Port}. " +
                            "Check the Windows Firewall (inbound UDP for SipIntercom.exe) and that the door station " +
                            "and its extension in FreePBX send video (codec h264).", VideoProblemSeconds, GetLocalVideoPort(session));
                    }
                    else
                    {
                        _logger.LogWarning("No video after {Seconds} s: {Packets} RTP packets, {Frames} frames ({KeyFrames} key frames) " +
                            "received, but nothing could be decoded. Enable Logging.Verbose for details.",
                            VideoProblemSeconds, packets, video.Sink?.FramesReceived, video.Sink?.KeyFramesReceived);
                    }
                    VideoStatusChanged?.Invoke(status);
                }

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    if (seconds - lastStats >= 5)
                    {
                        lastStats = seconds;
                        _logger.LogDebug("Video statistics after {Seconds:F0} s: {Packets} RTP packets, {Frames} frames, " +
                            "{KeyFrames} key frames, {Injected} with SPS/PPS from SDP, {Decoded} pictures decoded ({Width}x{Height}).",
                            seconds, Interlocked.Read(ref video.RtpPackets), video.Sink?.FramesReceived, video.Sink?.KeyFramesReceived,
                            video.Sink?.ParameterSetsInjected, Interlocked.Read(ref video.DecodedFrames), video.LastWidth, video.LastHeight);
                    }
                }
                else if (decoding)
                {
                    return; // Nothing more to watch without the debug log.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Call ended.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Video watchdog failed.");
        }
    }

    /// <summary>
    /// True if the door station will send us video. <see cref="RTPSession.HasVideo"/> is not enough: it is
    /// already true because of our own (receive only) video track, even if the offer had no video at all.
    /// </summary>
    internal static bool ReceivesVideo(VoIPMediaSession session)
    {
        var stream = session.VideoStream;
        return stream?.RemoteTrack != null &&
               stream.RemoteTrack.StreamStatus is MediaStreamStatusEnum.SendRecv or MediaStreamStatusEnum.SendOnly &&
               stream.LocalTrack?.Capabilities?.Any(f => f.IsVideoMediaCodec) == true;
    }

    /// <summary>
    /// We only receive video and never send any, so no packet ever leaves our video RTP port. A stateful
    /// firewall (Windows Firewall without an inbound rule for the program, NAT) then drops the PBX's video,
    /// while audio gets through because we send audio ourselves. A tiny datagram from the video port to the
    /// PBX's video port every few seconds opens and keeps open that path. It is shorter than an RTP header,
    /// so the PBX discards it.
    /// </summary>
    /// <summary>For tests: a keep-alive datagram was sent from the video port.</summary>
    internal event Action<IPEndPoint, System.Net.Sockets.SocketError>? VideoKeepAliveSent;

    private async Task KeepVideoPortOpenAsync(VoIPMediaSession session, CancellationToken ct)
    {
        var keepAlive = new byte[4];
        bool logged = false;
        try
        {
            while (!ct.IsCancellationRequested && !session.IsClosed)
            {
                var stream = session.VideoStream;
                var destination = stream?.DestinationEndPoint;
                var channel = stream?.GetRTPChannel();
                if (destination != null && channel != null && ReceivesVideo(session) && destination.Port != 0)
                {
                    var result = channel.Send(RTPChannelSocketsEnum.RTP, destination, keepAlive);
                    VideoKeepAliveSent?.Invoke(destination, result);
                    if (!logged)
                    {
                        logged = true;
                        _logger.LogInformation("Video port keep-alive from local port {LocalPort} to {Destination}: {Result}.",
                            channel.RTPPort, destination, result);
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Call ended.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Video port keep-alive failed.");
        }
    }

    private static int GetLocalVideoPort(VoIPMediaSession session)
    {
        try
        {
            return session.VideoStream?.GetRTPChannel()?.RTPPort ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// True if packets are missing between two RTP sequence numbers. Reordered or repeated packets are no gap.
    /// </summary>
    internal static bool IsSequenceGap(ushort last, ushort current)
    {
        int step = (ushort)(current - last);
        return step > 1 && step < 0x8000;
    }

    /// <summary>Asks the door station for a new key frame (RTCP PLI + FIR and SIP INFO picture_fast_update).</summary>
    private async Task RequestKeyFrameAsync(VoIPMediaSession session, CallVideo video, int attempt, string reason)
    {
        bool rtcp = false;
        try
        {
            uint remoteSsrc = video.RemoteSsrc;
            uint localSsrc = session.VideoStream?.LocalTrack?.Ssrc ?? 0;
            if (remoteSsrc != 0 && !session.IsClosed)
            {
                session.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(localSsrc, remoteSsrc, PSFBFeedbackTypesEnum.PLI));
                session.SendRtcpFeedback(SDPMediaTypesEnum.video, RTCPFeedback.CreateFullIntraRequest(localSsrc, remoteSsrc, (byte)attempt));
                rtcp = true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Sending the RTCP key frame request failed.");
        }

        _logger.LogInformation("Requesting a key frame: {Reason} (request {Attempt}, RTCP PLI/FIR: {Rtcp}, SIP INFO picture_fast_update).",
            reason, attempt, rtcp ? "yes" : "no, no video packets yet");

        await SendInfoAsync(MediaControlContentType, PictureFastUpdateBody, "picture_fast_update").ConfigureAwait(false);
    }

    /// <summary>Rejects the ringing call.</summary>
    public void Reject()
    {
        SIPServerUserAgent? uas;
        lock (_lock)
        {
            if (_state != CallState.Ringing || _pendingCall == null)
            {
                return;
            }
            uas = _pendingCall;
        }

        uas.Reject(RejectStatus, null);
        EndCall("Abgelehnt.");
    }

    /// <summary>Hangs up the active call (or rejects a ringing one).</summary>
    public void Hangup()
    {
        CallState state;
        lock (_lock) state = _state;

        if (state == CallState.Ringing)
        {
            Reject();
            return;
        }

        if (state is CallState.InCall or CallState.Connecting)
        {
            _localHangup = true;
            try
            {
                var agent = CurrentAgent;
                if (agent?.IsCallActive == true)
                {
                    agent.Hangup();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Hangup failed.");
            }
            EndCall("Aufgelegt.", rejectIfPending: true);
        }
    }

    public void SetMuted(bool muted)
    {
        if (_audioEncoder != null)
        {
            _audioEncoder.Muted = muted;
        }
    }

    /// <summary>Sends the door opener DTMF code (e.g. "0#").</summary>
    public async Task<bool> OpenDoorAsync(CancellationToken ct = default)
    {
        var door = _config.Door;
        var codes = Dtmf.Parse(door.DtmfCode);

        if (State != CallState.InCall || CurrentAgent == null)
        {
            return false;
        }

        _logger.LogInformation("Sending door code {Code} via {Mode}.", door.DtmfCode, door.DtmfMode);

        for (int i = 0; i < codes.Count; i++)
        {
            if (State != CallState.InCall) return false;

            if (door.DtmfMode == DtmfMode.Info)
            {
                await SendInfoAsync(Dtmf.InfoContentType, Dtmf.BuildInfoBody(codes[i], door.ToneDurationMs), "DTMF").ConfigureAwait(false);
            }
            else
            {
                var audio = _mediaSession?.AudioStream;
                if (audio == null) return false;

                int payloadId = audio.NegotiatedRtpEventPayloadID;
                if (payloadId == 0)
                {
                    _logger.LogWarning("The call has no telephone-event (RFC 2833) format, set Door.DtmfMode to \"info\".");
                    return false;
                }

                // Duration is in RTP timestamp units (8 kHz clock for telephone-event).
                var ev = new RTPEvent(codes[i], false, RTPEvent.DEFAULT_VOLUME, (ushort)(door.ToneDurationMs * 8), payloadId);
                await audio.SendDtmfEvent(ev, ct).ConfigureAwait(false);
            }

            if (i < codes.Count - 1)
            {
                await Task.Delay(door.TonePauseMs, ct).ConfigureAwait(false);
            }
        }

        return true;
    }

    private Task SendInfoAsync(string contentType, string body, string what)
    {
        var dialogue = CurrentAgent?.Dialogue;
        if (dialogue == null || _transport == null)
        {
            return Task.CompletedTask;
        }

        var info = dialogue.GetInDialogRequest(SIPMethodsEnum.INFO);
        info.Header.ContentType = contentType;
        info.Body = body;

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tx = new SIPNonInviteTransaction(_transport, info, null);
        tx.NonInviteTransactionFinalResponseReceived += (local, remote, t, response) =>
        {
            if (response.StatusCode >= 300)
            {
                _logger.LogWarning("SIP INFO {What} answered with {Status}.", what, response.StatusCode);
            }
            done.TrySetResult();
            return Task.FromResult(System.Net.Sockets.SocketError.Success);
        };
        tx.NonInviteTransactionFailed += (t, reason) => done.TrySetResult();
        tx.SendRequest();

        return Task.WhenAny(done.Task, Task.Delay(2000));
    }

    private SIPUserAgent? CurrentAgent
    {
        get { lock (_lock) return _callAgent; }
    }

    /// <summary>Ends the call of <paramref name="agent"/>, if it is still the active one (events of old calls are ignored).</summary>
    private void EndCall(SIPUserAgent agent, string reason)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(agent, _callAgent))
            {
                return;
            }
        }
        EndCall(reason);
    }

    private void EndCall(string reason, bool rejectIfPending = false)
    {
        VoIPMediaSession? session;
        SIPServerUserAgent? pending;
        CallVideo? video;
        SIPUserAgent? agent;

        lock (_lock)
        {
            if (_state == CallState.Idle)
            {
                return;
            }

            session = _mediaSession;
            pending = _pendingCall;
            agent = _callAgent;
            _callAgent = null;
            _callId = null;
            video = _video;
            _video = null;
            _mediaSession = null;
            _pendingCall = null;
            _audioEncoder = null;
            _caller = null;
            _state = CallState.Idle;
        }

        if (rejectIfPending && pending != null && pending.IsUASAnswered == false)
        {
            try { pending.Reject(SIPResponseStatusCodesEnum.TemporarilyUnavailable, null); }
            catch (Exception ex) { _logger.LogDebug(ex, "Rejecting pending call failed."); }
        }

        try
        {
            session?.Close(reason);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Closing media session failed.");
        }

        if (video != null)
        {
            video.Watch.Cancel();
            _logger.LogInformation("Video of the call: {Packets} RTP packets, {Frames} frames, {KeyFrames} key frames, {Decoded} pictures shown.",
                Interlocked.Read(ref video.RtpPackets), video.Sink?.FramesReceived, video.Sink?.KeyFramesReceived,
                Interlocked.Read(ref video.DecodedFrames));
            try { video.Sink?.Dispose(); }
            catch (Exception ex) { _logger.LogDebug(ex, "Releasing the video decoder failed."); }
        }

        if (agent != null)
        {
            // Outside of this call stack: EndCall can run inside the agent's own hangup handling, which holds its lock.
            _ = Task.Run(() => ReleaseAgent(agent));
        }

        _logger.LogInformation("Call ended: {Reason}", reason);
        CallEnded?.Invoke(reason);
    }

    /// <summary>
    /// Makes sure the call is really over on the SIP side (sends BYE if the agent still has an established
    /// call, e.g. after answering failed) and detaches the agent from the transport.
    /// </summary>
    private void ReleaseAgent(SIPUserAgent agent)
    {
        try
        {
            if (agent.IsCallActive)
            {
                _logger.LogInformation("The SIP call was still established after the call ended, sending BYE.");
                agent.Hangup();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Hanging up the remaining SIP call failed.");
        }

        try
        {
            agent.Close();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Closing the SIP user agent failed.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;

        try
        {
            Hangup();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Hangup during dispose failed.");
        }

        _disposed = true;
        _stopping.Cancel();

        try
        {
            _registration?.Stop();
            if (_transport != null)
            {
                _transport.SIPTransportRequestReceived -= OnSipRequestReceived;
                _transport.Shutdown();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Shutting down SIP stack failed.");
        }
    }
}
