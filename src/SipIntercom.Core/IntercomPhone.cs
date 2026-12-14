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

    private readonly IntercomConfig _config;
    private readonly ICallMediaFactory _mediaFactory;
    private readonly DoorStationResolver _resolver;
    private readonly ILogger _logger;
    private readonly object _lock = new();

    private SIPTransport? _transport;
    private SIPRegistrationUserAgent? _registration;
    private SIPUserAgent? _userAgent;
    private SIPServerUserAgent? _pendingCall;
    private VoIPMediaSession? _mediaSession;
    private MutableAudioEncoder? _audioEncoder;
    private CallState _state = CallState.Idle;
    private CallerInfo? _caller;
    private volatile bool _localHangup;
    private bool _disposed;

    public IntercomPhone(IntercomConfig config, ICallMediaFactory mediaFactory, ILogger? logger = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _mediaFactory = mediaFactory ?? throw new ArgumentNullException(nameof(mediaFactory));
        _resolver = new DoorStationResolver(config.DoorStations);
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Registration state changed (state, human readable detail).</summary>
    public event Action<RegistrationState, string?>? RegistrationChanged;

    /// <summary>A door station is calling.</summary>
    public event Action<CallerInfo>? IncomingCall;

    /// <summary>The call has been answered and media is flowing.</summary>
    public event Action<CallerInfo>? CallConnected;

    /// <summary>The call is over (reason).</summary>
    public event Action<string>? CallEnded;

    /// <summary>A decoded video frame was received. Raised on a background thread.</summary>
    public event Action<VideoFrame>? VideoFrameReceived;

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

        _userAgent = new SIPUserAgent(_transport, null, isTransportExclusive: true);
        _userAgent.OnIncomingCall += OnIncomingCall;
        _userAgent.ServerCallCancelled += (uas, cancel) => EndCall("Die Sprechstelle hat aufgelegt.");
        _userAgent.ServerCallRingTimeout += uas => EndCall("Niemand hat abgenommen.");
        _userAgent.OnCallHungup += dialogue =>
            EndCall(_localHangup ? "Aufgelegt." : "Die Sprechstelle hat aufgelegt.");

        _logger.LogInformation("SIP stack listening on {EndPoint} ({Transport}).", channel.ListeningEndPoint, sip.Transport);

        if (register)
        {
            StartRegistration();
        }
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

    private void OnIncomingCall(SIPUserAgent ua, SIPRequest invite)
    {
        var caller = _resolver.ResolveFromRawRequest(invite.ToString());

        lock (_lock)
        {
            if (_state != CallState.Idle || _disposed)
            {
                _logger.LogInformation("Rejecting call from {Caller} as busy.", caller.DisplayName);
                var tx = new UASInviteTransaction(_transport, invite, null);
                var busy = new SIPServerUserAgent(_transport, null, tx, null);
                busy.Reject(SIPResponseStatusCodesEnum.BusyHere, null);
                return;
            }

            _localHangup = false;
            _pendingCall = ua.AcceptCall(invite); // Sends 100 Trying + 180 Ringing.
            _caller = caller;
            _state = CallState.Ringing;
        }

        _logger.LogInformation("Incoming call from {Name} ({Number}).", caller.Name, caller.Number);
        IncomingCall?.Invoke(caller);
    }

    /// <summary>Answers the ringing call.</summary>
    public async Task<bool> AcceptAsync()
    {
        SIPServerUserAgent? uas;
        CallerInfo? caller;
        VoIPMediaSession session;

        lock (_lock)
        {
            if (_state != CallState.Ringing || _pendingCall == null || _userAgent == null)
            {
                return false;
            }

            uas = _pendingCall;
            caller = _caller;
            _state = CallState.Connecting;
        }

        try
        {
            var encoder = CreateAudioEncoder();
            session = CreateMediaSession(encoder);
            lock (_lock)
            {
                _audioEncoder = encoder;
                _mediaSession = session;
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
            answered = await _userAgent.Answer(uas, session).ConfigureAwait(false);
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

        _logger.LogInformation("Call answered. Audio: {Audio}, video: {Video}.", session.HasAudio, session.HasVideo);
        CallConnected?.Invoke(caller!);
        return true;
    }

    internal static MutableAudioEncoder CreateAudioEncoder() => new(new AudioEncoder(
        new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMA),
        new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU),
        new AudioFormat(SDPWellKnownMediaFormatsEnum.G722)));

    private VoIPMediaSession CreateMediaSession(IAudioEncoder encoder)
    {
        var endPoints = _mediaFactory.CreateMediaEndPoints(encoder);
        var session = new VoIPMediaSession(new VoIPMediaSessionConfig { MediaEndPoint = endPoints })
        {
            // FreePBX may send media from a different address than announced (e.g. with direct media / NAT).
            AcceptRtpFromAny = true,
        };

        if (endPoints.VideoSink != null)
        {
            // We only show the door station's video, we don't send any.
            var formats = endPoints.VideoSink.GetVideoSinkFormats();
            session.addTrack(new MediaStreamTrack(formats, MediaStreamStatusEnum.RecvOnly));
            session.OnVideoSinkSample += (sample, width, height, stride, pixelFormat) =>
                VideoFrameReceived?.Invoke(new VideoFrame(sample, (int)width, (int)height, stride, pixelFormat));
        }

        session.OnRtpClosed += reason => _logger.LogDebug("RTP session closed: {Reason}", reason);
        return session;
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
                if (_userAgent?.IsCallActive == true)
                {
                    _userAgent.Hangup();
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

        if (State != CallState.InCall || _userAgent == null)
        {
            return false;
        }

        _logger.LogInformation("Sending door code {Code} via {Mode}.", door.DtmfCode, door.DtmfMode);

        for (int i = 0; i < codes.Count; i++)
        {
            if (State != CallState.InCall) return false;

            if (door.DtmfMode == DtmfMode.Info)
            {
                await SendInfoDtmfAsync(codes[i], door.ToneDurationMs).ConfigureAwait(false);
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

    private Task SendInfoDtmfAsync(byte code, int durationMs)
    {
        var dialogue = _userAgent?.Dialogue;
        if (dialogue == null || _transport == null)
        {
            return Task.CompletedTask;
        }

        var info = dialogue.GetInDialogRequest(SIPMethodsEnum.INFO);
        info.Header.ContentType = Dtmf.InfoContentType;
        info.Body = Dtmf.BuildInfoBody(code, durationMs);

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tx = new SIPNonInviteTransaction(_transport, info, null);
        tx.NonInviteTransactionFinalResponseReceived += (local, remote, t, response) =>
        {
            if (response.StatusCode >= 300)
            {
                _logger.LogWarning("SIP INFO DTMF answered with {Status}.", response.StatusCode);
            }
            done.TrySetResult();
            return Task.FromResult(System.Net.Sockets.SocketError.Success);
        };
        tx.NonInviteTransactionFailed += (t, reason) => done.TrySetResult();
        tx.SendRequest();

        return Task.WhenAny(done.Task, Task.Delay(2000));
    }

    private void EndCall(string reason, bool rejectIfPending = false)
    {
        VoIPMediaSession? session;
        SIPServerUserAgent? pending;

        lock (_lock)
        {
            if (_state == CallState.Idle)
            {
                return;
            }

            session = _mediaSession;
            pending = _pendingCall;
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

        _logger.LogInformation("Call ended: {Reason}", reason);
        CallEnded?.Invoke(reason);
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

        try
        {
            _registration?.Stop();
            _userAgent?.Dispose();
            _transport?.Shutdown();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Shutting down SIP stack failed.");
        }
    }
}
