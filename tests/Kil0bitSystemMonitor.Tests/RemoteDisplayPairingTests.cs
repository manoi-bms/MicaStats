using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.RemoteDisplay;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class RemoteDisplayPairingTests
{
    private readonly TestClock _clock = new(DateTimeOffset.Parse("2026-10-18T09:00:00Z"));

    [Fact]
    public void defaults_keep_the_feature_off()
    {
        AppConfig config = JsonSerializer.Deserialize<AppConfig>("{}")!;

        Assert.False(config.RemoteDisplayEnabled);
        Assert.Equal(47615, config.RemoteDisplayPort);
        Assert.True(config.RemoteDisplayAdbEnabled);
        Assert.Empty(config.RemoteDisplayAdbPath);
        Assert.Empty(config.RemoteDisplayDevices);
    }

    [Theory]
    [InlineData(80, 1024)]
    [InlineData(70000, 65534)]
    [InlineData(50000, 50000)]
    public void port_is_clamped(int input, int expected) =>
        Assert.Equal(expected, new AppConfig { RemoteDisplayPort = input }.RemoteDisplayPort);

    [Fact]
    public void pc_id_is_created_once_and_kept()
    {
        var config = new AppConfig();
        var trust = new DisplayTrust(config, _clock);

        string id = trust.PcId;

        Assert.Equal(32, id.Length);
        Assert.Equal(id, new DisplayTrust(config, _clock).PcId);
    }

    [Fact]
    public void token_is_stored_only_as_a_hash()
    {
        var config = new AppConfig();
        var trust = new DisplayTrust(config, _clock);

        string token = trust.Trust("phone-1", "OPPO A31");

        var device = Assert.Single(config.RemoteDisplayDevices);
        Assert.Equal("OPPO A31", device.Name);
        Assert.DoesNotContain(token, JsonSerializer.Serialize(config));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))), device.TokenHash);
        Assert.True(trust.IsTrusted("phone-1", token));
    }

    [Fact]
    public void wrong_token_and_removed_device_are_not_trusted()
    {
        var trust = new DisplayTrust(new AppConfig(), _clock);
        string token = trust.Trust("phone-1", "OPPO A31");
        string? removed = null;
        trust.Removed += id => removed = id;

        Assert.False(trust.IsTrusted("phone-1", token + "x"));
        Assert.False(trust.IsTrusted("phone-2", token));
        trust.Remove("phone-1");

        Assert.False(trust.IsTrusted("phone-1", token));
        Assert.Equal("phone-1", removed);
    }

    [Fact]
    public void one_notice_per_device_per_ten_minutes()
    {
        var pairing = new DisplayPairing(_clock);
        int notices = 0;
        pairing.Requested += _ => notices++;

        Assert.NotNull(pairing.Request("phone-1", "OPPO A31"));
        Assert.Null(pairing.Request("phone-1", "OPPO A31"));       // already asking
        _clock.Advance(TimeSpan.FromMinutes(2.5));                   // left unanswered: muted
        Assert.Null(pairing.Request("phone-1", "OPPO A31"));
        _clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Null(pairing.Request("phone-1", "OPPO A31"));
        _clock.Advance(TimeSpan.FromMinutes(1.5));
        Assert.NotNull(pairing.Request("phone-1", "OPPO A31"));
        pairing.Decline("phone-1");
        Assert.Null(pairing.Request("phone-1", "OPPO A31"));

        Assert.Equal(2, notices);
    }

    [Fact]
    public void new_device_ids_from_a_muted_address_stay_quiet()
    {
        var pairing = new DisplayPairing(_clock);
        Assert.NotNull(pairing.Request("phone-1", "Phone", "192.168.1.50"));
        pairing.Decline("phone-1");
        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Null(pairing.Request("phone-2", "Phone", "192.168.1.50"));
        Assert.NotNull(pairing.Request("phone-3", "Tablet", "192.168.1.60"));
        Assert.Equal("192.168.1.60", pairing.PendingRequest?.Address);
    }

    [Fact]
    public void a_sender_that_left_waits_before_asking_again_without_delaying_others()
    {
        var pairing = new DisplayPairing(_clock);
        pairing.Withdraw(pairing.Request("phone-1", "Phone", "192.168.1.50")!);

        Assert.Null(pairing.Request("phone-2", "Phone", "192.168.1.50"));
        var other = pairing.Request("tablet", "Tablet", "192.168.1.60");
        Assert.NotNull(other);
        pairing.Withdraw(other!);
        _clock.Advance(TimeSpan.FromSeconds(31));
        Assert.NotNull(pairing.Request("phone-2", "Phone", "192.168.1.50"));
    }

    [Fact]
    public void a_withdrawn_request_counts_toward_back_off_but_does_not_mute()
    {
        var pairing = new DisplayPairing(_clock);
        var request = pairing.Request("phone-1", "Phone", "192.168.1.50")!;

        pairing.Withdraw(request);

        Assert.Null(pairing.PendingRequest);
        // Leaving and coming straight back must not be a way to pop notices faster.
        Assert.Null(pairing.Request("phone-1", "Phone", "192.168.1.50"));
        _clock.Advance(TimeSpan.FromSeconds(31));
        Assert.NotNull(pairing.Request("phone-1", "Phone", "192.168.1.50"));
    }

    [Fact]
    public void leaving_after_wrong_codes_mutes_like_failing()
    {
        var pairing = new DisplayPairing(_clock);
        var request = pairing.Request("phone-1", "Phone", "192.168.1.50")!;
        pairing.Accept("phone-1");
        string wrong = pairing.CurrentCode == "000000" ? "111111" : "000000";
        pairing.TryCode(request, wrong);

        pairing.Withdraw(request);
        _clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Null(pairing.Request("phone-2", "Other", "192.168.1.50"));
    }

    [Fact]
    public void five_wrong_codes_end_the_session_and_mute_the_address()
    {
        var pairing = new DisplayPairing(_clock);
        var request = pairing.Request("phone-1", "OPPO A31", "192.168.1.50")!;
        Assert.True(pairing.Accept("phone-1"));
        string code = pairing.CurrentCode!;
        string wrong = code == "000000" ? "111111" : "000000";

        for (int i = 4; i >= 1; i--)
            Assert.Equal((PairResult.Wrong, i), (pairing.TryCode(request, wrong), pairing.AttemptsLeft(request)));
        Assert.Equal(PairResult.Expired, pairing.TryCode(request, wrong));
        Assert.Equal(PairResult.NoSession, pairing.TryCode(request, code));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(pairing.Request("phone-7", "Other", "192.168.1.50"));
    }

    [Fact]
    public void code_expires_after_two_minutes()
    {
        var pairing = new DisplayPairing(_clock);
        var request = pairing.Request("phone-1", "OPPO A31")!;
        pairing.Accept("phone-1");
        string code = pairing.CurrentCode!;
        _clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));

        Assert.Equal(PairResult.Expired, pairing.TryCode(request, code));
    }

    [Fact]
    public void accepted_code_pairs_once()
    {
        var pairing = new DisplayPairing(_clock);
        var request = pairing.Request("phone-1", "OPPO A31")!;
        pairing.Accept("phone-1");
        string code = pairing.CurrentCode!;

        Assert.Matches("^[0-9]{6}$", code);
        Assert.True(pairing.HasCode(request));
        Assert.Equal(PairResult.Paired, pairing.TryCode(request, code));
        Assert.Equal(PairResult.NoSession, pairing.TryCode(request, code));
        Assert.Null(pairing.CurrentCode);
    }

    [Fact]
    public void code_works_only_for_the_request_the_owner_approved()
    {
        var pairing = new DisplayPairing(_clock);
        var approved = pairing.Request("phone-1", "OPPO A31", "192.168.1.50")!;
        pairing.Accept("phone-1");
        string code = pairing.CurrentCode!;
        // Another connection claiming the same device id never asked and was never approved.
        var impostor = approved with { Ticket = "someone-else" };

        Assert.False(pairing.HasCode(impostor));
        Assert.Equal(PairResult.NoSession, pairing.TryCode(impostor, code));
        Assert.Equal(DisplayPairing.MaxAttempts, pairing.AttemptsLeft(approved));
        Assert.Equal(PairResult.Paired, pairing.TryCode(approved, code));
    }

    [Theory]
    [InlineData("::ffff:192.168.1.50", "192.168.1.50")]
    [InlineData("fe80::1:2:3:4", "fe80::9:9:9:9")]
    public void addresses_that_are_the_same_sender_share_a_mute(string first, string second)
    {
        var pairing = new DisplayPairing(_clock);
        pairing.Request("phone-1", "Phone", first);
        pairing.Decline("phone-1");
        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Null(pairing.Request("phone-2", "Phone", second));
    }

    [Fact]
    public void repeated_withdrawals_from_one_sender_back_off()
    {
        var pairing = new DisplayPairing(_clock);
        for (int i = 0; i < 3; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            pairing.Withdraw(pairing.Request("phone-" + i, "Phone", "10.0.0.5")!);
        }

        // Three in a row from one sender: the next waits 2 minutes, not 30 seconds.
        _clock.Advance(TimeSpan.FromSeconds(90));
        Assert.Null(pairing.Request("phone-9", "Phone", "10.0.0.5"));
        _clock.Advance(TimeSpan.FromSeconds(31));
        Assert.NotNull(pairing.Request("phone-9", "Phone", "10.0.0.5"));
    }

    [Fact]
    public void many_senders_get_at_most_six_notices_in_ten_minutes()
    {
        var pairing = new DisplayPairing(_clock);
        int notices = 0;
        for (int i = 0; i < 20; i++)
        {
            if (pairing.Request("phone-" + i, "Phone", "10.0.1." + i) is { } request)
            {
                notices++;
                pairing.Withdraw(request);
            }
            _clock.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(DisplayPairing.MaxNoticesPerWindow, notices);
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.NotNull(pairing.Request("late", "Phone", "10.0.2.1"));
    }
}
