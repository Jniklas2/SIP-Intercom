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

        public Task<bool> CallAsync(int phonePort, string from)
        {
            var session = new VoIPMediaSession(new MediaEndPoints
            {
                AudioSource = new AudioExtrasSource(new AudioEncoder(), new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence }),
            });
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
}
