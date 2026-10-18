using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

public enum PairResult { Paired, Wrong, Expired, NoSession }

/// <param name="Address">The network address the request came from, shown to the owner.</param>
public sealed record PairingRequest(string DeviceId, string DeviceName, string Address = "");

/// <summary>
/// Pairing a new display device. An unknown device only asks; the owner must click Pair before a
/// 6-digit code exists. A device whose request was declined or left unanswered stays quiet for
/// 10 minutes, so nobody on a shared network can keep popping notices on the PC.
/// </summary>
public sealed class DisplayPairing(TimeProvider clock)
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MuteFor = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan NoticeSpacing = TimeSpan.FromSeconds(30);
    public const int MaxAttempts = 5;

    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _mutedUntil = new();
    private PairingRequest? _request;
    private DateTimeOffset _requestedAt;
    private DateTimeOffset _lastEnded = DateTimeOffset.MinValue;
    private Session? _session;

    private sealed class Session(string deviceId, string code, DateTimeOffset expires)
    {
        public string DeviceId { get; } = deviceId;
        public string Code { get; } = code;
        public DateTimeOffset Expires { get; } = expires;
        public int AttemptsLeft { get; set; } = MaxAttempts;
    }

    /// <summary>Raised once per accepted request; the PC shows "device wants to connect — Pair?".</summary>
    public event Action<PairingRequest>? Requested;

    /// <summary>Raised when the code appears, is used, or ends, so a shown code can be updated.</summary>
    public event Action? Changed;

    /// <summary>The code to show the owner, or null when no pairing is under way.</summary>
    public string? CurrentCode
    {
        get { lock (_gate) return Live(clock.GetUtcNow())?.Code; }
    }

    public PairingRequest? PendingRequest
    {
        get { lock (_gate) { ExpireRequest(clock.GetUtcNow()); return _request; } }
    }

    /// <summary>
    /// Asks the owner to pair; null while the device or its address is muted, a request is already
    /// open, or the last one ended under 30 seconds ago. The device id is the phone's own choice, so
    /// the mute also covers the address it came from.
    /// </summary>
    public PairingRequest? Request(string deviceId, string deviceName, string address = "")
    {
        PairingRequest request;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            ExpireRequest(now);
            if (Muted(deviceId, now) || (address.Length > 0 && Muted("@" + address, now))) return null;
            if (_request != null || Live(now) != null || now - _lastEnded < NoticeSpacing) return null;
            request = _request = new PairingRequest(deviceId, deviceName, address);
            _requestedAt = now;
        }
        Requested?.Invoke(request);
        return request;
    }

    /// <summary>The owner clicked Pair: a code exists for the next 2 minutes.</summary>
    public bool Accept(string deviceId)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            ExpireRequest(now);
            if (_request?.DeviceId != deviceId) return false;
            _request = null;
            string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            _session = new Session(deviceId, code, now + CodeLifetime);
        }
        Changed?.Invoke();
        return true;
    }

    public void Decline(string deviceId)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (_request?.DeviceId == deviceId)
            {
                Mute(_request, now + MuteFor);
                _request = null;
            }
            if (_session?.DeviceId == deviceId) _session = null;
            _mutedUntil[deviceId] = now + MuteFor;
            _lastEnded = now;
        }
        Changed?.Invoke();
    }

    /// <summary>The owner accepted this device and its code is still valid.</summary>
    public bool HasCodeFor(string deviceId)
    {
        lock (_gate) return Live(clock.GetUtcNow())?.DeviceId == deviceId;
    }

    /// <summary>This device's request is still waiting for the owner.</summary>
    public bool IsWaiting(string deviceId)
    {
        lock (_gate) { ExpireRequest(clock.GetUtcNow()); return _request?.DeviceId == deviceId; }
    }

    public int AttemptsLeft(string deviceId)
    {
        lock (_gate) return _session?.DeviceId == deviceId ? _session.AttemptsLeft : 0;
    }

    public PairResult TryCode(string deviceId, string code)
    {
        PairResult result;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (_session == null) return PairResult.NoSession;
            if (now >= _session.Expires)
            {
                if (_session.DeviceId != deviceId) return PairResult.NoSession;
                _session = null;
                result = PairResult.Expired;
            }
            else if (_session.DeviceId != deviceId) return PairResult.Wrong;
            else if (CryptographicOperations.FixedTimeEquals(
                         System.Text.Encoding.ASCII.GetBytes(code ?? ""), System.Text.Encoding.ASCII.GetBytes(_session.Code)))
            {
                _session = null;
                result = PairResult.Paired;
            }
            else if (--_session.AttemptsLeft > 0) return PairResult.Wrong;
            else
            {
                _session = null;
                _mutedUntil[deviceId] = now + MuteFor;
                result = PairResult.Expired;
            }
        }
        Changed?.Invoke();
        return result;
    }

    private bool Muted(string key, DateTimeOffset now) => _mutedUntil.TryGetValue(key, out var until) && now < until;

    private void Mute(PairingRequest request, DateTimeOffset until)
    {
        _mutedUntil[request.DeviceId] = until;
        if (request.Address.Length > 0) _mutedUntil["@" + request.Address] = until;
    }

    private Session? Live(DateTimeOffset now)
    {
        if (_session != null && now >= _session.Expires) _session = null;
        return _session;
    }

    /// <summary>A request nobody answered within 2 minutes ends and mutes that device.</summary>
    private void ExpireRequest(DateTimeOffset now)
    {
        if (_request == null || now - _requestedAt < RequestLifetime) return;
        Mute(_request, _requestedAt + RequestLifetime + MuteFor);
        _lastEnded = _requestedAt + RequestLifetime;
        _request = null;
    }
}
