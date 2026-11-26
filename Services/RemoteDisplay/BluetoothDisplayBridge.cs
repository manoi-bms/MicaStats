using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

/// <summary>
/// Accepts incoming Bluetooth RFCOMM streams from paired phones/tablets so <see cref="DisplayServer"/>
/// can run the exact same TLS + certificate-pinned protocol over Bluetooth when USB and Wi-Fi are unavailable.
/// </summary>
public interface IBluetoothDisplayListener : IDisposable
{
    bool IsListening { get; }
    event Action? Changed;
    void Start(Action<Stream, Action, string> acceptClient);
}

public sealed class WindowsBluetoothDisplayListener : IBluetoothDisplayListener
{
    /// <summary>Dedicated SDP service UUID for MicaStats Display over Bluetooth RFCOMM.</summary>
    public static readonly Guid ServiceUuid = new("eb8cac5f-4761-5000-8000-00805f9b34fb");

    private const ushort AfBth = 32;
    private const int SockStream = 1;
    private const int BthProtoRfcomm = 3;
    private const uint BtPortAny = 0xFFFFFFFF;
    private const uint NsBth = 16;
    private const int RnrServiceRegister = 0;
    private const int RnrServiceDelete = 2;
    private static readonly nint InvalidSocket = -1;

    private readonly TimeSpan _retryInterval;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private Action<Stream, Action, string>? _acceptClient;
    private nint _listenSocket = InvalidSocket;
    private SockAddrBth _boundAddr;
    private bool _sdpRegistered;
    private volatile bool _listening;
    private Task? _loop;

    public WindowsBluetoothDisplayListener(TimeSpan? retryInterval = null)
    {
        _retryInterval = retryInterval ?? TimeSpan.FromSeconds(10);
    }

    public bool IsListening => _listening;

    public event Action? Changed;

    public void Start(Action<Stream, Action, string> acceptClient)
    {
        _acceptClient = acceptClient ?? throw new ArgumentNullException(nameof(acceptClient));
        _loop ??= Task.Run(RunLoopAsync);
    }

    private async Task RunLoopAsync()
    {
        EnsureWinsockInitialized();
        while (!_stop.IsCancellationRequested)
        {
            if (TryOpenListener())
            {
                SetListening(true);
                AcceptUntilClosed();
                CloseListener();
                SetListening(false);
            }

            try
            {
                await Task.Delay(_retryInterval, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private bool TryOpenListener()
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return false;
            nint sock = socket(AfBth, SockStream, BthProtoRfcomm);
            if (sock == InvalidSocket) return false;

            var addr = new SockAddrBth
            {
                AddressFamily = AfBth,
                BtAddr = 0,
                ServiceClassId = Guid.Empty,
                Port = BtPortAny,
            };
            int addrLen = Marshal.SizeOf<SockAddrBth>();
            if (bind(sock, ref addr, addrLen) != 0)
            {
                closesocket(sock);
                return false;
            }

            if (getsockname(sock, ref addr, ref addrLen) != 0)
            {
                closesocket(sock);
                return false;
            }

            if (listen(sock, 4) != 0)
            {
                closesocket(sock);
                return false;
            }

            _listenSocket = sock;
            _boundAddr = addr;
            _sdpRegistered = TryUpdateSdpRecord(addr, RnrServiceRegister);
            return true;
        }
    }

    private void AcceptUntilClosed()
    {
        while (!_stop.IsCancellationRequested)
        {
            nint listenSock;
            lock (_gate) listenSock = _listenSocket;
            if (listenSock == InvalidSocket) return;

            var remote = new SockAddrBth();
            int remoteLen = Marshal.SizeOf<SockAddrBth>();
            nint client = accept(listenSock, ref remote, ref remoteLen);
            if (client == InvalidSocket)
                return;

            if (_stop.IsCancellationRequested)
            {
                closesocket(client);
                return;
            }

            string sender = $"bt:{remote.BtAddr:X12}";
            var stream = new RfcommWinsockStream(client);
            _acceptClient?.Invoke(stream, stream.CloseSocket, sender);
        }
    }

    private void CloseListener()
    {
        lock (_gate)
        {
            if (_sdpRegistered)
            {
                TryUpdateSdpRecord(_boundAddr, RnrServiceDelete);
                _sdpRegistered = false;
            }
            if (_listenSocket != InvalidSocket)
            {
                closesocket(_listenSocket);
                _listenSocket = InvalidSocket;
            }
        }
    }

    private void SetListening(bool value)
    {
        if (_listening == value) return;
        _listening = value;
        Changed?.Invoke();
    }

    private static bool TryUpdateSdpRecord(SockAddrBth bound, int operation)
    {
        nint addrPtr = IntPtr.Zero;
        nint csAddrPtr = IntPtr.Zero;
        nint guidPtr = IntPtr.Zero;
        nint namePtr = IntPtr.Zero;
        try
        {
            int addrSize = Marshal.SizeOf<SockAddrBth>();
            addrPtr = Marshal.AllocHGlobal(addrSize);
            Marshal.StructureToPtr(bound, addrPtr, false);

            var csAddr = new CsAddrInfo
            {
                LocalAddr = new SocketAddressNative { Sockaddr = addrPtr, SockaddrLength = addrSize },
                RemoteAddr = new SocketAddressNative { Sockaddr = addrPtr, SockaddrLength = addrSize },
                SocketType = SockStream,
                Protocol = BthProtoRfcomm,
            };
            csAddrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<CsAddrInfo>());
            Marshal.StructureToPtr(csAddr, csAddrPtr, false);

            Guid serviceGuid = ServiceUuid;
            guidPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
            Marshal.StructureToPtr(serviceGuid, guidPtr, false);

            namePtr = Marshal.StringToHGlobalUni("MicaStats Display");

            var querySet = new WsaQuerySetW
            {
                Size = (uint)Marshal.SizeOf<WsaQuerySetW>(),
                ServiceInstanceName = namePtr,
                ServiceClassId = guidPtr,
                NameSpace = NsBth,
                NumberOfCsAddrs = 1,
                CsBuffer = csAddrPtr,
            };

            return WSASetServiceW(ref querySet, operation, 0) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (namePtr != IntPtr.Zero) Marshal.FreeHGlobal(namePtr);
            if (guidPtr != IntPtr.Zero) Marshal.FreeHGlobal(guidPtr);
            if (csAddrPtr != IntPtr.Zero) Marshal.FreeHGlobal(csAddrPtr);
            if (addrPtr != IntPtr.Zero) Marshal.FreeHGlobal(addrPtr);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        CloseListener();
        SetListening(false);
        _stop.Dispose();
    }

    private static void EnsureWinsockInitialized()
    {
        try { _ = WSAStartup(0x0202, out _); }
        catch { }
    }

    /// <summary>Minimal <see cref="Stream"/> over a connected Winsock RFCOMM handle so <c>SslStream</c> works directly.</summary>
    private sealed class RfcommWinsockStream(nint handle) : Stream
    {
        private nint _socket = handle;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void CloseSocket()
        {
            nint sock = Interlocked.Exchange(ref _socket, InvalidSocket);
            if (sock != InvalidSocket)
            {
                try { shutdown(sock, 2); } catch { }
                try { closesocket(sock); } catch { }
            }
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if ((uint)offset > (uint)buffer.Length || (uint)count > (uint)(buffer.Length - offset))
                throw new ArgumentOutOfRangeException(nameof(count));
            if (count == 0) return 0;

            nint sock = Volatile.Read(ref _socket);
            if (sock == InvalidSocket) throw new ObjectDisposedException(nameof(RfcommWinsockStream));

            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                int received = recv(sock, pin.AddrOfPinnedObject() + offset, count, 0);
                if (received < 0) throw new IOException($"Bluetooth RFCOMM recv failed ({WSAGetLastError()}).");
                return received;
            }
            finally
            {
                pin.Free();
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if ((uint)offset > (uint)buffer.Length || (uint)count > (uint)(buffer.Length - offset))
                throw new ArgumentOutOfRangeException(nameof(count));
            if (count == 0) return;

            nint sock = Volatile.Read(ref _socket);
            if (sock == InvalidSocket) throw new ObjectDisposedException(nameof(RfcommWinsockStream));

            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                nint basePtr = pin.AddrOfPinnedObject() + offset;
                int remaining = count;
                int pos = 0;
                while (remaining > 0)
                {
                    int sent = send(sock, basePtr + pos, remaining, 0);
                    if (sent <= 0) throw new IOException($"Bluetooth RFCOMM send failed ({WSAGetLastError()}).");
                    pos += sent;
                    remaining -= sent;
                }
            }
            finally
            {
                pin.Free();
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.Run(() => Read(buffer, offset, count), cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Task.Run(() =>
            {
                byte[] temp = new byte[buffer.Length];
                int n = Read(temp, 0, temp.Length);
                if (n > 0) temp.AsSpan(0, n).CopyTo(buffer.Span);
                return n;
            }, cancellationToken));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.Run(() => Write(buffer, offset, count), cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Task.Run(() =>
            {
                byte[] temp = buffer.ToArray();
                Write(temp, 0, temp.Length);
            }, cancellationToken));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            CloseSocket();
            base.Dispose(disposing);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SockAddrBth
    {
        public ushort AddressFamily;
        public ulong BtAddr;
        public Guid ServiceClassId;
        public uint Port;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SocketAddressNative
    {
        public nint Sockaddr;
        public int SockaddrLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CsAddrInfo
    {
        public SocketAddressNative LocalAddr;
        public SocketAddressNative RemoteAddr;
        public int SocketType;
        public int Protocol;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WsaQuerySetW
    {
        public uint Size;
        public nint ServiceInstanceName;
        public nint ServiceClassId;
        public nint Version;
        public nint Comment;
        public uint NameSpace;
        public nint NSProviderId;
        public nint Context;
        public uint NumberOfProtocols;
        public nint AfpProtocols;
        public nint QueryString;
        public uint NumberOfCsAddrs;
        public nint CsBuffer;
        public uint OutputFlags;
        public nint Blob;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WsaData
    {
        public ushort Version;
        public ushort HighVersion;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 408)]
        public byte[] Padding;
    }

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int WSAStartup(ushort versionRequested, out WsaData wsaData);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern nint socket(int af, int type, int protocol);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int bind(nint s, ref SockAddrBth addr, int namelen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int getsockname(nint s, ref SockAddrBth addr, ref int namelen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int listen(nint s, int backlog);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern nint accept(nint s, ref SockAddrBth addr, ref int addrlen);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int recv(nint s, nint buf, int len, int flags);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int send(nint s, nint buf, int len, int flags);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int shutdown(nint s, int how);

    [DllImport("ws2_32.dll", SetLastError = true)]
    private static extern int closesocket(nint s);

    [DllImport("ws2_32.dll")]
    private static extern int WSAGetLastError();

    [DllImport("ws2_32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WSASetServiceW(ref WsaQuerySetW regInfo, int essOperation, uint dwControlFlags);
}
