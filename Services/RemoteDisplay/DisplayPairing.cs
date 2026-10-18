using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

public enum PairResult { Paired, Wrong, Expired, NoSession }

/// <param name="Address">The network address the request came from, shown to the owner.</param>
/// <param name="Ticket">Binds the code to the one connection that asked; nobody else can use it.</param>
public sealed record PairingRequest(string DeviceId, string DeviceName, string Address, string Ticket);

/// <summary>
/// Pairing a new display device. An unknown device only asks; the owner must click Pair before a
/// 6-digit code exists, and that code works only on the connection whose request was approved.
/// Device ids are the phone's own choice, so mutes also cover the sender's address, and notices
/// back off when requests keep ending unanswered or declined.
/// </summary>
public sealed class DisplayPairing(TimeProvider clock)
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MuteFor = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan NoticeSpacing = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxSpacing = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BackOffWindow = TimeSpan.FromMinutes(30);
    public const int MaxAttempts = 5;

    /// <summary>Notices from all senders together in <see cref="NoticeWindow"/>, against many-address spam.</summary>
    public const int MaxNoticesPerWindow = 6;
    public static readonly TimeSpan NoticeWindow = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _mutedUntil = new();
    /// <summary>When each sender's requests ended; its own back-off, so one sender cannot delay others.</summary>
    private readonly Dictionary<string, List<DateTimeOffset>> _ended = new();
    private readonly List<DateTimeOffset> _notices = new();
    private PairingRequest? _request;
    private DateTimeOffset _requestedAt;
    private Session? _session;

    private sealed class Session(PairingRequest request, string code, DateTimeOffset expires)
    {
        public PairingRequest Request { get; } = request;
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
    /// open, or the previous one ended too recently.
    /// </summary>
    public PairingRequest? Request(string deviceId, string deviceName, string address = "")
    {
        PairingRequest request;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            ExpireRequest(now);
            string sender = Sender(address);
            if (Muted(deviceId, now) || (sender.Length > 0 && Muted(sender, now))) return null;
            if (_request != null || Live(now) != null || TooSoon(SenderKey(deviceId, sender), now)) return null;
            _notices.RemoveAll(at => now - at >= NoticeWindow);
            if (_notices.Count >= MaxNoticesPerWindow) return null;
            _notices.Add(now);
            request = _request = new PairingRequest(deviceId, deviceName, address, Guid.NewGuid().ToString("N"));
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
            string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            _session = new Session(_request, code, now + CodeLifetime);
            _request = null;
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
                End(_request, now, now + MuteFor);
                _request = null;
            }
            if (_session?.Request.DeviceId == deviceId) _session = null;
            _mutedUntil[deviceId] = now + MuteFor;
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// The phone that asked has gone (closed the app, lost Wi-Fi): end its request or code at once
    /// instead of leaving it open for two minutes. It still counts toward the notice back-off, so
    /// leaving is never a quicker way to ask again, and leaving after a wrong code mutes like failing.
    /// Does nothing once the request already ended.
    /// </summary>
    public void Withdraw(PairingRequest request)
    {
        bool changed = false;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (_request == request)
            {
                _request = null;
                End(request, now, null);
                changed = true;
            }
            if (_session?.Request == request)
            {
                bool guessed = _session.AttemptsLeft < MaxAttempts;
                _session = null;
                End(request, now, guessed ? now + MuteFor : null);
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>The owner approved this very request and its code is still valid.</summary>
    public bool HasCode(PairingRequest request)
    {
        lock (_gate) return Live(clock.GetUtcNow())?.Request == request;
    }

    /// <summary>This request is still waiting for the owner.</summary>
    public bool IsWaiting(PairingRequest request)
    {
        lock (_gate) { ExpireRequest(clock.GetUtcNow()); return _request == request; }
    }

    public int AttemptsLeft(PairingRequest request)
    {
        lock (_gate) return _session?.Request == request ? _session.AttemptsLeft : 0;
    }

    public PairResult TryCode(PairingRequest request, string code)
    {
        PairResult result;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (_session == null || _session.Request != request) return PairResult.NoSession;
            if (now >= _session.Expires)
            {
                End(request, now, null);
                _session = null;
                result = PairResult.Expired;
            }
            else if (CryptographicOperations.FixedTimeEquals(
                         Encoding.ASCII.GetBytes(code ?? ""), Encoding.ASCII.GetBytes(_session.Code)))
            {
                _session = null;
                result = PairResult.Paired;
            }
            else if (--_session.AttemptsLeft > 0) return PairResult.Wrong;
            else
            {
                _session = null;
                End(request, now, now + MuteFor);
                result = PairResult.Expired;
            }
        }
        Changed?.Invoke();
        return result;
    }

    /// <summary>
    /// The key a mute uses for a sender: IPv4 as is (also when written as IPv4-mapped IPv6), and an
    /// IPv6 sender's /64, since one device can pick many addresses inside it.
    /// </summary>
    public static string Sender(string address)
    {
        if (!IPAddress.TryParse(address, out var ip)) return address.Length > 0 ? "@" + address : "";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            byte[] bytes = ip.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            ip = new IPAddress(bytes);
        }
        return "@" + ip;
    }

    private bool Muted(string key, DateTimeOffset now) => _mutedUntil.TryGetValue(key, out var until) && now < until;

    /// <summary>A sender is its address when known, otherwise its device id.</summary>
    private static string SenderKey(string deviceId, string sender) => sender.Length > 0 ? sender : deviceId;

    /// <summary>
    /// 30 s after this sender's last ended request, doubling with each further one in the last 30
    /// minutes, up to 10 minutes. Other senders are not delayed by it.
    /// </summary>
    private bool TooSoon(string senderKey, DateTimeOffset now)
    {
        if (!_ended.TryGetValue(senderKey, out var ended)) return false;
        ended.RemoveAll(at => now - at > BackOffWindow);
        if (ended.Count == 0)
        {
            _ended.Remove(senderKey);
            return false;
        }
        double seconds = Math.Min(NoticeSpacing.TotalSeconds * Math.Pow(2, ended.Count - 1), MaxSpacing.TotalSeconds);
        return now - ended.Max() < TimeSpan.FromSeconds(seconds);
    }

    private void End(PairingRequest request, DateTimeOffset at, DateTimeOffset? muteUntil)
    {
        string key = SenderKey(request.DeviceId, Sender(request.Address));
        if (!_ended.TryGetValue(key, out var ended)) _ended[key] = ended = new List<DateTimeOffset>();
        ended.Add(at);
        if (muteUntil is not { } until) return;
        _mutedUntil[request.DeviceId] = until;
        string sender = Sender(request.Address);
        if (sender.Length > 0) _mutedUntil[sender] = until;
    }

    private Session? Live(DateTimeOffset now)
    {
        if (_session != null && now >= _session.Expires) _session = null;
        return _session;
    }

    /// <summary>A request nobody answered within 2 minutes ends and mutes that device and sender.</summary>
    private void ExpireRequest(DateTimeOffset now)
    {
        if (_request == null || now - _requestedAt < RequestLifetime) return;
        DateTimeOffset ended = _requestedAt + RequestLifetime;
        End(_request, ended, ended + MuteFor);
        _request = null;
    }
}
