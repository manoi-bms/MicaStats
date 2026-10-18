using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Services.Diagnostics;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

public sealed record DisplayServerOptions(IPAddress Bind, int Port, X509Certificate2 Certificate, string PcId, string PcName, int MaxClients = 4)
{
    public TimeSpan HelloTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public int HistorySamples { get; init; } = 60;
}

/// <summary>
/// The TLS server display devices connect to. Read-only: phones can say hello and enter a pairing
/// code, nothing else. Publishing never waits on a phone — each one has its own writer and keeps
/// only the newest snapshot, so a phone that stops reading costs one snapshot of memory and is
/// dropped when a write times out.
/// </summary>
public sealed class DisplayServer : IAsyncDisposable
{
    private readonly DisplayServerOptions _options;
    private readonly DisplayTrust _trust;
    private readonly DisplayPairing _pairing;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly List<Client> _clients = new();
    private readonly Queue<DisplaySnapshot> _history = new();
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;

    public DisplayServer(DisplayServerOptions options, DisplayTrust trust, DisplayPairing pairing, TimeProvider clock)
    {
        _options = options;
        _trust = trust;
        _pairing = pairing;
        _clock = clock;
        _trust.Removed += Disconnect;
    }

    /// <summary>Raised when a phone connects, pairs or leaves.</summary>
    public event Action? Changed;

    /// <summary>The port actually bound (useful when asked for port 0).</summary>
    public int Port { get; private set; }

    public int ConnectedCount
    {
        get { lock (_gate) return _clients.Count(c => c.Live); }
    }

    public IReadOnlyList<string> ConnectedNames
    {
        get { lock (_gate) return _clients.Where(c => c.Live).Select(c => c.DeviceName).ToArray(); }
    }

    public bool AnyWantsProcesses
    {
        get { lock (_gate) return _clients.Any(c => c.Live && c.WantsProcesses); }
    }

    public Task StartAsync()
    {
        var listener = new TcpListener(_options.Bind, _options.Port);
        listener.Start();
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
        return Task.CompletedTask;
    }

    public void Publish(DisplaySnapshot snapshot)
    {
        byte[] line = DisplayProtocol.Encode(DisplayProtocol.Snapshot(snapshot));
        Client[] live;
        lock (_gate)
        {
            _history.Enqueue(snapshot);
            while (_history.Count > _options.HistorySamples) _history.Dequeue();
            live = _clients.Where(c => c.Live).ToArray();
        }
        foreach (var client in live) client.Offer(snapshot: line);
    }

    public void PublishAlert(AlertEvent alert)
    {
        byte[] line = DisplayProtocol.Encode(DisplayProtocol.Alert(alert.Rule.Label, alert.Detail, new DateTimeOffset(alert.At)));
        foreach (var client in LiveClients()) client.Offer(alert: line);
    }

    public void PublishProcesses(IReadOnlyList<DisplayProcess> top)
    {
        byte[] line = DisplayProtocol.Encode(DisplayProtocol.Processes(top));
        foreach (var client in LiveClients().Where(c => c.WantsProcesses)) client.Offer(processes: line);
    }

    /// <summary>Drops a device at once, for example after the owner removed it.</summary>
    public void Disconnect(string deviceId)
    {
        Client[] matches;
        lock (_gate) matches = _clients.Where(c => c.DeviceId == deviceId).ToArray();
        foreach (var client in matches) client.Close();
    }

    public async Task StopAsync()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        try { _listener?.Stop(); } catch (SocketException) { }
        Client[] all;
        lock (_gate) all = _clients.ToArray();
        foreach (var client in all) client.Close();
        if (_acceptLoop != null) await _acceptLoop.ConfigureAwait(false);
        await Task.WhenAll(all.Select(c => c.Done)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _trust.Removed -= Disconnect;
        await StopAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    private Client[] LiveClients()
    {
        lock (_gate) return _clients.Where(c => c.Live).ToArray();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await _listener!.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); }
            catch (Exception) when (_stop.IsCancellationRequested) { return; }
            catch (SocketException) { continue; }
            var client = new Client(this, tcp);
            lock (_gate) _clients.Add(client);
            client.Done = Task.Run(() => client.RunAsync());
        }
    }

    private void Remove(Client client)
    {
        bool wasLive;
        lock (_gate)
        {
            wasLive = client.Live;
            _clients.Remove(client);
        }
        if (wasLive) Changed?.Invoke();
    }

    /// <summary>One connected phone: handshake, pairing, then a writer that sends only the newest data.</summary>
    private sealed class Client(DisplayServer server, TcpClient tcp)
    {
        private readonly CancellationTokenSource _closed = CancellationTokenSource.CreateLinkedTokenSource(server._stop.Token);
        private readonly SemaphoreSlim _signal = new(0, 1);
        private readonly object _mailGate = new();
        private readonly Queue<byte[]> _alerts = new();
        private byte[]? _snapshot, _processes;
        private SslStream? _ssl;
        private LineReader? _reader;

        public Task Done { get; set; } = Task.CompletedTask;
        public bool Live { get; private set; }
        public bool WantsProcesses { get; private set; }
        public string DeviceId { get; private set; } = "";
        public string DeviceName { get; private set; } = "";

        public void Offer(byte[]? snapshot = null, byte[]? processes = null, byte[]? alert = null)
        {
            lock (_mailGate)
            {
                if (snapshot != null) _snapshot = snapshot;
                if (processes != null) _processes = processes;
                if (alert != null)
                {
                    _alerts.Enqueue(alert);
                    while (_alerts.Count > 8) _alerts.Dequeue();
                }
            }
            if (_signal.CurrentCount == 0)
            {
                try { _signal.Release(); } catch (SemaphoreFullException) { }
            }
        }

        public void Close()
        {
            try { _closed.Cancel(); } catch (ObjectDisposedException) { }
            try { tcp.Close(); } catch (SocketException) { }
        }

        public async Task RunAsync()
        {
            var options = server._options;
            try
            {
                _ssl = new SslStream(tcp.GetStream(), false);
                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token))
                {
                    handshake.CancelAfter(options.HelloTimeout);
                    await _ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = options.Certificate,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        ClientCertificateRequired = false,
                    }, handshake.Token).ConfigureAwait(false);
                    _reader = new LineReader(_ssl);
                    var hello = await _reader.ReadAsync(handshake.Token).ConfigureAwait(false);
                    if (hello is not { } h || Type(h) != "hello" || !Read(h, "deviceId", out var id)) return;
                    DeviceId = id;
                    DeviceName = Read(h, "deviceName", out var name) ? name[..Math.Min(name.Length, 64)] : "Display";
                    WantsProcesses = h.TryGetProperty("wants", out var wants) && wants.ValueKind == JsonValueKind.Array &&
                                     wants.EnumerateArray().Any(w => w.ValueKind == JsonValueKind.String && w.GetString() == "processes");
                    Read(h, "token", out var token);
                    if (!server._trust.IsTrusted(DeviceId, token))
                    {
                        // A paired device's id without its token is someone else; never pair over it.
                        if (server._trust.Knows(DeviceId))
                        {
                            await WriteAsync(DisplayProtocol.Encode(DisplayProtocol.Bye("known-device"))).ConfigureAwait(false);
                            return;
                        }
                        if (!await PairAsync().ConfigureAwait(false)) return;
                    }
                }

                lock (server._gate)
                {
                    if (server._clients.Count(c => c.Live) >= options.MaxClients)
                    {
                        _snapshot = DisplayProtocol.Encode(DisplayProtocol.Bye("busy"));
                    }
                }
                if (_snapshot != null)
                {
                    await WriteAsync(_snapshot).ConfigureAwait(false);
                    return;
                }

                server._trust.Touch(DeviceId);
                DisplaySnapshot[] history;
                lock (server._gate) history = server._history.ToArray();
                await WriteAsync(DisplayProtocol.Encode(DisplayProtocol.Welcome(options.PcId, options.PcName))).ConfigureAwait(false);
                await WriteAsync(DisplayProtocol.Encode(DisplayProtocol.History(history))).ConfigureAwait(false);
                lock (server._gate) Live = true;
                server.Changed?.Invoke();
                var reading = DrainAsync();
                await WriteLoopAsync().ConfigureAwait(false);
                Close();
                await reading.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                           or AuthenticationException or ObjectDisposedException or InvalidOperationException)
            {
                // A phone that leaves, stalls or speaks nonsense is simply dropped.
            }
            finally
            {
                Close();
                server.Remove(this);
                try { _ssl?.Dispose(); } catch (IOException) { }
                tcp.Dispose();
            }
        }

        /// <summary>Unknown device: ask the owner, then accept the code. False ends the connection.</summary>
        private async Task<bool> PairAsync()
        {
            var pairing = server._pairing;
            string address = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
            // The request is this connection's own: its code works here and nowhere else.
            var request = pairing.Request(DeviceId, DeviceName, address);
            if (request == null)
            {
                await WriteAsync(DisplayProtocol.Encode(DisplayProtocol.Pairing("muted"))).ConfigureAwait(false);
                return false;
            }
            await WriteAsync(DisplayProtocol.Encode(DisplayProtocol.Pairing("waiting"))).ConfigureAwait(false);
            var deadline = server._clock.GetUtcNow() + DisplayPairing.RequestLifetime + TimeSpan.FromSeconds(5);
            while (!pairing.HasCode(request))
            {
                // Re-check the code: the owner may click Pair between the two checks.
                if ((!pairing.IsWaiting(request) && !pairing.HasCode(request)) || server._clock.GetUtcNow() > deadline)
                {
                    await WriteAsync(DisplayProtocol.Encode(DisplayProtocol.Pairing("declined"))).ConfigureAwait(false);
                    return false;
                }
                await Task.Delay(200, _closed.Token).ConfigureAwait(false);
            }
            await WriteAsync(DisplayProtocol.Encode(DisplayProtocol.Pairing("enter-code"))).ConfigureAwait(false);
            while (true)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                wait.CancelAfter(DisplayPairing.CodeLifetime + TimeSpan.FromSeconds(5));
                var message = await _reader!.ReadAsync(wait.Token).ConfigureAwait(false);
                if (message is not { } m) return false;
                if (Type(m) != "pair" || !Read(m, "code", out var code)) continue;
                switch (pairing.TryCode(request, code))
                {
                    case PairResult.Paired:
                        string token = server._trust.Trust(DeviceId, DeviceName);
                        await WriteAsync(DisplayProtocol.Encode(DisplayProtocol.Paired(token))).ConfigureAwait(false);
                        return true;
                    case PairResult.Wrong:
                        await WriteAsync(DisplayProtocol.Encode(DisplayProtocol.Pairing("wrong-code", pairing.AttemptsLeft(request)))).ConfigureAwait(false);
                        break;
                    default:
                        await WriteAsync(DisplayProtocol.Encode(DisplayProtocol.Pairing("expired"))).ConfigureAwait(false);
                        return false;
                }
            }
        }

        private async Task WriteLoopAsync()
        {
            while (!_closed.IsCancellationRequested)
            {
                await _signal.WaitAsync(_closed.Token).ConfigureAwait(false);
                while (true)
                {
                    byte[]? next;
                    lock (_mailGate)
                    {
                        if (_alerts.Count > 0) next = _alerts.Dequeue();
                        else if (_processes != null) { next = _processes; _processes = null; }
                        else { next = _snapshot; _snapshot = null; }
                    }
                    if (next == null) break;
                    await WriteAsync(next).ConfigureAwait(false);
                }
            }
        }

        /// <summary>After the handshake a phone has nothing to say; reading only notices that it left.</summary>
        private async Task DrainAsync()
        {
            try
            {
                while (await _reader!.ReadAsync(_closed.Token).ConfigureAwait(false) != null) { }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
            Close();
        }

        private async Task WriteAsync(byte[] line)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            timeout.CancelAfter(server._options.WriteTimeout);
            try
            {
                await _ssl!.WriteAsync(line, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Close();
                throw;
            }
        }

        private static string Type(JsonElement message) => message.GetProperty("type").GetString() ?? "";

        private static bool Read(JsonElement message, string name, out string value)
        {
            value = "";
            if (!message.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String) return false;
            value = element.GetString() ?? "";
            return value.Length > 0;
        }
    }

    /// <summary>Reads newline-terminated protocol lines, refusing any longer than the limit.</summary>
    private sealed class LineReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[DisplayProtocol.MaxLineBytes + 1];
        private int _count;

        /// <returns>The next message, or null at end of stream. Throws on an over-long line.</returns>
        public async Task<JsonElement?> ReadAsync(CancellationToken token)
        {
            while (true)
            {
                int newline = Array.IndexOf(_buffer, (byte)'\n', 0, _count);
                if (newline >= 0)
                {
                    bool ok = DisplayProtocol.TryDecode(_buffer[..newline], out var message);
                    Array.Copy(_buffer, newline + 1, _buffer, 0, _count - newline - 1);
                    _count -= newline + 1;
                    if (ok) return message;
                    continue;
                }
                if (_count >= DisplayProtocol.MaxLineBytes) throw new InvalidOperationException("Line too long.");
                int read = await stream.ReadAsync(_buffer.AsMemory(_count, _buffer.Length - _count), token).ConfigureAwait(false);
                if (read == 0) return null;
                _count += read;
            }
        }
    }
}
