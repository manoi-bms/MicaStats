using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

/// <summary>One second of status for a display device. Unknown readings are null and left out of the JSON.</summary>
public sealed record DisplaySnapshot(
    long T,
    DisplayCpu Cpu,
    DisplayGpu Gpu,
    DisplayRam Ram,
    DisplayNet Net,
    DisplayDisk? Disk,
    DisplayBattery? Battery,
    IReadOnlyList<DisplaySensor> Sensors,
    IReadOnlyList<string> Hot,
    long? UptimeS = null);

/// <param name="System">Kernel-mode share of the usage, for the User/System split.</param>
/// <param name="Cores">Each logical core's load, whole percent; left out of history lines.</param>
public sealed record DisplayCpu(double Usage, double? Ghz, double? TempC, double? System = null, IReadOnlyList<double>? Cores = null, string? Name = null);
public sealed record DisplayGpu(double Usage, double? TempC, double? VramGb, string Name);
public sealed record DisplayRam(double Pct, double UsedGb, double TotalGb, double? CommitPct = null, double? CachedGb = null);
public sealed record DisplayNet(double DownBps, double UpBps, string Adapter);
public sealed record DisplayDisk(string Name, double Activity, double FreeGb);
public sealed record DisplayBattery(int Pct, bool Charging, int? MinutesLeft);
public sealed record DisplaySensor(string Name, double Value, string Unit);
public sealed record DisplayProcess(string Name, double Cpu, double RamMb);

/// <summary>
/// The display link's wire format, version 1: newline-delimited JSON objects, camelCase, each with
/// a <c>type</c>. The Android app mirrors these shapes exactly.
/// </summary>
public static class DisplayProtocol
{
    public const int Version = 1;
    public const int MaxLineBytes = 16384;

    /// <summary>The UDP discovery probe a phone broadcasts.</summary>
    public const string ProbeText = "MICASTATS?";

    /// <summary>The TCP port a phone tries first, and the one it uses over USB.</summary>
    public const int DefaultPort = 47615;

    /// <summary>Where phones send the discovery probe; fixed, whatever port the server uses.</summary>
    public const int ProbePort = 47616;

    /// <summary>Samples per history line, so a full minute never makes a line the phone refuses.</summary>
    public const int HistoryChunk = 20;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static JsonObject Welcome(string pcId, string pcName) =>
        Message("welcome", new { v = Version, pcId, pcName });

    public static JsonObject Here(string pcId, string pcName, int port) =>
        Message("here", new { v = Version, pcId, pcName, port });

    /// <summary>States: waiting, enter-code, wrong-code, declined, expired, muted.</summary>
    public static JsonObject Pairing(string state, int? attemptsLeft = null) =>
        Message("pairing", new { state, attemptsLeft });

    public static JsonObject Paired(string token) => Message("paired", new { token });

    public static JsonObject Snapshot(DisplaySnapshot snapshot) => Message("snapshot", snapshot);

    public static JsonObject History(IEnumerable<DisplaySnapshot> samples) =>
        Message("history", new { samples = samples.ToArray() });

    public static JsonObject Alert(string label, string detail, DateTimeOffset at) =>
        Message("alert", new { label, detail, at = at.ToUnixTimeMilliseconds() });

    public static JsonObject Processes(IEnumerable<DisplayProcess> top) =>
        Message("processes", new { top = top.ToArray() });

    public static JsonObject Bye(string reason) => Message("bye", new { reason });

    /// <summary>Sent while pairing waits on the owner, so the phone sees the link is alive.</summary>
    public static JsonObject Ping() => Message("ping", new { });

    /// <summary>The message as one UTF-8 line ending in a single newline.</summary>
    public static byte[] Encode(JsonObject message)
    {
        string json = message.ToJsonString(Options);
        return Encoding.UTF8.GetBytes(json + "\n");
    }

    /// <summary>Accepts one line holding a JSON object with a string <c>type</c>, at most <see cref="MaxLineBytes"/>.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> line, out JsonElement message)
    {
        message = default;
        if (line.Length == 0 || line.Length > MaxLineBytes) return false;
        try
        {
            using var document = JsonDocument.Parse(line.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                return false;
            message = root.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static JsonObject Message(string type, object body)
    {
        var node = JsonSerializer.SerializeToNode(body, body.GetType(), Options)!.AsObject();
        var message = new JsonObject { ["type"] = type };
        foreach (var (key, value) in node.ToList())
        {
            node.Remove(key);
            message[key] = value;
        }
        return message;
    }
}
