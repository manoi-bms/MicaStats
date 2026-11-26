using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.RemoteDisplay;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class RemoteDisplayServerTests : IAsyncLifetime
{
    private static readonly string CertDir = Path.Combine(Path.GetTempPath(), "micastats-display-tests");
    private readonly AppConfig _config = new();
    private readonly DisplayTrust _trust;
    private readonly DisplayPairing _pairing = new(TimeProvider.System);
    private DisplayServer _server = null!;

    public RemoteDisplayServerTests() => _trust = new DisplayTrust(_config, TimeProvider.System);

    public async Task InitializeAsync() => _server = await StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<DisplayServer> StartAsync(Func<DisplayServerOptions, DisplayServerOptions>? tweak = null)
    {
        Directory.CreateDirectory(CertDir);
        var cert = DisplayCertificate.LoadOrCreate(Path.Combine(CertDir, "test.cert"));
        var options = new DisplayServerOptions(IPAddress.Loopback, 0, cert, "pc-1", "Laptop")
        {
            HelloTimeout = TimeSpan.FromSeconds(1),
            WriteTimeout = TimeSpan.FromMilliseconds(500),
            PingInterval = TimeSpan.FromMilliseconds(200),
            MaxPending = 3,
            MaxPendingPerSender = 3,
        };
        var server = new DisplayServer(tweak?.Invoke(options) ?? options, _trust, _pairing, TimeProvider.System);
        await server.StartAsync();
        return server;
    }

    private static DisplaySnapshot Snapshot(int sensors = 0) => new(
        1, new DisplayCpu(10, null, null), new DisplayGpu(5, null, null, "GPU"), new DisplayRam(50, 8, 16),
        new DisplayNet(0, 0, "Wi-Fi"), null, null,
        Enumerable.Range(0, sensors).Select(i => new DisplaySensor("Sensor " + i + new string('x', 80), i, "°C")).ToArray(), []);

    private sealed class Phone : IAsyncDisposable
    {
        private readonly TcpClient _tcp = new();
        private SslStream _ssl = null!;
        private readonly List<byte> _buffer = new();

        public static async Task<Phone> ConnectAsync(int port)
        {
            var phone = new Phone();
            await phone._tcp.ConnectAsync(IPAddress.Loopback, port);
            phone._ssl = new SslStream(phone._tcp.GetStream(), false, (_, _, _, _) => true);
            await phone._ssl.AuthenticateAsClientAsync("micastats");
            return phone;
        }

        public Task SendAsync(object message) =>
            _ssl.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n")).AsTask();

        public Task HelloAsync(string deviceId, string? token = null, string[]? wants = null) =>
            SendAsync(new { type = "hello", v = 1, deviceId, deviceName = "OPPO A31", token, wants });

        public int LastLineBytes { get; private set; }

        /// <summary>The next message, skipping the keepalive pings pairing sends.</summary>
        public async Task<JsonElement> ReadAsync(TimeSpan? timeout = null)
        {
            while (true)
            {
                var message = await ReadAnyAsync(timeout);
                if (message.GetProperty("type").GetString() != "ping") return message;
            }
        }

        public async Task<JsonElement> ReadAnyAsync(TimeSpan? timeout = null)
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
            var chunk = new byte[4096];
            while (true)
            {
                int newline = _buffer.IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    byte[] line = _buffer.Take(newline).ToArray();
                    _buffer.RemoveRange(0, newline + 1);
                    LastLineBytes = line.Length;
                    return JsonDocument.Parse(line).RootElement.Clone();
                }
                int read = await _ssl.ReadAsync(chunk, cts.Token);
                if (read == 0) throw new EndOfStreamException();
                _buffer.AddRange(chunk.Take(read));
            }
        }

        public async Task<JsonElement> ReadTypeAsync(string type)
        {
            while (true)
            {
                var message = await ReadAsync();
                if (message.GetProperty("type").GetString() == type) return message;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { await _ssl.DisposeAsync(); } catch { }
            _tcp.Dispose();
        }
    }

    [Fact]
    public async Task trusted_device_gets_welcome_history_then_snapshots()
    {
        string token = _trust.Trust("phone-1", "OPPO A31");
        _server.Publish(Snapshot());
        await using var phone = await Phone.ConnectAsync(_server.Port);
        await phone.HelloAsync("phone-1", token);

        var welcome = await phone.ReadAsync();
        Assert.Equal("welcome", welcome.GetProperty("type").GetString());
        Assert.Equal("pc-1", welcome.GetProperty("pcId").GetString());
        var history = await phone.ReadAsync();
        Assert.Equal("history", history.GetProperty("type").GetString());
        Assert.Equal(1, history.GetProperty("samples").GetArrayLength());
        _server.Publish(Snapshot());
        Assert.Equal("snapshot", (await phone.ReadAsync()).GetProperty("type").GetString());
        Assert.Equal(1, _server.ConnectedCount);
    }

    [Fact]
    public async Task unknown_device_waits_then_pairs_with_the_code()
    {
        await using var phone = await Phone.ConnectAsync(_server.Port);
        await phone.HelloAsync("phone-9");

        var waiting = await phone.ReadAsync();
        Assert.Equal("waiting", waiting.GetProperty("state").GetString());
        Assert.Equal("phone-9", _pairing.PendingRequest?.DeviceId);
        Assert.True(_pairing.Accept("phone-9"));
        Assert.Equal("enter-code", (await phone.ReadAsync()).GetProperty("state").GetString());
        await phone.SendAsync(new { type = "pair", code = _pairing.CurrentCode });

        string token = (await phone.ReadTypeAsync("paired")).GetProperty("token").GetString()!;
        Assert.True(_trust.IsTrusted("phone-9", token));
        Assert.Equal("welcome", (await phone.ReadAsync()).GetProperty("type").GetString());
    }

    [Fact]
    public async Task probe_over_tls_returns_here_without_opening_pairing_and_external_stream_serves_bluetooth_clients()
    {
        await using (var probePhone = await Phone.ConnectAsync(_server.Port))
        {
            await probePhone.SendAsync(new { type = "probe", v = 1 });
            var here = await probePhone.ReadAsync();
            Assert.Equal("here", here.GetProperty("type").GetString());
            Assert.Equal("pc-1", here.GetProperty("pcId").GetString());
            Assert.Equal("Laptop", here.GetProperty("pcName").GetString());
            Assert.Equal(_server.Port, here.GetProperty("port").GetInt32());
            Assert.Null(_pairing.PendingRequest);
        }

        // Verify Bluetooth / external stream transport speaks the identical TLS + token protocol.
        string btToken = _trust.Trust("phone-bt", "Galaxy S26");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int bridgePort = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var clientSide = new TcpClient();
        var connectTask = clientSide.ConnectAsync(IPAddress.Loopback, bridgePort);
        using var serverSide = await listener.AcceptTcpClientAsync();
        await connectTask;

        _server.AcceptStream(serverSide.GetStream(), () => serverSide.Close(), "bt:AABBCCDDEEFF");
        await using var ssl = new SslStream(clientSide.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync("micastats-bt");
        await ssl.WriteAsync(Encoding.UTF8.GetBytes(
            $"{{\"type\":\"hello\",\"v\":1,\"deviceId\":\"phone-bt\",\"deviceName\":\"Galaxy S26\",\"token\":\"{btToken}\"}}\n"));

        var buf = new byte[4096];
        int n = await ssl.ReadAsync(buf);
        string firstLine = Encoding.UTF8.GetString(buf, 0, n).Split('\n')[0];
        var welcome = JsonDocument.Parse(firstLine).RootElement;
        Assert.Equal("welcome", welcome.GetProperty("type").GetString());
        Assert.Equal("pc-1", welcome.GetProperty("pcId").GetString());
    }

    [Fact]
    public async Task known_device_without_its_token_is_refused()
    {
        string token = _trust.Trust("phone-1", "OPPO A31");
        await using var impostor = await Phone.ConnectAsync(_server.Port);
        await impostor.HelloAsync("phone-1", "not-the-token");

        var bye = await impostor.ReadAsync();
        Assert.Equal("bye", bye.GetProperty("type").GetString());
        Assert.Equal("known-device", bye.GetProperty("reason").GetString());
        Assert.Null(_pairing.PendingRequest);
        Assert.True(_trust.IsTrusted("phone-1", token));
    }

    [Fact]
    public async Task history_fits_the_phone_line_limit_with_a_full_minute_of_sensors()
    {
        string token = _trust.Trust("phone-1", "OPPO A31");
        for (int i = 0; i < 60; i++) _server.Publish(Snapshot(sensors: 30));
        await using var phone = await Phone.ConnectAsync(_server.Port);
        await phone.HelloAsync("phone-1", token);
        await phone.ReadTypeAsync("welcome");

        int samples = 0;
        while (samples < 60)
        {
            var history = await phone.ReadTypeAsync("history");
            Assert.True(phone.LastLineBytes <= 16384, $"history line of {phone.LastLineBytes} bytes");
            samples += history.GetProperty("samples").GetArrayLength();
        }
        Assert.Equal(60, samples);
    }

    [Fact]
    public async Task phone_stays_alive_while_the_owner_takes_time_to_pair()
    {
        await using var phone = await Phone.ConnectAsync(_server.Port);
        await phone.HelloAsync("phone-9");
        Assert.Equal("waiting", (await phone.ReadAsync()).GetProperty("state").GetString());

        // The phone gives up when nothing arrives for a while; pings keep the link visibly alive.
        var accept = Task.Run(async () => { await Task.Delay(1500); _pairing.Accept("phone-9"); });
        JsonElement next;
        do next = await phone.ReadAnyAsync(TimeSpan.FromMilliseconds(800));
        while (next.GetProperty("type").GetString() == "ping");
        await accept;

        Assert.Equal("enter-code", next.GetProperty("state").GetString());
    }

    [Fact]
    public async Task phone_leaving_during_pairing_does_not_mute_it()
    {
        var first = await Phone.ConnectAsync(_server.Port);
        await first.HelloAsync("phone-9");
        await first.ReadAsync();
        await first.DisposeAsync();
        for (int i = 0; i < 50 && _pairing.PendingRequest != null; i++) await Task.Delay(50);

        // Withdrawn, not left hanging for two minutes; the pairing tests cover that it is not muted.
        Assert.Null(_pairing.PendingRequest);
    }

    [Fact]
    public async Task connections_that_never_say_hello_are_capped()
    {
        var silent = new List<TcpClient>();
        try
        {
            for (int i = 0; i < 3; i++)
            {
                var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, _server.Port);
                silent.Add(tcp);
            }
            await Task.Delay(200);
            using var extra = new TcpClient();
            await extra.ConnectAsync(IPAddress.Loopback, _server.Port);

            var buffer = new byte[16];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            int read;
            try { read = await extra.GetStream().ReadAsync(buffer, cts.Token); }
            catch (IOException) { read = 0; }
            Assert.Equal(0, read);
        }
        finally
        {
            foreach (var tcp in silent) tcp.Dispose();
        }
    }

    [Fact]
    public async Task a_phone_waiting_for_the_owner_holds_no_handshake_slot()
    {
        await using var waiting = await Phone.ConnectAsync(_server.Port);
        await waiting.HelloAsync("phone-9");
        await waiting.ReadAsync();
        var silent = new List<TcpClient>();
        try
        {
            for (int i = 0; i < 2; i++)
            {
                var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, _server.Port);
                silent.Add(tcp);
            }
            await Task.Delay(200);
            await using var trusted = await Phone.ConnectAsync(_server.Port);
            await trusted.HelloAsync("phone-1", _trust.Trust("phone-1", "Phone"));

            Assert.Equal("welcome", (await trusted.ReadAsync()).GetProperty("type").GetString());
        }
        finally
        {
            foreach (var tcp in silent) tcp.Dispose();
        }
    }

    [Fact]
    public async Task wrong_code_reports_attempts_left()
    {
        await using var phone = await Phone.ConnectAsync(_server.Port);
        await phone.HelloAsync("phone-9");
        await phone.ReadAsync();
        _pairing.Accept("phone-9");
        await phone.ReadAsync();
        string wrong = _pairing.CurrentCode == "000000" ? "111111" : "000000";
        await phone.SendAsync(new { type = "pair", code = wrong });

        var reply = await phone.ReadAsync();
        Assert.Equal("wrong-code", reply.GetProperty("state").GetString());
        Assert.Equal(4, reply.GetProperty("attemptsLeft").GetInt32());
    }

    [Fact]
    public async Task fifth_client_is_refused_with_bye()
    {
        var phones = new List<Phone>();
        try
        {
            for (int i = 0; i < 4; i++)
            {
                string token = _trust.Trust("phone-" + i, "Phone");
                var phone = await Phone.ConnectAsync(_server.Port);
                await phone.HelloAsync("phone-" + i, token);
                await phone.ReadTypeAsync("welcome");
                phones.Add(phone);
            }
            await using var fifth = await Phone.ConnectAsync(_server.Port);
            await fifth.HelloAsync("phone-5", _trust.Trust("phone-5", "Phone"));

            var bye = await fifth.ReadAsync();
            Assert.Equal("bye", bye.GetProperty("type").GetString());
            Assert.Equal("busy", bye.GetProperty("reason").GetString());
        }
        finally
        {
            foreach (var phone in phones) await phone.DisposeAsync();
        }
    }

    [Fact]
    public async Task stalled_reader_is_dropped_without_blocking_publish()
    {
        string token = _trust.Trust("phone-1", "OPPO A31");
        await using var phone = await Phone.ConnectAsync(_server.Port);
        await phone.HelloAsync("phone-1", token);
        await phone.ReadTypeAsync("welcome");
        var big = Snapshot(sensors: 120);

        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 400; i++) _server.Publish(big);
        Assert.True(watch.ElapsedMilliseconds < 1000, $"Publish took {watch.ElapsedMilliseconds} ms");

        // The phone never reads again; the socket fills, the write times out and the phone is dropped.
        for (int i = 0; i < 100 && _server.ConnectedCount > 0; i++)
        {
            _server.Publish(big);
            await Task.Delay(100);
        }
        Assert.Equal(0, _server.ConnectedCount);
    }

    [Fact]
    public async Task no_hello_within_the_limit_is_dropped()
    {
        await using var phone = await Phone.ConnectAsync(_server.Port);

        await Assert.ThrowsAnyAsync<Exception>(() => phone.ReadAsync(TimeSpan.FromSeconds(4)));
        Assert.Equal(0, _server.ConnectedCount);
    }

    [Fact]
    public async Task processes_only_sent_to_clients_that_asked()
    {
        await using var plain = await Phone.ConnectAsync(_server.Port);
        await plain.HelloAsync("phone-1", _trust.Trust("phone-1", "Phone"));
        await plain.ReadTypeAsync("history");
        await using var tablet = await Phone.ConnectAsync(_server.Port);
        await tablet.HelloAsync("tablet-1", _trust.Trust("tablet-1", "Tab"), ["processes"]);
        await tablet.ReadTypeAsync("history");
        Assert.True(_server.AnyWantsProcesses);

        _server.PublishProcesses([new DisplayProcess("code.exe", 12.5, 800)]);
        _server.Publish(Snapshot());

        Assert.Equal("processes", (await tablet.ReadAsync()).GetProperty("type").GetString());
        Assert.Equal("snapshot", (await plain.ReadAsync()).GetProperty("type").GetString());
    }

    [Fact]
    public void certificate_is_reused_across_loads()
    {
        string path = Path.Combine(CertDir, "reuse-" + Guid.NewGuid().ToString("N") + ".cert");
        try
        {
            using var first = DisplayCertificate.LoadOrCreate(path);
            using var second = DisplayCertificate.LoadOrCreate(path);

            Assert.Equal(first.Thumbprint, second.Thumbprint);
            Assert.True(second.HasPrivateKey);
            Assert.DoesNotContain("PRIVATE", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }
}
