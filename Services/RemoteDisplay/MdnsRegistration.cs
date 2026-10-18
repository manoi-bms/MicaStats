using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

/// <summary>Registers and removes a DNS-SD service; the handle is the service's own.</summary>
public interface IMdnsService
{
    object Register(string instanceName, int port, IReadOnlyDictionary<string, string> txt);
    void Unregister(object handle);
}

/// <summary>Tells when this PC's network addresses changed (Wi-Fi switch, resume, cable).</summary>
public interface INetworkChanges
{
    event EventHandler? Changed;
}

/// <summary>Windows network address changes, re-raised as an ordinary event so handlers can be removed.</summary>
public sealed class SystemNetworkChanges : INetworkChanges, IDisposable
{
    public SystemNetworkChanges() => NetworkChange.NetworkAddressChanged += OnAddressChanged;

    public event EventHandler? Changed;

    internal void RaiseForTest() => OnAddressChanged(this, EventArgs.Empty);

    private void OnAddressChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose() => NetworkChange.NetworkAddressChanged -= OnAddressChanged;
}

/// <summary>
/// Announces <c>_micastats._tcp</c> so phones find this PC by themselves, and announces it again
/// a moment after the network changes, so a new address is picked up.
/// </summary>
public sealed class MdnsRegistration : IDisposable
{
    public const string ServiceType = "_micastats._tcp";

    private readonly IMdnsService _mdns;
    private readonly INetworkChanges _network;
    private readonly TimeSpan _debounce;
    private readonly object _gate = new();
    private readonly System.Threading.Timer _timer;
    private (string Name, int Port, IReadOnlyDictionary<string, string> Txt)? _wanted;
    private object? _handle;

    public MdnsRegistration(IMdnsService mdns, INetworkChanges network, TimeSpan? debounce = null)
    {
        _mdns = mdns;
        _network = network;
        _debounce = debounce ?? TimeSpan.FromSeconds(2);
        _timer = new System.Threading.Timer(_ => Refresh());
        _network.Changed += OnNetworkChanged;
    }

    public static IReadOnlyDictionary<string, string> Txt(string pcId, string pcName) =>
        new Dictionary<string, string> { ["id"] = pcId, ["name"] = pcName, ["v"] = DisplayProtocol.Version.ToString() };

    public void Register(string instanceName, int port, IReadOnlyDictionary<string, string> txt)
    {
        lock (_gate)
        {
            _wanted = (instanceName, port, txt);
            Replace();
        }
    }

    public void Unregister()
    {
        lock (_gate)
        {
            _wanted = null;
            Replace();
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => _timer.Change(_debounce, Timeout.InfiniteTimeSpan);

    private void Refresh()
    {
        lock (_gate) { if (_wanted != null) Replace(); }
    }

    private void Replace()
    {
        if (_handle != null)
        {
            try { _mdns.Unregister(_handle); } catch (Exception) { /* Gone with the old network. */ }
            _handle = null;
        }
        if (_wanted is { } wanted)
        {
            try { _handle = _mdns.Register(wanted.Name, wanted.Port, wanted.Txt); }
            catch (Exception) { /* No mDNS on this network now; the UDP probe and manual address still work. */ }
        }
    }

    public void Dispose()
    {
        _network.Changed -= OnNetworkChanged;
        Unregister();
        _timer.Dispose();
    }
}

/// <summary>Windows' own mDNS responder (dnsapi, Windows 10 1809 and later): MicaStats opens no port 5353.</summary>
public sealed class WindowsMdnsService : IMdnsService
{
    private const uint RequestVersion1 = 1;
    private const uint RequestPending = 9506;

    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);

    // Kept alive for the life of the process: Windows calls these from its own threads.
    private static readonly RegisterComplete OnComplete = (_, _, instance) =>
    {
        if (instance != IntPtr.Zero) DnsServiceFreeInstance(instance);
    };
    private static readonly IntPtr OnCompletePointer = Marshal.GetFunctionPointerForDelegate(OnComplete);

    private sealed class Registration
    {
        public IntPtr Instance;
        public ServiceRegisterRequest Request;
    }

    public object Register(string instanceName, int port, IReadOnlyDictionary<string, string> txt)
    {
        string safe = new(instanceName.Select(c => c == '.' ? '-' : c).ToArray());
        string service = $"{safe}.{MdnsRegistration.ServiceType}.local";
        string host = $"{Environment.MachineName}.local";
        string[] keys = txt.Keys.ToArray();
        string[] values = keys.Select(k => txt[k]).ToArray();
        IntPtr instance = DnsServiceConstructInstance(service, host, IntPtr.Zero, IntPtr.Zero, (ushort)port, 0, 0,
            (uint)keys.Length, keys, values);
        if (instance == IntPtr.Zero) throw new InvalidOperationException("Could not describe the mDNS service.");
        var registration = new Registration
        {
            Instance = instance,
            Request = new ServiceRegisterRequest
            {
                Version = RequestVersion1,
                InterfaceIndex = 0,
                pServiceInstance = instance,
                pRegisterCompletionCallback = OnCompletePointer,
            },
        };
        uint status = DnsServiceRegister(ref registration.Request, IntPtr.Zero);
        if (status != RequestPending)
        {
            DnsServiceFreeInstance(instance);
            throw new InvalidOperationException($"mDNS registration failed ({status}).");
        }
        return registration;
    }

    public void Unregister(object handle)
    {
        if (handle is not Registration registration || registration.Instance == IntPtr.Zero) return;
        DnsServiceDeRegister(ref registration.Request, IntPtr.Zero);
        // The request still points at the instance until Windows is done with it; give it a moment.
        IntPtr instance = registration.Instance;
        registration.Instance = IntPtr.Zero;
        _ = System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => DnsServiceFreeInstance(instance));
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RegisterComplete(uint status, IntPtr queryContext, IntPtr instance);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceRegisterRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr pServiceInstance;
        public IntPtr pRegisterCompletionCallback;
        public IntPtr pQueryContext;
        public IntPtr hCredentials;
        public int unicastEnabled;
    }

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr DnsServiceConstructInstance(string pServiceName, string pHostName, IntPtr pIp4, IntPtr pIp6,
        ushort wPort, ushort wPriority, ushort wWeight, uint dwPropertiesCount,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] keys,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] values);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceRegister(ref ServiceRegisterRequest request, IntPtr cancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceDeRegister(ref ServiceRegisterRequest request, IntPtr cancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsServiceFreeInstance(IntPtr instance);
}
