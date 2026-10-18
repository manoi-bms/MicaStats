using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

public enum PairResult { Paired, Wrong, Expired, NoSession }

public sealed record PairingRequest(string DeviceId, string DeviceName);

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
    public const int MaxAttempts = 5;

    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _mutedUntil = new();
    private PairingRequest? _request;
    private DateTimeOffset _requestedAt;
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

    /// <summary>Asks the owner to pair; null while the device is muted or a request is already open.</summary>
    public PairingRequest? Request(string deviceId, string deviceName)
    {
        PairingRequest request;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            ExpireRequest(now);
            if (_mutedUntil.TryGetValue(deviceId, out var until) && now < until) return null;
            if (_request != null || Live(now) != null) return null;
            request = _request = new PairingRequest(deviceId, deviceName);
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
            if (_request?.DeviceId == deviceId) _request = null;
            if (_session?.DeviceId == deviceId) _session = null;
            _mutedUntil[deviceId] = clock.GetUtcNow() + MuteFor;
        }
        Changed?.Invoke();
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

    private Session? Live(DateTimeOffset now)
    {
        if (_session != null && now >= _session.Expires) _session = null;
        return _session;
    }

    /// <summary>A request nobody answered within 2 minutes ends and mutes that device.</summary>
    private void ExpireRequest(DateTimeOffset now)
    {
        if (_request == null || now - _requestedAt < RequestLifetime) return;
        _mutedUntil[_request.DeviceId] = _requestedAt + RequestLifetime + MuteFor;
        _request = null;
    }
}
