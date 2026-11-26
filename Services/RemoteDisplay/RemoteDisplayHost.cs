using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Diagnostics;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

/// <summary>What the host needs from the outside world; tests swap these.</summary>
public sealed record RemoteDisplayHostServices(
    Func<X509Certificate2> Certificate,
    IMdnsService? Mdns,
    INetworkChanges Network,
    IProcessRunner AdbRunner,
    Func<string, string?> FindAdb,
    TimeProvider Clock,
    IPAddress Bind,
    string PcName)
{
    /// <summary>UDP discovery port; 0 lets the system pick one (tests).</summary>
    public int ProbePort { get; init; } = DisplayProtocol.ProbePort;

    /// <summary>Optional Bluetooth RFCOMM listener factory; null disables Bluetooth in unit tests.</summary>
    public Func<IBluetoothDisplayListener>? BluetoothFactory { get; init; }

    public static RemoteDisplayHostServices Default() => new(
        () => DisplayCertificate.LoadOrCreate(DisplayCertificate.DefaultPath),
        WindowsMdnsService.IsSupported ? new WindowsMdnsService() : null,
        new SystemNetworkChanges(),
        new HiddenProcessRunner(),
        AdbBridge.FindAdb,
        TimeProvider.System,
        IPAddress.Any,
        Environment.MachineName)
    {
        BluetoothFactory = () => new WindowsBluetoothDisplayListener(),
    };
}

public sealed record RemoteDisplayStatus(
    bool Running,
    string? Error,
    int Port,
    IReadOnlyList<string> ConnectedNames,
    IReadOnlyList<AdbPhone> UsbPhones,
    bool AdbFound,
    PairingRequest? PendingRequest,
    bool BluetoothListening = false)
{
    public int Connected => ConnectedNames.Count;
}

/// <summary>
/// Phone &amp; tablet display, as a whole: starts the TLS server, the UDP probe answer, the mDNS
/// announcement and the USB bridge when the owner turns the feature on, and stops every one of
/// them — sockets closed, ports free, announcement withdrawn — when it is turned off.
/// </summary>
public sealed class RemoteDisplayHost : IAsyncDisposable
{
    private readonly AppConfig _config;
    private readonly RemoteDisplayHostServices _services;
    private readonly DisplaySnapshotBuilder _builder = new(
        () => SystemInfoProvider.IsResolved ? SystemInfoProvider.Current.CpuName : "", () => SystemInfoProvider.Uptime);
    private readonly SemaphoreSlim _apply = new(1, 1);
    private DisplayServer? _server;
    private System.Security.Cryptography.X509Certificates.X509Certificate2? _certificate;
    private UdpProbeResponder? _probe;
    private MdnsRegistration? _mdns;
    private AdbBridge? _adb;
    private IBluetoothDisplayListener? _bluetooth;
    private int _port;
    private string? _error;

    public RemoteDisplayHost(AppConfig config, RemoteDisplayHostServices services)
    {
        _config = config;
        _services = services;
        Trust = new DisplayTrust(config, services.Clock);
        Pairing = new DisplayPairing(services.Clock);
        Pairing.Changed += RaiseChanged;
        Pairing.Requested += _ => RaiseChanged();
        Trust.Removed += _ => RaiseChanged();
    }

    public DisplayTrust Trust { get; }
    public DisplayPairing Pairing { get; }

    /// <summary>Raised when anything shown on the Settings page may have changed.</summary>
    public event Action? Changed;

    public RemoteDisplayStatus Status => new(
        _server != null, _error, _port,
        _server?.ConnectedNames ?? Array.Empty<string>(),
        _adb?.Phones ?? Array.Empty<AdbPhone>(),
        _adb?.AdbFound ?? _services.FindAdb(_config.RemoteDisplayAdbPath) != null,
        Pairing.PendingRequest,
        _bluetooth?.IsListening == true);

    public bool AnyWantsProcesses => _server?.AnyWantsProcesses == true;

    /// <summary>
    /// The first 16 hex digits (64 bits) of this PC's certificate fingerprint, shown with a pairing
    /// code. The device shows the same digits; if they differ, something is in the middle. 64 bits is
    /// far beyond generating certificates until one matches.
    /// </summary>
    public string? CheckCode { get; private set; }

    /// <summary>Brings everything in line with the settings: on, off, new port, USB on or off.</summary>
    public async Task ApplyAsync()
    {
        await _apply.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_config.RemoteDisplayEnabled)
            {
                await StopAllAsync().ConfigureAwait(false);
                _error = null;
            }
            else
            {
                if (_server != null && _port != _config.RemoteDisplayPort) await StopNetworkAsync().ConfigureAwait(false);
                if (_server == null) await StartNetworkAsync().ConfigureAwait(false);
                ApplyUsb();
                ApplyBluetooth();
            }
        }
        finally
        {
            _apply.Release();
        }
        RaiseChanged();
    }

    public void Publish(SystemMetrics metrics, IReadOnlyList<AlertRule> rules, string gpuName) =>
        _server?.Publish(_builder.Build(metrics, rules, gpuName));

    public void PublishAlert(AlertEvent alert) => _server?.PublishAlert(alert);

    public void PublishProcesses(IReadOnlyList<DisplayProcess> top) => _server?.PublishProcesses(top);

    /// <summary>The owner clicked Pair for the waiting device; its code appears.</summary>
    public bool AcceptPairing() => Pairing.PendingRequest is { } request && Pairing.Accept(request.DeviceId);

    private async Task StartNetworkAsync()
    {
        int port = _config.RemoteDisplayPort;
        X509Certificate2? certificate = null;
        DisplayServer? server = null;
        try
        {
            certificate = _services.Certificate();
            var options = new DisplayServerOptions(_services.Bind, port, certificate, Trust.PcId, _services.PcName);
            server = new DisplayServer(options, Trust, Pairing, _services.Clock);
            server.Changed += RaiseChanged;
            await server.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Whatever went wrong stays inside this feature: report it, leave nothing half started.
            if (server != null)
            {
                server.Changed -= RaiseChanged;
                await server.DisposeAsync().ConfigureAwait(false);
            }
            certificate?.Dispose();
            _error = ex is SocketException ? "Port in use" : "Could not prepare the secure connection";
            return;
        }
        _server = server;
        _certificate = certificate;
        _port = port;
        string fingerprint = DisplayCertificate.Fingerprint(certificate);
        CheckCode = string.Join(" ", Enumerable.Range(0, 4).Select(i => fingerprint.Substring(i * 4, 4)));
        _error = null;

        try
        {
            _probe = new UdpProbeResponder(_services.ProbePort,
                () => DisplayProtocol.Encode(DisplayProtocol.Here(Trust.PcId, _services.PcName, port)));
            _probe.Start();
        }
        catch (SocketException)
        {
            // Discovery by probe is a fallback; mDNS and typed addresses still work.
            _probe?.Dispose();
            _probe = null;
        }

        if (_services.Mdns != null)
        {
            _mdns = new MdnsRegistration(_services.Mdns, _services.Network);
            _mdns.Register(_services.PcName, port, MdnsRegistration.Txt(Trust.PcId, _services.PcName));
        }
    }

    private void ApplyUsb()
    {
        if (_config.RemoteDisplayAdbEnabled && _adb == null && _server != null)
        {
            int port = _port;
            _adb = new AdbBridge(() => _services.FindAdb(_config.RemoteDisplayAdbPath), _services.AdbRunner, port);
            _adb.Changed += RaiseChanged;
            _adb.Start();
        }
        else if (!_config.RemoteDisplayAdbEnabled && _adb != null)
        {
            _adb.Dispose();
            _adb = null;
        }
    }

    private void ApplyBluetooth()
    {
        if (_config.RemoteDisplayBluetoothEnabled && _bluetooth == null && _server != null && _services.BluetoothFactory != null)
        {
            var bt = _services.BluetoothFactory();
            bt.Changed += RaiseChanged;
            bt.Start((stream, closeTransport, sender) => _server?.AcceptStream(stream, closeTransport, sender));
            _bluetooth = bt;
        }
        else if (!_config.RemoteDisplayBluetoothEnabled && _bluetooth != null)
        {
            _bluetooth.Changed -= RaiseChanged;
            _bluetooth.Dispose();
            _bluetooth = null;
        }
    }

    private async Task StopNetworkAsync()
    {
        if (_bluetooth != null)
        {
            _bluetooth.Changed -= RaiseChanged;
            _bluetooth.Dispose();
            _bluetooth = null;
        }
        _adb?.Dispose();
        _adb = null;
        _mdns?.Dispose();
        _mdns = null;
        _probe?.Dispose();
        _probe = null;
        CheckCode = null;
        if (_server is { } server)
        {
            _server = null;
            server.Changed -= RaiseChanged;
            await server.DisposeAsync().ConfigureAwait(false);
        }
        _certificate?.Dispose();
        _certificate = null;
    }

    private Task StopAllAsync() => StopNetworkAsync();

    private void RaiseChanged() => Changed?.Invoke();

    public async ValueTask DisposeAsync()
    {
        await _apply.WaitAsync().ConfigureAwait(false);
        try { await StopAllAsync().ConfigureAwait(false); }
        finally { _apply.Release(); }
        (_services.Network as IDisposable)?.Dispose();
    }
}
