using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Kil0bitSystemMonitor.Services.RemoteDisplay;

public enum AdbState { Authorized, Unauthorized, Offline }

public sealed record AdbPhone(string Serial, string Model, AdbState State);

/// <summary>Runs a command line tool; replaced in tests.</summary>
public interface IProcessRunner
{
    Task<(int Exit, string Output)> RunAsync(string exe, string args, TimeSpan timeout, CancellationToken ct);
}

/// <summary>
/// Display over the USB cable: for each phone with USB debugging allowed, asks adb to forward the
/// phone's 127.0.0.1:port to this PC, and again after every replug or phone restart. MicaStats does
/// not ship adb; it uses the one from the Android SDK platform-tools.
/// </summary>
public sealed class AdbBridge : IDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private readonly Func<string?> _adbPath;
    private readonly IProcessRunner _runner;
    private readonly int _port;
    private readonly TimeSpan _interval;
    private readonly HashSet<string> _forwarded = new();
    private readonly CancellationTokenSource _stop = new();
    private IReadOnlyList<AdbPhone> _phones = Array.Empty<AdbPhone>();
    private Task? _loop;

    public AdbBridge(Func<string?> adbPath, IProcessRunner runner, int port, TimeSpan? interval = null)
    {
        _adbPath = adbPath;
        _runner = runner;
        _port = port;
        _interval = interval ?? TimeSpan.FromSeconds(3);
    }

    public event Action? Changed;

    public IReadOnlyList<AdbPhone> Phones => Volatile.Read(ref _phones);

    public bool AdbFound { get; private set; } = true;

    public void Start() => _loop ??= Task.Run(LoopAsync);

    /// <summary>Settings path first (a file or its folder), then the Android SDK, then PATH.</summary>
    public static string? FindAdb(string configuredPath)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            candidates.Add(configuredPath);
            candidates.Add(Path.Combine(configuredPath, "adb.exe"));
            candidates.Add(Path.Combine(configuredPath, "platform-tools", "adb.exe"));
        }
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android", "Sdk", "platform-tools", "adb.exe"));
        foreach (string variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } sdk)
                candidates.Add(Path.Combine(sdk, "platform-tools", "adb.exe"));
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir.Trim(), "adb.exe"));
        return candidates.FirstOrDefault(c => c.EndsWith("adb.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(c));
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            await PollOnceAsync(_stop.Token).ConfigureAwait(false);
            try { await Task.Delay(_interval, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task PollOnceAsync(CancellationToken ct)
    {
        string? adb = _adbPath();
        if (adb == null)
        {
            AdbFound = false;
            Publish(Array.Empty<AdbPhone>());
            return;
        }
        AdbFound = true;
        try
        {
            var (exit, output) = await _runner.RunAsync(adb, "devices -l", CommandTimeout, ct).ConfigureAwait(false);
            if (exit != 0) return;
            var phones = Parse(output);
            // A phone that went offline or unauthorized (restart, replug) loses its mapping: redo it when back.
            _forwarded.IntersectWith(phones.Where(p => p.State == AdbState.Authorized).Select(p => p.Serial));
            foreach (var phone in phones.Where(p => p.State == AdbState.Authorized && !_forwarded.Contains(p.Serial)))
            {
                // The phone dials the default port over USB; adb carries it to whatever port the PC uses.
                var (reverseExit, _) = await _runner.RunAsync(adb, $"-s {phone.Serial} reverse tcp:{DisplayProtocol.DefaultPort} tcp:{_port}",
                    CommandTimeout, ct).ConfigureAwait(false);
                if (reverseExit == 0) _forwarded.Add(phone.Serial);
            }
            Publish(phones);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            // adb busy, killed or replaced: try again on the next round.
        }
    }

    internal static IReadOnlyList<AdbPhone> Parse(string output)
    {
        var phones = new List<AdbPhone>();
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.Ordinal) || line.StartsWith('*')) continue;
            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            AdbState? state = parts[1] switch
            {
                "device" => AdbState.Authorized,
                "unauthorized" => AdbState.Unauthorized,
                "offline" => AdbState.Offline,
                _ => null,
            };
            if (state == null) continue;
            string model = parts.Skip(2).FirstOrDefault(p => p.StartsWith("model:", StringComparison.Ordinal))?[6..] ?? parts[0];
            phones.Add(new AdbPhone(parts[0], model.Replace('_', ' '), state.Value));
        }
        return phones;
    }

    private void Publish(IReadOnlyList<AdbPhone> phones)
    {
        var previous = Phones;
        if (previous.SequenceEqual(phones)) return;
        Volatile.Write(ref _phones, phones);
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}

/// <summary>Runs adb hidden and at below-normal priority, killing it after the timeout.</summary>
public sealed class HiddenProcessRunner : IProcessRunner
{
    public async Task<(int Exit, string Output)> RunAsync(string exe, string args, TimeSpan timeout, CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(exe, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            },
        };
        process.Start();
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            _ = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException("adb did not answer in time.");
        }
    }
}
