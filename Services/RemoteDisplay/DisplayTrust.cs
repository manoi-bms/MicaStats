using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Kil0bitSystemMonitor.Models;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

/// <summary>
/// Which phones and tablets may watch this PC. A device proves itself with the token it got at
/// pairing; the config keeps only that token's SHA-256, so a copied config file pairs nothing.
/// </summary>
public sealed class DisplayTrust(AppConfig config, TimeProvider clock)
{
    private readonly object _gate = new();

    public event Action<string>? Removed;

    /// <summary>This PC's stable id, created on first use.</summary>
    public string PcId
    {
        get
        {
            lock (_gate)
            {
                if (config.RemoteDisplayPcId.Length == 0) config.RemoteDisplayPcId = Guid.NewGuid().ToString("N");
                return config.RemoteDisplayPcId;
            }
        }
    }

    /// <summary>The device id belongs to a paired device (whether or not the caller has its token).</summary>
    public bool Knows(string deviceId)
    {
        lock (_gate) return config.RemoteDisplayDevices.Any(d => d.Id == deviceId);
    }

    public bool IsTrusted(string deviceId, string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        RemoteDisplayDevice? device;
        lock (_gate) device = config.RemoteDisplayDevices.FirstOrDefault(d => d.Id == deviceId);
        if (device == null) return false;
        byte[] expected = Convert.FromHexString(device.TokenHash);
        return CryptographicOperations.FixedTimeEquals(expected, Hash(token));
    }

    /// <summary>Trusts the device and returns its new token, shown to nobody but the device.</summary>
    public string Trust(string deviceId, string name)
    {
        string token = Base64Url(RandomNumberGenerator.GetBytes(32));
        DateTime now = clock.GetUtcNow().UtcDateTime;
        var device = new RemoteDisplayDevice(deviceId, name, Convert.ToHexString(Hash(token)), now, now);
        lock (_gate)
            config.RemoteDisplayDevices = config.RemoteDisplayDevices.Where(d => d.Id != deviceId).Append(device).ToList();
        return token;
    }

    public void Remove(string deviceId)
    {
        bool removed;
        lock (_gate)
        {
            var kept = config.RemoteDisplayDevices.Where(d => d.Id != deviceId).ToList();
            removed = kept.Count != config.RemoteDisplayDevices.Count;
            if (removed) config.RemoteDisplayDevices = kept;
        }
        if (removed) Removed?.Invoke(deviceId);
    }

    /// <summary>Records a connection, at most once a minute so the config is not rewritten every second.</summary>
    public void Touch(string deviceId)
    {
        DateTime now = clock.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            var devices = config.RemoteDisplayDevices;
            int index = devices.FindIndex(d => d.Id == deviceId);
            if (index < 0 || now - devices[index].LastSeen < TimeSpan.FromMinutes(1)) return;
            var updated = devices.ToList();
            updated[index] = updated[index] with { LastSeen = now };
            config.RemoteDisplayDevices = updated;
        }
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
