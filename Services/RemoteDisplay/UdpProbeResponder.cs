using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

/// <summary>
/// Answers a phone's broadcast "MICASTATS?" with this PC's id, name and port — discovery for
/// networks or phones where mDNS does not get through. Says nothing to any other datagram, and
/// at most <see cref="MaxRepliesPerSecond"/> times a second, so it cannot be used to amplify traffic.
/// </summary>
public sealed class UdpProbeResponder(int port, Func<byte[]> answer) : IDisposable
{
    public const int MaxRepliesPerSecond = 10;

    private static readonly byte[] Probe = Encoding.ASCII.GetBytes(DisplayProtocol.ProbeText);
    private readonly CancellationTokenSource _stop = new();
    private UdpClient? _udp;
    private long _windowStart;
    private int _repliesInWindow;

    public void Start()
    {
        var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
        _udp = udp;
        _ = Task.Run(ListenAsync);
    }

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await _udp!.ReceiveAsync(_stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; } // e.g. ICMP port unreachable from an earlier reply
            if (!received.Buffer.AsSpan().SequenceEqual(Probe) || !TakeReplySlot()) continue;
            try { await _udp.SendAsync(answer(), received.RemoteEndPoint, _stop.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private bool TakeReplySlot()
    {
        long now = Environment.TickCount64;
        if (now - _windowStart >= 1000)
        {
            _windowStart = now;
            _repliesInWindow = 0;
        }
        return ++_repliesInWindow <= MaxRepliesPerSecond;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _udp?.Dispose();
        _stop.Dispose();
    }
}
