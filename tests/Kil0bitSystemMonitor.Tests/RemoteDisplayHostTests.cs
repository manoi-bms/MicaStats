using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.RemoteDisplay;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class RemoteDisplayHostTests : IAsyncLifetime
{
    private readonly AppConfig _config = new();
    private readonly FakeMdns _mdns = new();
    private readonly FakeRunner _adb = new();
    private RemoteDisplayHost _host = null!;
    private readonly int _probePort = FreeUdpPort();

    private static int FreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    private sealed class FakeMdns : IMdnsService
    {
        public int Registered, Unregistered;
        public object Register(string instanceName, int port, IReadOnlyDictionary<string, string> txt)
        {
            Interlocked.Increment(ref Registered);
            return new object();
        }
        public void Unregister(object handle) => Interlocked.Increment(ref Unregistered);
    }

    private sealed class FakeNetwork : INetworkChanges
    {
        public event EventHandler? Changed { add { } remove { } }
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public int Calls;
        public Task<(int Exit, string Output)> RunAsync(string exe, string args, TimeSpan timeout, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult((0, "List of devices attached\r\n"));
        }
    }

    public Task InitializeAsync()
    {
        string certificate = Path.Combine(Path.GetTempPath(), "micastats-display-tests", "host.cert");
        Directory.CreateDirectory(Path.GetDirectoryName(certificate)!);
        _host = new RemoteDisplayHost(_config, new RemoteDisplayHostServices(
            () => DisplayCertificate.LoadOrCreate(certificate), _mdns, new FakeNetwork(), _adb,
            _ => @"C:\sdk\platform-tools\adb.exe", TimeProvider.System, IPAddress.Loopback, "Laptop") { ProbePort = _probePort });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static int FreePortPair()
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            if (port < 1024 || port >= 65535) continue;
            if (CanBind(port)) return port;
        }
        throw new InvalidOperationException("No free port pair.");
    }

    private static bool CanBind(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }

    private static bool CanBindUdp(int port)
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            return true;
        }
        catch (SocketException) { return false; }
    }

    private async Task<(TcpClient Tcp, SslStream Ssl)> ConnectTrustedAsync(int port, string deviceId)
    {
        string token = _host.Trust.Trust(deviceId, "Phone");
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsClientAsync("micastats");
        await ssl.WriteAsync(Encoding.UTF8.GetBytes(
            $"{{\"type\":\"hello\",\"v\":1,\"deviceId\":\"{deviceId}\",\"deviceName\":\"Phone\",\"token\":\"{token}\"}}\n"));
        var buffer = new byte[4096];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await ssl.ReadAsync(buffer, cts.Token);
        for (int i = 0; i < 50 && _host.Status.Connected == 0; i++) await Task.Delay(20);
        return (tcp, ssl);
    }

    private static async Task<bool> ClosedAsync(SslStream ssl)
    {
        var buffer = new byte[65536];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            while (await ssl.ReadAsync(buffer, cts.Token) > 0) { }
            return true;
        }
        catch (IOException) { return true; }
        catch (OperationCanceledException) { return false; }
    }

    [Fact]
    public async Task off_means_nothing_listens()
    {
        int port = FreePortPair();
        _config.RemoteDisplayPort = port;

        await _host.ApplyAsync();

        Assert.False(_host.Status.Running);
        Assert.True(CanBind(port));
        Assert.True(CanBindUdp(_probePort));
        Assert.Equal(0, _mdns.Registered);
        await Task.Delay(100);
        Assert.Equal(0, _adb.Calls);
    }

    [Fact]
    public async Task turning_off_closes_clients_and_frees_ports()
    {
        int port = FreePortPair();
        _config.RemoteDisplayPort = port;
        _config.RemoteDisplayEnabled = true;
        await _host.ApplyAsync();
        Assert.True(_host.Status.Running);
        Assert.Equal(1, _mdns.Registered);
        var (tcp, ssl) = await ConnectTrustedAsync(port, "phone-1");
        using (tcp)
        {
            _config.RemoteDisplayEnabled = false;
            await _host.ApplyAsync();

            Assert.True(await ClosedAsync(ssl));
        }
        Assert.False(_host.Status.Running);
        Assert.True(CanBind(port));
        Assert.True(CanBindUdp(_probePort));
        Assert.Equal(1, _mdns.Unregistered);
    }

    [Fact]
    public async Task port_change_rebinds()
    {
        int first = FreePortPair();
        _config.RemoteDisplayPort = first;
        _config.RemoteDisplayEnabled = true;
        await _host.ApplyAsync();
        int second = FreePortPair();

        _config.RemoteDisplayPort = second;
        await _host.ApplyAsync();

        Assert.True(CanBind(first));
        Assert.False(CanBind(second));
        var (tcp, ssl) = await ConnectTrustedAsync(second, "phone-2");
        using (tcp) Assert.Equal(1, _host.Status.Connected);
        await ssl.DisposeAsync();
    }

    [Fact]
    public async Task removing_a_device_drops_its_connection()
    {
        int port = FreePortPair();
        _config.RemoteDisplayPort = port;
        _config.RemoteDisplayEnabled = true;
        await _host.ApplyAsync();
        var (tcp, ssl) = await ConnectTrustedAsync(port, "phone-3");
        using (tcp)
        {
            _host.Trust.Remove("phone-3");

            Assert.True(await ClosedAsync(ssl));
        }
    }

    [Fact]
    public async Task check_code_comes_from_the_certificate_once_running()
    {
        Assert.Null(_host.CheckCode);
        _config.RemoteDisplayPort = FreePortPair();
        _config.RemoteDisplayEnabled = true;
        await _host.ApplyAsync();

        Assert.Matches("^[0-9A-F]{4}( [0-9A-F]{4}){3}$", _host.CheckCode!);
        Assert.StartsWith(_host.CheckCode!.Replace(" ", ""), DisplayCertificate.Fingerprint(
            DisplayCertificate.LoadOrCreate(Path.Combine(Path.GetTempPath(), "micastats-display-tests", "host.cert"))));
    }

    [Fact]
    public async Task a_start_failure_is_reported_not_thrown()
    {
        var host = new RemoteDisplayHost(_config, new RemoteDisplayHostServices(
            () => throw new System.Security.Cryptography.CryptographicException("broken key"), _mdns, new FakeNetwork(), _adb,
            _ => null, TimeProvider.System, IPAddress.Loopback, "Laptop") { ProbePort = 0 });
        _config.RemoteDisplayPort = FreePortPair();
        _config.RemoteDisplayEnabled = true;

        await host.ApplyAsync();

        Assert.False(host.Status.Running);
        Assert.NotNull(host.Status.Error);
        Assert.Equal(0, _mdns.Registered);
        await host.DisposeAsync();
    }

    [Fact]
    public void port_leaves_room_for_nothing_above_it() =>
        Assert.Equal(65534, new AppConfig { RemoteDisplayPort = 65535 }.RemoteDisplayPort);

    [Fact]
    public async Task usb_bridge_runs_only_when_allowed()
    {
        int port = FreePortPair();
        _config.RemoteDisplayPort = port;
        _config.RemoteDisplayEnabled = true;
        _config.RemoteDisplayAdbEnabled = false;
        await _host.ApplyAsync();
        await Task.Delay(150);
        Assert.Equal(0, _adb.Calls);

        _config.RemoteDisplayAdbEnabled = true;
        await _host.ApplyAsync();
        for (int i = 0; i < 50 && _adb.Calls == 0; i++) await Task.Delay(20);
        Assert.True(_adb.Calls > 0);
    }
}
