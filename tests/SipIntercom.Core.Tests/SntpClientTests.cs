using System.Net;
using System.Net.Sockets;
using SipIntercom.Core;

namespace SipIntercom.Core.Tests;

public class SntpClientTests
{
    [Theory]
    [InlineData("2026-12-16T12:00:00.250Z")]
    [InlineData("2040-03-01T08:30:00Z")] // after the NTP era wrap in 2036
    public void Timestamps_round_trip(string text)
    {
        var time = DateTimeOffset.Parse(text);
        var buffer = new byte[8];
        SntpClient.WriteTimestamp(buffer, time);
        Assert.InRange((SntpClient.ReadTimestamp(buffer) - time).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Finds_how_far_the_clock_is_off()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var serverTask = Task.Run(async () =>
        {
            var request = await server.ReceiveAsync();
            var reply = new byte[48];
            reply[0] = 0x24; // version 4, server
            reply[1] = 2;
            var now = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(90);
            SntpClient.WriteTimestamp(reply.AsSpan(32), now);
            SntpClient.WriteTimestamp(reply.AsSpan(40), now);
            await server.SendAsync(reply, request.RemoteEndPoint);
        });

        var offset = await SntpClient.QueryOffsetAsync("127.0.0.1", TimeSpan.FromSeconds(5), CancellationToken.None, port);
        await serverTask;

        Assert.InRange(offset, TimeSpan.FromMinutes(90) - TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(90) + TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Rejects_unsynchronised_servers()
    {
        var reply = new byte[48];
        reply[0] = 0x24;
        Assert.Throws<FormatException>(() => SntpClient.ParseOffset(reply, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Gives_up_after_the_timeout()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
        await Assert.ThrowsAsync<TimeoutException>(() =>
            SntpClient.QueryOffsetAsync("127.0.0.1", TimeSpan.FromMilliseconds(300), CancellationToken.None, port));
    }
}
