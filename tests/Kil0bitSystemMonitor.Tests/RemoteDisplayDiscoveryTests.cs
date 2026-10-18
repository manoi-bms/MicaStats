using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Services.RemoteDisplay;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class RemoteDisplayDiscoveryTests
{
    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    private static UdpProbeResponder StartResponder(int port)
    {
        var responder = new UdpProbeResponder(port,
            () => DisplayProtocol.Encode(DisplayProtocol.Here("pc-1", "Laptop", 47615)));
        responder.Start();
        return responder;
    }

    private static async Task<List<string>> ProbeAsync(int port, string text, int count, TimeSpan wait)
    {
        using var phone = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        byte[] datagram = Encoding.ASCII.GetBytes(text);
        for (int i = 0; i < count; i++) await phone.SendAsync(datagram, new IPEndPoint(IPAddress.Loopback, port));
        var replies = new List<string>();
        using var cts = new CancellationTokenSource(wait);
        try
        {
            while (true) replies.Add(Encoding.UTF8.GetString((await phone.ReceiveAsync(cts.Token)).Buffer));
        }
        catch (OperationCanceledException) { }
        return replies;
    }

    [Fact]
    public async Task probe_answers_with_pc_identity_and_port()
    {
        int port = FreeUdpPort();
        using var responder = StartResponder(port);

        var reply = Assert.Single(await ProbeAsync(port, DisplayProtocol.ProbeText, 1, TimeSpan.FromMilliseconds(500)));

        var json = JsonDocument.Parse(reply).RootElement;
        Assert.Equal("here", json.GetProperty("type").GetString());
        Assert.Equal("pc-1", json.GetProperty("pcId").GetString());
        Assert.Equal(47615, json.GetProperty("port").GetInt32());
    }

    [Fact]
    public async Task probe_ignores_other_datagrams()
    {
        int port = FreeUdpPort();
        using var responder = StartResponder(port);

        Assert.Empty(await ProbeAsync(port, "HELLO?", 3, TimeSpan.FromMilliseconds(400)));
    }

    [Fact]
    public async Task probe_rate_limits()
    {
        int port = FreeUdpPort();
        using var responder = StartResponder(port);

        var replies = await ProbeAsync(port, DisplayProtocol.ProbeText, 40, TimeSpan.FromMilliseconds(500));

        Assert.InRange(replies.Count, 1, UdpProbeResponder.MaxRepliesPerSecond);
    }

    [Fact]
    public void a_removed_network_handler_is_not_called_again()
    {
        using var network = new SystemNetworkChanges();
        int calls = 0;
        EventHandler handler = (_, _) => calls++;
        network.Changed += handler;
        network.RaiseForTest();
        network.Changed -= handler;
        network.RaiseForTest();

        Assert.Equal(1, calls);
    }

    [Fact]
    public void mdns_txt_contains_id_name_version()
    {
        var txt = MdnsRegistration.Txt("pc-1", "Laptop");

        Assert.Equal("pc-1", txt["id"]);
        Assert.Equal("Laptop", txt["name"]);
        Assert.Equal("1", txt["v"]);
    }

    private sealed class FakeMdns : IMdnsService
    {
        public int Registered, Unregistered;
        public string? Instance;
        public object Register(string instanceName, int port, IReadOnlyDictionary<string, string> txt)
        {
            Interlocked.Increment(ref Registered);
            Instance = instanceName;
            return new object();
        }
        public void Unregister(object handle) => Interlocked.Increment(ref Unregistered);
    }

    private sealed class FakeNetwork : INetworkChanges
    {
        public event EventHandler? Changed;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }

    [Fact]
    public async Task address_change_reregisters_after_debounce()
    {
        var mdns = new FakeMdns();
        var network = new FakeNetwork();
        using var registration = new MdnsRegistration(mdns, network, TimeSpan.FromMilliseconds(150));
        registration.Register("Laptop", 47615, MdnsRegistration.Txt("pc-1", "Laptop"));

        network.Raise();
        network.Raise();
        network.Raise();
        await Task.Delay(600);

        Assert.Equal(2, mdns.Registered);
        Assert.Equal(1, mdns.Unregistered);
        registration.Unregister();
        network.Raise();
        await Task.Delay(400);
        Assert.Equal(2, mdns.Registered);
        Assert.Equal(2, mdns.Unregistered);
    }
}
