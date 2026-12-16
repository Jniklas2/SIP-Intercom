using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace SipIntercom.Core;

/// <summary>
/// Minimal SNTP client (RFC 4330): asks a time server once and returns how far the own clock is off.
/// </summary>
public static class SntpClient
{
    private static readonly DateTimeOffset NtpEpoch = new(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Asks <paramref name="host"/> and returns the correction to add to the local clock.</summary>
    public static async Task<TimeSpan> QueryOffsetAsync(string host, TimeSpan timeout, CancellationToken ct,
        int port = 123, Func<DateTimeOffset>? clock = null)
    {
        clock ??= () => DateTimeOffset.UtcNow;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var token = timeoutCts.Token;

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, token);
            var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.First();
            using var udp = new UdpClient(address.AddressFamily);
            udp.Connect(address, port);

            var request = new byte[48];
            request[0] = 0x23; // version 4, client
            var sent = clock();
            WriteTimestamp(request.AsSpan(40), sent);
            await udp.SendAsync(request, token);
            var reply = await udp.ReceiveAsync(token);
            var received = clock();
            return ParseOffset(reply.Buffer, sent, received);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Keine Antwort vom Zeitserver {host}.");
        }
    }

    /// <summary>Offset from a server reply: ((T2 − T1) + (T3 − T4)) / 2.</summary>
    public static TimeSpan ParseOffset(byte[] reply, DateTimeOffset sent, DateTimeOffset received)
    {
        if (reply.Length < 48) throw new FormatException("Antwort des Zeitservers zu kurz.");
        int mode = reply[0] & 0x7;
        int stratum = reply[1];
        if (mode is not (4 or 5)) throw new FormatException("Antwort ist keine Server-Antwort.");
        if (stratum == 0) throw new FormatException("Zeitserver nicht synchron (Kiss-o'-Death).");
        var serverReceived = ReadTimestamp(reply.AsSpan(32));
        var serverSent = ReadTimestamp(reply.AsSpan(40));
        if (serverSent == NtpEpoch) throw new FormatException("Zeitserver lieferte keine Zeit.");
        return ((serverReceived - sent) + (serverSent - received)) / 2;
    }

    public static DateTimeOffset ReadTimestamp(ReadOnlySpan<byte> data)
    {
        uint seconds = BinaryPrimitives.ReadUInt32BigEndian(data);
        uint fraction = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        // Era 1 starts in 2036: small values mean after the wrap-around.
        var era = (seconds & 0x80000000) == 0 ? TimeSpan.FromSeconds(4294967296d) : TimeSpan.Zero;
        return NtpEpoch + era + TimeSpan.FromSeconds(seconds) + TimeSpan.FromTicks((long)(fraction * (double)TimeSpan.TicksPerSecond / 4294967296d));
    }

    public static void WriteTimestamp(Span<byte> data, DateTimeOffset time)
    {
        var since = time - NtpEpoch;
        double total = since.TotalSeconds;
        ulong seconds = (ulong)Math.Floor(total);
        uint fraction = (uint)((total - seconds) * 4294967296d);
        BinaryPrimitives.WriteUInt32BigEndian(data, (uint)seconds);
        BinaryPrimitives.WriteUInt32BigEndian(data[4..], fraction);
    }
}
