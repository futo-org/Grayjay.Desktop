using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Grayjay.Desktop.POC;

namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>Answers AirPlay receivers' NTP-style clock-sync requests over UDP.</summary>
internal sealed class AirPlayTimingResponder : IDisposable
{
    private const int PacketSize = 32;
    private const long NtpEpochOffsetSeconds = 2208988800L; // 1900-01-01 to 1970-01-01

    private static readonly long BaseEpochNanos = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
    private static readonly long BaseTimestamp = Stopwatch.GetTimestamp();
    private static readonly double NanosPerTick = 1_000_000_000.0 / Stopwatch.Frequency;

    private readonly UdpClient _udp;
    private readonly IPAddress _receiverAddress;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public int Port { get; }

    private AirPlayTimingResponder(UdpClient udp, IPAddress receiverAddress)
    {
        _udp = udp;
        _receiverAddress = receiverAddress;
        Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public static AirPlayTimingResponder? TryCreate(string localAddress, string remoteAddress)
    {
        try
        {
            if (!IPAddress.TryParse(localAddress, out var localIp) || !IPAddress.TryParse(remoteAddress, out var remoteIp))
                return null;
            localIp = Normalize(localIp);
            remoteIp = Normalize(remoteIp);
            var udp = new UdpClient(new IPEndPoint(localIp, 0));
            return new AirPlayTimingResponder(udp, remoteIp);
        }
        catch (Exception ex)
        {
            Logger.w(nameof(AirPlayTimingResponder), $"Could not start AirPlay timing responder: {ex.Message}");
            return null;
        }
    }

    private static IPAddress Normalize(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>Pokes the receiver's timing port so a stateful firewall lets its requests back in.</summary>
    public void Reach(int receiverTimingPort)
    {
        if (receiverTimingPort <= 0 || receiverTimingPort > 65535)
            return;
        var request = new byte[PacketSize];
        request[0] = 0x80;
        request[1] = 0xD2;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), 7);
        BinaryPrimitives.WriteUInt64BigEndian(request.AsSpan(24), NtpNow());
        try
        {
            _udp.Send(request, request.Length, new IPEndPoint(_receiverAddress, receiverTimingPort));
        }
        catch { }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udp.ReceiveAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            var request = result.Buffer;
            if (request.Length < PacketSize)
                continue;
            if (!Normalize(result.RemoteEndPoint.Address).Equals(_receiverAddress))
                continue;

            var now = NtpNow();
            var reply = new byte[PacketSize];
            reply[0] = request[0];
            reply[1] = 0xD3;
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), 7);
            Buffer.BlockCopy(request, 24, reply, 8, 8);
            BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(16), now);
            BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(24), now);
            try
            {
                _udp.Send(reply, reply.Length, result.RemoteEndPoint);
            }
            catch { }
        }
    }

    private static ulong NtpNow()
    {
        var elapsedNanos = (long)((Stopwatch.GetTimestamp() - BaseTimestamp) * NanosPerTick);
        var epochNanos = BaseEpochNanos + elapsedNanos;
        var seconds = (uint)(epochNanos / 1_000_000_000L + NtpEpochOffsetSeconds);
        var fractionNanos = (ulong)(epochNanos % 1_000_000_000L);
        var fraction = (uint)((fractionNanos << 32) / 1_000_000_000UL);
        return ((ulong)seconds << 32) | fraction;
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _udp.Dispose(); } catch { }
        try { _loop.Wait(100); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
