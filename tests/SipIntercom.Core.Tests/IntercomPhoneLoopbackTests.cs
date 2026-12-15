using System.Collections.Concurrent;
using System.Net;
using SipIntercom.Core;
using SIPSorcery.Media;
using SIPSorcery.Net;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;

namespace SipIntercom.Core.Tests;

/// <summary>
/// End-to-end tests over the loopback interface: a SIPSorcery user agent plays the door station
/// and calls the <see cref="IntercomPhone"/> directly (no PBX, no registration).
/// </summary>
public class IntercomPhoneLoopbackTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class SilenceMediaFactory : ICallMediaFactory
    {
        public MediaEndPoints CreateMediaEndPoints(IAudioEncoder audioEncoder) => new()
        {
            AudioSource = new AudioExtrasSource(audioEncoder, new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence }),
        };
    }

    /// <summary>Video "decoder" that turns every received frame into a 2x2 picture.</summary>
    private sealed class FakeVideoSink : IVideoSink
    {
        public ConcurrentQueue<byte[]> Frames { get; } = new();
        public event VideoSinkSampleDecodedDelegate? OnVideoSinkDecodedSample;
#pragma warning disable CS0067
        public event VideoSinkSampleDecodedFasterDelegate? OnVideoSinkDecodedSampleFaster;
#pragma warning restore CS0067

        public void GotVideoFrame(IPEndPoint remoteEndPoint, uint timestamp, byte[] payload, VideoFormat format)
        {
            Frames.Enqueue(payload);
            OnVideoSinkDecodedSample?.Invoke(new byte[12], 2, 2, 6, VideoPixelFormatsEnum.Bgr);
        }

        public void GotVideoRtp(IPEndPoint remoteEndPoint, uint ssrc, uint seqnum, uint timestamp, int payloadID, bool marker, byte[] payload) { }
        public List<VideoFormat> GetVideoSinkFormats() => new()
        {
            new VideoFormat(VideoCodecsEnum.H264, 102, VideoFormat.DEFAULT_CLOCK_RATE, "packetization-mode=1;profile-level-id=42e01f"),
        };
        public void SetVideoSinkFormat(VideoFormat videoFormat) { }
        public void RestrictFormats(Func<VideoFormat, bool> filter) { }
        public Task PauseVideoSink() => Task.CompletedTask;
        public Task ResumeVideoSink() => Task.CompletedTask;
        public Task StartVideoSink() => Task.CompletedTask;
        public Task CloseVideoSink() => Task.CompletedTask;
    }

    private sealed class VideoMediaFactory : ICallMediaFactory
    {
        public FakeVideoSink Sink { get; } = new();

        public MediaEndPoints CreateMediaEndPoints(IAudioEncoder audioEncoder) => new()
        {
            AudioSource = new AudioExtrasSource(audioEncoder, new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence }),
            VideoSink = Sink,
        };
    }

/// <summary>Microphone that fails when the call starts (e.g. blocked by Windows privacy settings), but only once.</summary>
    private sealed class MicrophoneFailingOnceFactory : ICallMediaFactory
    {
        private int _calls;

        private sealed class FailingMicrophone : IAudioSource
        {
            private readonly AudioExtrasSource _inner;
            public FailingMicrophone(IAudioEncoder encoder) =>
                _inner = new AudioExtrasSource(encoder, new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence });
            public event EncodedSampleDelegate OnAudioSourceEncodedSample { add => _inner.OnAudioSourceEncodedSample += value; remove => _inner.OnAudioSourceEncodedSample -= value; }
            public event Action<EncodedAudioFrame> OnAudioSourceEncodedFrameReady { add => _inner.OnAudioSourceEncodedFrameReady += value; remove => _inner.OnAudioSourceEncodedFrameReady -= value; }
#pragma warning disable CS0618 // Only forwarded, as the interface requires.
            public event RawAudioSampleDelegate OnAudioSourceRawSample { add => _inner.OnAudioSourceRawSample += value; remove => _inner.OnAudioSourceRawSample -= value; }
#pragma warning restore CS0618
            public event SourceErrorDelegate OnAudioSourceError { add => _inner.OnAudioSourceError += value; remove => _inner.OnAudioSourceError -= value; }
            public Task PauseAudio() => _inner.PauseAudio();
            public Task ResumeAudio() => _inner.ResumeAudio();
            public Task StartAudio() => throw new InvalidOperationException("Mikrofon blockiert");
            public Task CloseAudio() => _inner.CloseAudio();
            public List<AudioFormat> GetAudioSourceFormats() => _inner.GetAudioSourceFormats();
            public void SetAudioSourceFormat(AudioFormat audioFormat) => _inner.SetAudioSourceFormat(audioFormat);
            public void RestrictFormats(Func<AudioFormat, bool> filter) => _inner.RestrictFormats(filter);
            public void ExternalAudioSourceRawSample(AudioSamplingRatesEnum samplingRate, uint durationMilliseconds, short[] sample) =>
                _inner.ExternalAudioSourceRawSample(samplingRate, durationMilliseconds, sample);
            public bool HasEncodedAudioSubscribers() => _inner.HasEncodedAudioSubscribers();
            public bool IsAudioSourcePaused() => _inner.IsAudioSourcePaused();
        }

        public MediaEndPoints CreateMediaEndPoints(IAudioEncoder audioEncoder) => new()
        {
            AudioSource = Interlocked.Increment(ref _calls) == 1
                ? new FailingMicrophone(audioEncoder)
                : new AudioExtrasSource(audioEncoder, new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence }),
        };
    }

    private sealed class FailingMediaFactory : ICallMediaFactory
    {
        public MediaEndPoints CreateMediaEndPoints(IAudioEncoder audioEncoder) =>
            throw new InvalidOperationException("Kein Audiogerät");
    }

    private sealed class DoorStation : IDisposable
    {
        public SIPTransport Transport { get; } = new();
        public SIPUserAgent UserAgent { get; }
        public ConcurrentQueue<byte> RtpTones { get; } = new();
        public ConcurrentQueue<string> InfoBodies { get; } = new();
        public TaskCompletionSource HungUp { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DoorStation()
        {
            Transport.AddSIPChannel(new SIPUDPChannel(new IPEndPoint(IPAddress.Loopback, 0)));
            UserAgent = new SIPUserAgent(Transport, null, true);
            UserAgent.OnDtmfTone += (tone, duration) => RtpTones.Enqueue(tone);
            UserAgent.OnCallHungup += d => HungUp.TrySetResult();
            Transport.SIPTransportRequestReceived += (local, remote, req) =>
            {
                if (req.Method == SIPMethodsEnum.INFO)
                {
                    InfoBodies.Enqueue(req.Body);
                }
                return Task.CompletedTask;
            };
        }

        public VoIPMediaSession? Session { get; private set; }

        /// <param name="h264Fmtp">If set, an H.264 video stream with this fmtp is offered as well.</param>
        public Task<bool> CallAsync(int phonePort, string from, string? h264Fmtp = null)
        {
            var session = new VoIPMediaSession(new MediaEndPoints
            {
                AudioSource = new AudioExtrasSource(new AudioEncoder(), new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence }),
            });
            if (h264Fmtp != null)
            {
                session.addTrack(new MediaStreamTrack(new List<VideoFormat>
                {
                    new(VideoCodecsEnum.H264, 99, VideoFormat.DEFAULT_CLOCK_RATE, h264Fmtp),
                }, MediaStreamStatusEnum.SendOnly));
            }
            Session = session;
            var descriptor = new SIPCallDescriptor(null, null, $"sip:620@127.0.0.1:{phonePort}", from, null, null, null, null,
                SIPCallDirection.Out, SDP.SDP_MIME_CONTENTTYPE, null, null);
            return UserAgent.Call(descriptor, session);
        }

        public void Dispose()
        {
            UserAgent.Dispose();
            Transport.Shutdown();
        }
    }

    private static IntercomConfig Config(DtmfMode mode = DtmfMode.Rfc2833) => new()
    {
        Sip = new SipSettings { Server = "127.0.0.1", Username = "620", LocalPort = 0 },
        Door = new DoorSettings { DtmfCode = "0#", DtmfMode = mode, ToneDurationMs = 100, TonePauseMs = 100 },
    };

    private static async Task<T> WithTimeout<T>(Task<T> task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(Timeout));
        Assert.True(finished == task, "Timed out.");
        return await task;
    }

    private static async Task WithTimeout(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(Timeout));
        Assert.True(finished == task, "Timed out.");
        await task;
    }

    [Fact]
    public async Task Rings_with_name_accepts_sends_door_code_and_hangs_up()
    {
        using var phone = new IntercomPhone(Config(), new SilenceMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.CallEnded += r => ended.TrySetResult(r);
        phone.Start(register: false);

        using var door = new DoorStation();
        var callTask = door.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>");

        var caller = await WithTimeout(incoming.Task);
        Assert.Equal("Haustür", caller.DisplayName);
        Assert.Equal("621", caller.Number);
        Assert.Equal(CallState.Ringing, phone.State);

        Assert.True(await WithTimeout(phone.AcceptAsync()));
        Assert.True(await WithTimeout(callTask));
        Assert.Equal(CallState.InCall, phone.State);

        phone.SetMuted(true);
        Assert.True(phone.IsMuted);

        Assert.True(await WithTimeout(phone.OpenDoorAsync()));
        for (int i = 0; i < 50 && door.RtpTones.Count < 2; i++)
        {
            await Task.Delay(100);
        }
        Assert.Equal(new byte[] { 0, 11 }, door.RtpTones.Distinct().ToArray());

        phone.Hangup();
        await WithTimeout(door.HungUp.Task);
        Assert.Equal(CallState.Idle, phone.State);
        Assert.Equal("Aufgelegt.", await WithTimeout(ended.Task));
    }

    [Fact]
    public async Task Door_station_hanging_up_ends_the_call()
    {
        using var phone = new IntercomPhone(Config(), new SilenceMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.CallEnded += r => ended.TrySetResult(r);
        phone.Start(register: false);

        using var door = new DoorStation();
        var callTask = door.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>");
        await WithTimeout(incoming.Task);
        Assert.True(await WithTimeout(phone.AcceptAsync()));
        Assert.True(await WithTimeout(callTask));

        door.UserAgent.Hangup();

        Assert.Equal("Die Sprechstelle hat aufgelegt.", await WithTimeout(ended.Task));
        Assert.Equal(CallState.Idle, phone.State);
    }

    [Fact]
    public async Task Sends_door_code_via_sip_info()
    {
        using var phone = new IntercomPhone(Config(DtmfMode.Info), new SilenceMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.Start(register: false);

        using var door = new DoorStation();
        var callTask = door.CallAsync(phone.LocalSipPort, "<sip:622@127.0.0.1>");

        var caller = await WithTimeout(incoming.Task);
        Assert.Equal("622", caller.DisplayName);

        Assert.True(await WithTimeout(phone.AcceptAsync()));
        Assert.True(await WithTimeout(callTask));
        Assert.True(await WithTimeout(phone.OpenDoorAsync()));

        Assert.Equal(new[] { "Signal=0\r\nDuration=100\r\n", "Signal=#\r\nDuration=100\r\n" }, door.InfoBodies.ToArray());
    }

    [Fact]
    public async Task Reject_declines_the_call()
    {
        using var phone = new IntercomPhone(Config(), new SilenceMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.Start(register: false);

        using var door = new DoorStation();
        var callTask = door.CallAsync(phone.LocalSipPort, "\"Tor\" <sip:623@127.0.0.1>");
        await WithTimeout(incoming.Task);

        phone.Reject();

        Assert.False(await WithTimeout(callTask));
        Assert.Equal(CallState.Idle, phone.State);
    }

    [Fact]
    public async Task Do_not_disturb_rejects_calls_in_reject_mode_only()
    {
        using var phone = new IntercomPhone(Config(), new SilenceMediaFactory());
        var dnd = new DoNotDisturb();
        dnd.Configure(new DoNotDisturbSettings { Mode = DoNotDisturbMode.Reject });
        dnd.EnableUntilOff();
        phone.DoNotDisturb = dnd;
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.Start(register: false);

        using (var door = new DoorStation())
        {
            Assert.False(await WithTimeout(door.CallAsync(phone.LocalSipPort, "\"Tor\" <sip:623@127.0.0.1>")));
        }
        Assert.False(incoming.Task.IsCompleted);
        Assert.Equal(CallState.Idle, phone.State);

        // Silent: the call rings as usual (the screen leaves out the ringtone).
        dnd.Configure(new DoNotDisturbSettings { Mode = DoNotDisturbMode.Silent });
        using var second = new DoorStation();
        _ = second.CallAsync(phone.LocalSipPort, "\"Tor\" <sip:623@127.0.0.1>");
        await WithTimeout(incoming.Task);
        Assert.Equal(CallState.Ringing, phone.State);
    }

    [Fact]
    public async Task Caller_cancelling_ends_the_ringing()
    {
        using var phone = new IntercomPhone(Config(), new SilenceMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.CallEnded += r => ended.TrySetResult(r);
        phone.Start(register: false);

        using var door = new DoorStation();
        _ = door.CallAsync(phone.LocalSipPort, "\"Tor\" <sip:623@127.0.0.1>");
        await WithTimeout(incoming.Task);

        door.UserAgent.Cancel();

        Assert.Equal("Die Sprechstelle hat aufgelegt.", await WithTimeout(ended.Task));
        Assert.Equal(CallState.Idle, phone.State);
    }

    [Fact]
    public async Task Second_door_station_gets_busy_while_first_rings()
    {
        using var phone = new IntercomPhone(Config(), new SilenceMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.Start(register: false);

        using var first = new DoorStation();
        _ = first.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>");
        await WithTimeout(incoming.Task);

        using var second = new DoorStation();
        Assert.False(await WithTimeout(second.CallAsync(phone.LocalSipPort, "\"Tor\" <sip:622@127.0.0.1>")));

        Assert.Equal(CallState.Ringing, phone.State);
        Assert.Equal("Haustür", phone.Caller?.DisplayName);
    }

    [Fact]
    public async Task Failing_media_devices_end_the_call_instead_of_hanging()
    {
        using var phone = new IntercomPhone(Config(), new FailingMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.CallEnded += r => ended.TrySetResult(r);
        phone.Start(register: false);

        using var door = new DoorStation();
        var callTask = door.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>");
        await WithTimeout(incoming.Task);

        Assert.False(await WithTimeout(phone.AcceptAsync()));
        Assert.Contains("Kein Audiogerät", await WithTimeout(ended.Task));
        Assert.False(await WithTimeout(callTask));
        Assert.Equal(CallState.Idle, phone.State);
    }

    // A tiny H.264 access unit (SPS, PPS, IDR); its content does not matter for the fake decoder.
    private static readonly byte[] KeyFrame = { 0, 0, 0, 1, 0x67, 0x42, 0, 0x1F, 0, 0, 0, 1, 0x68, 0xCE, 0x3C, 0x80, 0, 0, 0, 1, 0x65, 0x88, 0x84, 0x00 };

    [Theory]
    [InlineData("packetization-mode=1")]
    [InlineData("profile-level-id=42801F;packetization-mode=0")] // Was answered without video before.
    [InlineData("")]
    public async Task Video_from_the_door_station_reaches_the_window(string fmtp)
    {
        var media = new VideoMediaFactory();
        using var phone = new IntercomPhone(Config(), media);
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var picture = new TaskCompletionSource<VideoFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        var playing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.VideoFrameReceived += f => picture.TrySetResult(f);
        phone.VideoStatusChanged += s => { if (s == VideoStatus.Playing) playing.TrySetResult(); };
        phone.Start(register: false);

        using var door = new DoorStation();
        var callTask = door.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>", fmtp);
        await WithTimeout(incoming.Task);
        Assert.True(await WithTimeout(phone.AcceptAsync()));
        Assert.True(await WithTimeout(callTask));
        Assert.True(door.Session!.HasVideo);

        var send = Task.Run(async () =>
        {
            while (!picture.Task.IsCompleted)
            {
                door.Session.SendVideo(3000, KeyFrame);
                await Task.Delay(50);
            }
        });

        var frame = await WithTimeout(picture.Task);
        await WithTimeout(playing.Task);
        await send;
        Assert.Equal(2, frame.Width);
        Assert.True(media.Sink.Frames.TryPeek(out var received));
        Assert.Equal(new[] { 7, 8, 5 }, VideoSdp.GetH264NalTypes(received));
    }

    [Fact]
    public async Task Call_without_video_reports_it_instead_of_waiting()
    {
        using var phone = new IntercomPhone(Config(), new VideoMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var status = new TaskCompletionSource<VideoStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.VideoStatusChanged += s => status.TrySetResult(s);
        phone.Start(register: false);

        using var door = new DoorStation();
        var callTask = door.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>");
        await WithTimeout(incoming.Task);
        Assert.True(await WithTimeout(phone.AcceptAsync()));
        Assert.True(await WithTimeout(callTask));

        Assert.Equal(VideoStatus.NotNegotiated, await WithTimeout(status.Task));
    }

    [Fact]
    public async Task Missing_video_packets_are_reported_and_key_frames_requested()
    {
        using var phone = new IntercomPhone(Config(), new VideoMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var noData = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.VideoStatusChanged += s => { if (s == VideoStatus.NoData) noData.TrySetResult(); };
        phone.Start(register: false);

        using var door = new DoorStation();
        var callTask = door.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>", "packetization-mode=1");
        await WithTimeout(incoming.Task);
        Assert.True(await WithTimeout(phone.AcceptAsync()));
        Assert.True(await WithTimeout(callTask));

        await WithTimeout(noData.Task);
        Assert.Contains(door.InfoBodies, b => b.Contains("picture_fast_update"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_second_call_can_be_answered_after_the_first_one(bool localHangup, bool withVideo)
    {
        using var phone = new IntercomPhone(Config(), withVideo ? new VideoMediaFactory() : new SilenceMediaFactory());
        phone.Start(register: false);

        for (int call = 1; call <= 3; call++)
        {
            var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<CallerInfo> onIncoming = c => incoming.TrySetResult(c);
            Action<string> onEnded = r => ended.TrySetResult(r);
            phone.IncomingCall += onIncoming;
            phone.CallEnded += onEnded;

            using var door = new DoorStation();
            var callTask = door.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>", withVideo ? "packetization-mode=0" : null);
            await WithTimeout(incoming.Task);
            Assert.True(await WithTimeout(phone.AcceptAsync()), $"Call {call} could not be answered.");
            Assert.True(await WithTimeout(callTask), $"Call {call} was not established.");

            if (localHangup)
            {
                phone.Hangup();
                await WithTimeout(door.HungUp.Task);
            }
            else
            {
                door.UserAgent.Hangup();
            }

            await WithTimeout(ended.Task);
            Assert.Equal(CallState.Idle, phone.State);
            phone.IncomingCall -= onIncoming;
            phone.CallEnded -= onEnded;
        }
    }

    [Fact]
    public async Task A_call_that_failed_after_answering_does_not_block_the_next_one()
    {
        using var phone = new IntercomPhone(Config(), new MicrophoneFailingOnceFactory());
        phone.Start(register: false);

        // First call: the 200 OK goes out, then starting the microphone fails.
        var firstIncoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<CallerInfo> onFirst = c => firstIncoming.TrySetResult(c);
        phone.IncomingCall += onFirst;
        using var first = new DoorStation();
        var firstCall = first.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>");
        await WithTimeout(firstIncoming.Task);
        Assert.False(await WithTimeout(phone.AcceptAsync()));
        Assert.Equal(CallState.Idle, phone.State);
        await WithTimeout(firstCall);
        await WithTimeout(first.HungUp.Task); // The door station must not stay in the call.
        phone.IncomingCall -= onFirst;

        // Second call must ring and work normally.
        var secondIncoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => secondIncoming.TrySetResult(c);
        using var second = new DoorStation();
        var secondCall = second.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>");
        await WithTimeout(secondIncoming.Task);
        Assert.True(await WithTimeout(phone.AcceptAsync()));
        Assert.True(await WithTimeout(secondCall));
        Assert.Equal(CallState.InCall, phone.State);
    }

    [Fact]
    public async Task Video_port_sends_keep_alive_so_firewalls_let_the_video_in()
    {
        using var phone = new IntercomPhone(Config(), new VideoMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.Start(register: false);

        using var door = new DoorStation();
        var callTask = door.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>", "packetization-mode=1");
        await WithTimeout(incoming.Task);

        // SIPSorcery itself drops datagrams this short before any event, so the send is checked on the phone side.
        var keepAlive = new TaskCompletionSource<(IPEndPoint, System.Net.Sockets.SocketError)>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.VideoKeepAliveSent += (destination, result) => keepAlive.TrySetResult((destination, result));

        Assert.True(await WithTimeout(phone.AcceptAsync()));
        Assert.True(await WithTimeout(callTask));

        var (sentTo, sendResult) = await WithTimeout(keepAlive.Task);
        Assert.Equal(System.Net.Sockets.SocketError.Success, sendResult);
        Assert.Equal(door.Session!.VideoStream.GetRTPChannel().RTPPort, sentTo.Port);
    }

    [Fact]
    public async Task Answers_like_a_classic_sip_phone()
    {
        using var phone = new IntercomPhone(Config(), new VideoMediaFactory());
        var incoming = new TaskCompletionSource<CallerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        phone.IncomingCall += c => incoming.TrySetResult(c);
        phone.Start(register: false);

        using var door = new DoorStation();
        var responses = new ConcurrentQueue<SIPResponse>();
        door.Transport.SIPResponseInTraceEvent += (local, remote, response) => responses.Enqueue(response);
        var callTask = door.CallAsync(phone.LocalSipPort, "\"Haustür\" <sip:621@127.0.0.1>", "packetization-mode=1");
        await WithTimeout(incoming.Task);
        Assert.True(await WithTimeout(phone.AcceptAsync()));
        Assert.True(await WithTimeout(callTask));

        var ringing = Assert.Single(responses, r => r.Status == SIPResponseStatusCodesEnum.Ringing);
        Assert.DoesNotContain(SIPExtensions.Prack, ringing.Header.RequiredExtensions);
        var ok = responses.First(r => r.Status == SIPResponseStatusCodesEnum.Ok && r.Header.CSeqMethod == SIPMethodsEnum.INVITE);
        Assert.DoesNotContain("a=ssrc", ok.Body);
        Assert.DoesNotContain("100rel", ok.Header.Supported ?? "");
        Assert.Contains("m=video", ok.Body);
        Assert.Contains("a=recvonly", ok.Body);
    }

    [Fact]
    public async Task Sends_udp_keep_alives_to_the_pbx()
    {
        using var pbx = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var config = Config();
        config.Sip.Port = ((IPEndPoint)pbx.Client.LocalEndPoint!).Port;
        config.Sip.KeepAliveSeconds = 1;

        using var phone = new IntercomPhone(config, new SilenceMediaFactory());
        phone.Start(register: false);

        var received = pbx.ReceiveAsync();
        var datagram = await WithTimeout(received);
        Assert.Equal("\r\n\r\n", System.Text.Encoding.ASCII.GetString(datagram.Buffer));
        Assert.Equal(phone.LocalSipPort, datagram.RemoteEndPoint.Port);
    }
}
