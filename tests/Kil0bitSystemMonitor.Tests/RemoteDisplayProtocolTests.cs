using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Diagnostics;
using Kil0bitSystemMonitor.Services.RemoteDisplay;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class RemoteDisplayProtocolTests
{
    private static readonly AlertRule CpuOver90 = new("cpu", "CPU", AlertMetric.CpuUsage, 90, true, 5, true);

    private static SystemMetrics Metrics() => new()
    {
        CpuUsage = 42,
        CpuTemperature = -1,
        GpuUsage = 10,
        GpuTemperature = -1,
        RamPercent = 50,
        RamUsedBytes = 8UL << 30,
        RamTotalBytes = 16UL << 30,
        BatteryPercent = -1,
    };

    private static JsonElement Json(DisplaySnapshot snapshot) =>
        JsonDocument.Parse(DisplayProtocol.Encode(DisplayProtocol.Snapshot(snapshot))).RootElement;

    [Fact]
    public void snapshot_omits_unknown_readings()
    {
        var json = Json(new DisplaySnapshotBuilder().Build(Metrics(), [], "Radeon"));

        Assert.Equal("snapshot", json.GetProperty("type").GetString());
        Assert.False(json.GetProperty("cpu").TryGetProperty("tempC", out _));
        Assert.False(json.GetProperty("gpu").TryGetProperty("tempC", out _));
        Assert.False(json.TryGetProperty("battery", out _));
        Assert.Equal(42, json.GetProperty("cpu").GetProperty("usage").GetDouble());
        Assert.Equal(16, json.GetProperty("ram").GetProperty("totalGb").GetDouble(), 1);
    }

    [Fact]
    public void encoded_snapshot_matches_the_android_fixture()
    {
        // The Android app's tests decode this same file, so both sides agree on protocol v1.
        string fixture = File.ReadAllText(Path.Combine(PadWindowTests.RepoRoot(),
            "android", "app", "src", "test", "resources", "snapshot-v1.json")).Trim();
        var snapshot = new DisplaySnapshotBuilder().Build(Metrics(), [], "Radeon", DateTimeOffset.FromUnixTimeMilliseconds(1));

        Assert.Equal(fixture, Encoding.UTF8.GetString(DisplayProtocol.Encode(DisplayProtocol.Snapshot(snapshot))).TrimEnd());
    }

    [Fact]
    public void panel_details_are_sent_when_known()
    {
        var metrics = Metrics();
        metrics.CpuSystem = 5.44f;
        metrics.CoreUsage = [10.4f, 80.6f];
        metrics.CommitPercent = 48.24f;
        metrics.CachedBytes = 9UL << 30;
        var builder = new DisplaySnapshotBuilder(() => "AMD Ryzen AI 9", () => TimeSpan.FromMinutes(72));

        var json = Json(builder.Build(metrics, [], ""));

        var cpu = json.GetProperty("cpu");
        Assert.Equal(5.4, cpu.GetProperty("system").GetDouble());
        Assert.Equal([10d, 81d], cpu.GetProperty("cores").EnumerateArray().Select(c => c.GetDouble()));
        Assert.Equal("AMD Ryzen AI 9", cpu.GetProperty("name").GetString());
        Assert.Equal(48.2, json.GetProperty("ram").GetProperty("commitPct").GetDouble());
        Assert.Equal(9, json.GetProperty("ram").GetProperty("cachedGb").GetDouble());
        Assert.Equal(4320, json.GetProperty("uptimeS").GetInt64());
    }

    [Fact]
    public void hot_lists_tiles_over_their_enabled_rule()
    {
        var metrics = Metrics();
        metrics.CpuUsage = 95;
        var builder = new DisplaySnapshotBuilder();

        Assert.Equal(["cpu"], builder.Build(metrics, [CpuOver90], "").Hot);
        Assert.Empty(builder.Build(metrics, [CpuOver90 with { Enabled = false }], "").Hot);
    }

    [Fact]
    public void non_finite_readings_do_not_break_the_snapshot()
    {
        var metrics = Metrics();
        metrics.CpuUsage = float.NaN;
        metrics.GpuTemperature = float.PositiveInfinity;
        metrics.Sensors = [new("s1", "Broken", Kil0bitSystemMonitor.Services.Sensors.SensorCategory.Temperature, double.NaN, "°C", "test"),
                           new("s2", "Good", Kil0bitSystemMonitor.Services.Sensors.SensorCategory.Temperature, 55, "°C", "test")];

        var json = Json(new DisplaySnapshotBuilder().Build(metrics, [CpuOver90], "GPU"));

        Assert.Equal(0, json.GetProperty("cpu").GetProperty("usage").GetDouble());
        Assert.False(json.GetProperty("gpu").TryGetProperty("tempC", out _));
        Assert.Equal(1, json.GetProperty("sensors").GetArrayLength());
    }

    [Fact]
    public void decode_rejects_lines_over_16KB_and_non_objects()
    {
        Assert.True(DisplayProtocol.TryDecode(Encoding.UTF8.GetBytes("{\"type\":\"hello\"}"), out var hello));
        Assert.Equal("hello", hello.GetProperty("type").GetString());
        Assert.False(DisplayProtocol.TryDecode(Encoding.UTF8.GetBytes("[1,2]"), out _));
        Assert.False(DisplayProtocol.TryDecode(Encoding.UTF8.GetBytes("{\"noType\":1}"), out _));
        Assert.False(DisplayProtocol.TryDecode(Encoding.UTF8.GetBytes("not json"), out _));
        string big = "{\"type\":\"x\",\"pad\":\"" + new string('a', DisplayProtocol.MaxLineBytes) + "\"}";
        Assert.False(DisplayProtocol.TryDecode(Encoding.UTF8.GetBytes(big), out _));
    }

    [Fact]
    public void encode_ends_every_message_with_one_newline()
    {
        byte[] bytes = DisplayProtocol.Encode(DisplayProtocol.Welcome("pc-1", "Laptop"));

        Assert.Equal((byte)'\n', bytes[^1]);
        Assert.Equal(1, bytes.Count(b => b == (byte)'\n'));
        var json = JsonDocument.Parse(bytes).RootElement;
        Assert.Equal(DisplayProtocol.Version, json.GetProperty("v").GetInt32());
        Assert.Equal("Laptop", json.GetProperty("pcName").GetString());
    }
}
