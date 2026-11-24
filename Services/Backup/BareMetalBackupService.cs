using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Kil0bitSystemMonitor.Services.Backup;

public enum BareMetalStage
{
    Idle = 0,
    RequestingElevation = 1,
    CreatingShadowCopy = 2,
    ImagingVolumes = 3,
    Verifying = 4,
    Cancelling = 5,
    Completed = 6,
    Failed = 7,
    Cancelled = 8,
}

public enum BareMetalValidationError
{
    None = 0,
    EmptyTarget = 1,
    InvalidTargetSyntax = 2,
    CannotTargetSystemDrive = 3,
    TargetIncludedInSources = 4,
    TargetOffline = 5,
    UnsupportedFileSystem = 6,
    InsufficientFreeSpace = 7,
}

public sealed record BareMetalVolumeInfo(
    string DriveLetter,
    string VolumeLabel,
    string FileSystem,
    DriveType DriveType,
    long TotalBytes,
    long FreeBytes)
{
    public long UsedBytes => Math.Max(0L, TotalBytes - FreeBytes);
}

public sealed record BareMetalExistingImage(
    string ImageFolderPath,
    DateTime LastModifiedUtc);

public interface IBareMetalDriveProbe
{
    string SystemDriveLetter { get; }
    string MachineName { get; }
    IReadOnlyList<BareMetalVolumeInfo> GetReadyVolumes();
    BareMetalExistingImage? TryInspectExistingImage(string normalizedTarget);
}

public sealed class WindowsBareMetalDriveProbe : IBareMetalDriveProbe
{
    public static WindowsBareMetalDriveProbe Instance { get; } = new();

    private WindowsBareMetalDriveProbe() { }

    public string SystemDriveLetter
    {
        get
        {
            string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (sys.Length >= 2 && char.IsAsciiLetter(sys[0]) && sys[1] == ':')
                return char.ToUpperInvariant(sys[0]) + ":";
            return "C:";
        }
    }

    public string MachineName => Environment.MachineName;

    public IReadOnlyList<BareMetalVolumeInfo> GetReadyVolumes()
    {
        var list = new List<BareMetalVolumeInfo>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    string root = d.Name;
                    if (root.Length < 2 || !char.IsAsciiLetter(root[0]) || root[1] != ':') continue;
                    string letter = char.ToUpperInvariant(root[0]) + ":";
                    list.Add(new BareMetalVolumeInfo(
                        DriveLetter: letter,
                        VolumeLabel: (d.VolumeLabel ?? string.Empty).Trim(),
                        FileSystem: (d.DriveFormat ?? string.Empty).Trim(),
                        DriveType: d.DriveType,
                        TotalBytes: d.TotalSize,
                        FreeBytes: d.AvailableFreeSpace));
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return list;
    }

    public BareMetalExistingImage? TryInspectExistingImage(string normalizedTarget)
    {
        if (string.IsNullOrWhiteSpace(normalizedTarget)) return null;
        try
        {
            string root = normalizedTarget.Length == 2 && normalizedTarget[1] == ':'
                ? normalizedTarget + "\\"
                : normalizedTarget;
            string machineDir = Path.Combine(root, "WindowsImageBackup", MachineName);
            if (!Directory.Exists(machineDir)) return null;
            var info = new DirectoryInfo(machineDir);
            return new BareMetalExistingImage(machineDir, info.LastWriteTimeUtc);
        }
        catch
        {
            return null;
        }
    }
}

public sealed record BareMetalValidationResult(
    bool IsValid,
    BareMetalValidationError Error,
    string NormalizedTarget,
    bool IsUncShare,
    IReadOnlyList<string> IncludedExtraVolumes,
    long EstimatedSourceBytes,
    long? TargetFreeBytes,
    string ImageFolderPreview,
    string Message,
    bool HasSpaceWarning = false);

public static class BareMetalValidator
{
    private static readonly char[] ForbiddenChars = ['"', '\'', ';', '|', '&', '<', '>', '\r', '\n', '\0'];

    public static bool TryNormalizeTarget(string? rawTarget, out string normalized, out bool isUnc)
    {
        normalized = string.Empty;
        isUnc = false;
        if (string.IsNullOrWhiteSpace(rawTarget))
            return false;

        string trimmed = rawTarget.Trim();
        if (trimmed.IndexOfAny(ForbiddenChars) >= 0)
            return false;

        // Local or external drive path: "E:", "E:\", or "E:\SomeSubfolder" -> "E:" (wbadmin writes to E:\WindowsImageBackup\)
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            if (trimmed.Length > 2 && trimmed[2] != '\\' && trimmed[2] != '/')
                return false;
            normalized = char.ToUpperInvariant(trimmed[0]) + ":";
            isUnc = false;
            return true;
        }

        // UNC network share: "\\NAS\Backups" or "\\NAS\Backups\Subfolder"
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            string clean = trimmed.Replace('/', '\\').TrimEnd('\\');
            string[] parts = clean[2..].Split('\\', StringSplitOptions.None);
            if (parts.Length < 2 || parts.Any(string.IsNullOrWhiteSpace))
                return false;
            normalized = clean;
            isUnc = true;
            return true;
        }

        return false;
    }

    public static IReadOnlyList<string> NormalizeExtraVolumes(IEnumerable<string>? extraVolumes, string systemDriveLetter)
    {
        if (extraVolumes == null) return Array.Empty<string>();
        var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in extraVolumes)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string t = raw.Trim().TrimEnd('\\', '/');
            if (t.Length == 2 && char.IsAsciiLetter(t[0]) && t[1] == ':')
            {
                string norm = char.ToUpperInvariant(t[0]) + ":";
                if (!string.Equals(norm, systemDriveLetter, StringComparison.OrdinalIgnoreCase))
                    set.Add(norm);
            }
        }
        return set.ToList();
    }

    public static BareMetalValidationResult Validate(
        string? rawTarget,
        IEnumerable<string>? extraVolumes,
        IBareMetalDriveProbe? driveProbe = null)
    {
        var probe = driveProbe ?? WindowsBareMetalDriveProbe.Instance;
        string sysDrive = probe.SystemDriveLetter;
        var normalizedExtras = NormalizeExtraVolumes(extraVolumes, sysDrive);

        if (string.IsNullOrWhiteSpace(rawTarget))
        {
            return new BareMetalValidationResult(
                false, BareMetalValidationError.EmptyTarget, string.Empty, false, normalizedExtras,
                0, null, string.Empty,
                "Choose an external NTFS drive (e.g. E:) or network share (\\\\NAS\\Backups) for the bare-metal system image.");
        }

        if (!TryNormalizeTarget(rawTarget, out string target, out bool isUnc))
        {
            return new BareMetalValidationResult(
                false, BareMetalValidationError.InvalidTargetSyntax, string.Empty, false, normalizedExtras,
                0, null, string.Empty,
                "Enter a valid drive letter (e.g. E:\\) or SMB network share (e.g. \\\\NAS\\Backups).");
        }

        var volumes = probe.GetReadyVolumes();
        var volMap = volumes.ToDictionary(v => v.DriveLetter, StringComparer.OrdinalIgnoreCase);

        long estimatedBytes = 0;
        if (volMap.TryGetValue(sysDrive, out var sysVol))
            estimatedBytes += sysVol.UsedBytes;

        foreach (string extra in normalizedExtras)
        {
            if (volMap.TryGetValue(extra, out var ev))
                estimatedBytes += ev.UsedBytes;
        }

        string previewFolder = isUnc
            ? $"{target}\\WindowsImageBackup\\{probe.MachineName}"
            : $"{target}\\WindowsImageBackup\\{probe.MachineName}";

        if (!isUnc)
        {
            if (string.Equals(target, sysDrive, StringComparison.OrdinalIgnoreCase))
            {
                return new BareMetalValidationResult(
                    false, BareMetalValidationError.CannotTargetSystemDrive, target, false, normalizedExtras,
                    estimatedBytes, null, previewFolder,
                    $"Cannot store a bare-metal system image on your Windows boot drive ({sysDrive}). Choose an external USB disk, a secondary drive, or a network share.");
            }

            if (normalizedExtras.Contains(target, StringComparer.OrdinalIgnoreCase))
            {
                return new BareMetalValidationResult(
                    false, BareMetalValidationError.TargetIncludedInSources, target, false, normalizedExtras,
                    estimatedBytes, null, previewFolder,
                    $"Drive {target} cannot be both the backup destination and an included source volume.");
            }

            if (!volMap.TryGetValue(target, out var targetVol))
            {
                return new BareMetalValidationResult(
                    false, BareMetalValidationError.TargetOffline, target, false, normalizedExtras,
                    estimatedBytes, null, previewFolder,
                    $"Destination drive {target} is not connected or ready.");
            }

            if (!string.Equals(targetVol.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(targetVol.FileSystem, "ReFS", StringComparison.OrdinalIgnoreCase))
            {
                string fs = string.IsNullOrEmpty(targetVol.FileSystem) ? "unknown" : targetVol.FileSystem;
                return new BareMetalValidationResult(
                    false, BareMetalValidationError.UnsupportedFileSystem, target, false, normalizedExtras,
                    estimatedBytes, targetVol.FreeBytes, previewFolder,
                    $"Drive {target} is formatted as {fs}. Windows Bare-Metal System Image requires an NTFS or ReFS drive (or an SMB network share).");
            }

            // Hard block only when free space is critically tiny (< 8 GB and smaller than 25% of source);
            // otherwise warn if free space < estimated source used bytes (note: overwriting a prior WindowsImageBackup on the same disk reuses space!).
            const long MinHardBytes = 8L * 1024 * 1024 * 1024;
            bool existingImageOnDisk = probe.TryInspectExistingImage(target) != null;
            if (!existingImageOnDisk && targetVol.FreeBytes < MinHardBytes && estimatedBytes > targetVol.FreeBytes)
            {
                return new BareMetalValidationResult(
                    false, BareMetalValidationError.InsufficientFreeSpace, target, false, normalizedExtras,
                    estimatedBytes, targetVol.FreeBytes, previewFolder,
                    $"Insufficient free space on {target} ({FormatGiB(targetVol.FreeBytes)} free, ~{FormatGiB(estimatedBytes)} used on included volumes).");
            }

            bool tightSpace = !existingImageOnDisk && estimatedBytes > 0 && targetVol.FreeBytes < estimatedBytes;
            string okMsg = tightSpace
                ? $"Ready ({targetVol.FileSystem}, {FormatGiB(targetVol.FreeBytes)} free vs ~{FormatGiB(estimatedBytes)} used — space may be tight) → {previewFolder}"
                : $"Ready ({targetVol.FileSystem}, {FormatGiB(targetVol.FreeBytes)} free, ~{FormatGiB(estimatedBytes)} to image) → {previewFolder}";

            return new BareMetalValidationResult(
                true, BareMetalValidationError.None, target, false, normalizedExtras,
                estimatedBytes, targetVol.FreeBytes, previewFolder, okMsg, HasSpaceWarning: tightSpace);
        }

        return new BareMetalValidationResult(
            true, BareMetalValidationError.None, target, true, normalizedExtras,
            estimatedBytes, null, previewFolder,
            $"Ready (SMB network share, ~{FormatGiB(estimatedBytes)} to image) → {previewFolder}");
    }

    internal static string FormatGiB(long bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):0.1} GB");
}

public sealed record BareMetalHelperRequest(
    string Target,
    IReadOnlyList<string> ExtraVolumes,
    string StatusFilePath,
    string CancelEventName);

public static class BareMetalHelperArguments
{
    public const string Flag = "--baremetal-helper";
    private static readonly Regex StatusFilePattern = new(@"^run-[0-9a-f]{32}\.json$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CancelEventPattern = new(@"^Local\\MicaStats_BareMetal_Cancel_[0-9a-f]{32}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<string> BuildHelperArgs(BareMetalHelperRequest request)
    {
        var args = new List<string>
        {
            Flag,
            "--target", request.Target,
            "--status-file", request.StatusFilePath,
            "--cancel-event", request.CancelEventName,
        };
        if (request.ExtraVolumes.Count > 0)
        {
            args.Add("--include");
            args.Add(string.Join(",", request.ExtraVolumes));
        }
        return args;
    }

    public static IReadOnlyList<string> BuildWbadminArgs(BareMetalHelperRequest request)
    {
        var args = new List<string>
        {
            "start",
            "backup",
            $"-backupTarget:{request.Target}",
            "-allCritical",
        };
        if (request.ExtraVolumes.Count > 0)
        {
            args.Add($"-include:{string.Join(",", request.ExtraVolumes)}");
        }
        args.Add("-vssCopy");
        args.Add("-quiet");
        return args;
    }

    public static bool TryParse(
        string[]? args,
        out BareMetalHelperRequest? request,
        string? stateDirectoryOverride = null,
        string? systemDriveOverride = null)
    {
        request = null;
        if (args == null || args.Length < 7 || !string.Equals(args[0], Flag, StringComparison.Ordinal))
            return false;

        string? target = null;
        string? includeRaw = null;
        string? statusFile = null;
        string? cancelEvent = null;

        for (int i = 1; i < args.Length; i++)
        {
            string flag = args[i];
            if (i + 1 >= args.Length) return false;
            string val = args[++i];

            switch (flag)
            {
                case "--target":
                    if (target != null) return false;
                    target = val;
                    break;
                case "--include":
                    if (includeRaw != null) return false;
                    includeRaw = val;
                    break;
                case "--status-file":
                    if (statusFile != null) return false;
                    statusFile = val;
                    break;
                case "--cancel-event":
                    if (cancelEvent != null) return false;
                    cancelEvent = val;
                    break;
                default:
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(statusFile) || string.IsNullOrWhiteSpace(cancelEvent))
            return false;

        if (!BareMetalValidator.TryNormalizeTarget(target, out string normTarget, out bool isUnc) ||
            !string.Equals(normTarget, target, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string sysDrive = systemDriveOverride ?? WindowsBareMetalDriveProbe.Instance.SystemDriveLetter;
        if (!isUnc && string.Equals(normTarget, sysDrive, StringComparison.OrdinalIgnoreCase))
            return false;

        var extras = new List<string>();
        if (!string.IsNullOrWhiteSpace(includeRaw))
        {
            foreach (string part in includeRaw.Split(',', StringSplitOptions.None))
            {
                if (part.Length != 2 || !char.IsAsciiLetter(part[0]) || part[1] != ':')
                    return false;
                string v = char.ToUpperInvariant(part[0]) + ":";
                if (string.Equals(v, sysDrive, StringComparison.OrdinalIgnoreCase) ||
                    (!isUnc && string.Equals(v, normTarget, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
                extras.Add(v);
            }
        }

        if (!CancelEventPattern.IsMatch(cancelEvent))
            return false;

        string allowedDir = Path.GetFullPath(stateDirectoryOverride ?? BareMetalBackupService.DefaultStateDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        string fullStatus;
        try { fullStatus = Path.GetFullPath(statusFile); }
        catch { return false; }

        if (!fullStatus.StartsWith(allowedDir, StringComparison.OrdinalIgnoreCase))
            return false;

        string fileName = Path.GetFileName(fullStatus);
        if (!StatusFilePattern.IsMatch(fileName))
            return false;

        // Ensure no subdirectory traversal under allowedDir.
        if (!string.Equals(Path.GetDirectoryName(fullStatus) + Path.DirectorySeparatorChar, allowedDir, StringComparison.OrdinalIgnoreCase))
            return false;

        request = new BareMetalHelperRequest(normTarget, extras, fullStatus, cancelEvent);
        return true;
    }
}

public sealed record BareMetalStatusSnapshot(
    [property: JsonPropertyName("stage")] BareMetalStage Stage,
    [property: JsonPropertyName("percent")] double Percent,
    [property: JsonPropertyName("currentVolume")] string CurrentVolume,
    [property: JsonPropertyName("detailLine")] string DetailLine,
    [property: JsonPropertyName("startedUtc")] DateTime? StartedUtc,
    [property: JsonPropertyName("finishedUtc")] DateTime? FinishedUtc = null,
    [property: JsonPropertyName("exitCode")] int? ExitCode = null,
    [property: JsonPropertyName("error")] string? ErrorMessage = null)
{
    [JsonIgnore]
    public bool IsActive => Stage is BareMetalStage.RequestingElevation
        or BareMetalStage.CreatingShadowCopy
        or BareMetalStage.ImagingVolumes
        or BareMetalStage.Verifying
        or BareMetalStage.Cancelling;

    public static BareMetalStatusSnapshot Idle { get; } = new(
        BareMetalStage.Idle, 0, string.Empty, string.Empty, null);
}

public sealed record BareMetalRunRecord(
    [property: JsonPropertyName("startedUtc")] DateTime StartedUtc,
    [property: JsonPropertyName("finishedUtc")] DateTime FinishedUtc,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("includedVolumes")] IReadOnlyList<string> IncludedVolumes,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("detail")] string Detail);

public static class BareMetalProgressParser
{
    private static readonly Regex PercentRegex = new(@"\((\d{1,3})\s*%\)|(?<!\d)(\d{1,3})\s*%", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VolumeRegex = new(@"\(([A-Za-z]:)\)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static BareMetalStatusSnapshot ApplyLine(BareMetalStatusSnapshot current, string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
            return current;

        string line = rawLine.Trim();
        BareMetalStage stage = current.Stage;
        double pct = current.Percent;
        string vol = current.CurrentVolume;

        Match volMatch = VolumeRegex.Match(line);
        if (volMatch.Success)
            vol = volMatch.Groups[1].Value.ToUpperInvariant();
        else if (line.Contains("EFI", StringComparison.OrdinalIgnoreCase))
            vol = "EFI";

        Match pctMatch = PercentRegex.Match(line);
        if (pctMatch.Success)
        {
            string digits = pctMatch.Groups[1].Success ? pctMatch.Groups[1].Value : pctMatch.Groups[2].Value;
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                stage = BareMetalStage.ImagingVolumes;
                // Scale volume copy progress into 10%..95% overall window.
                pct = Math.Max(pct, Math.Clamp(10.0 + 0.85 * Math.Clamp(parsed, 0, 100), 10.0, 95.0));
            }
        }
        else if (line.Contains("shadow copy", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("VSS", StringComparison.OrdinalIgnoreCase))
        {
            if (stage is BareMetalStage.Idle or BareMetalStage.RequestingElevation or BareMetalStage.CreatingShadowCopy)
            {
                stage = BareMetalStage.CreatingShadowCopy;
                pct = Math.Max(pct, 6.0);
            }
        }
        else if (line.Contains("Verifying", StringComparison.OrdinalIgnoreCase))
        {
            stage = BareMetalStage.Verifying;
            pct = Math.Max(pct, 96.0);
        }

        return current with
        {
            Stage = stage,
            Percent = pct,
            CurrentVolume = vol,
            DetailLine = line,
        };
    }
}

/// <summary>
/// Coordinates bootable Windows Bare-Metal System &amp; Disk Image backups (<c>WindowsImageBackup\*.vhdx</c>)
/// across the UAC boundary via <c>MicaStats.exe --baremetal-helper</c> and <c>System32\wbadmin.exe</c>.
/// </summary>
public sealed class BareMetalBackupService : IDisposable
{
    public const int MaxRetainedHistory = 20;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };
    private static readonly JsonSerializerOptions PrettyJsonOpts = new() { WriteIndented = true };

    public static string DefaultStateDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MicaStats", "BareMetal");

    private readonly IBareMetalDriveProbe _probe;
    private readonly string _stateDir;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private EventWaitHandle? _activeCancelEvent;
    private BareMetalStatusSnapshot _status = BareMetalStatusSnapshot.Idle;
    private List<BareMetalRunRecord> _history = new();
    private bool _disposed;

    public event Action? Changed;

    public BareMetalBackupService(IBareMetalDriveProbe? probe = null, string? stateDirectory = null)
    {
        _probe = probe ?? WindowsBareMetalDriveProbe.Instance;
        _stateDir = Path.GetFullPath(stateDirectory ?? DefaultStateDirectory);
        LoadHistory();
    }

    public IBareMetalDriveProbe DriveProbe => _probe;

    public BareMetalStatusSnapshot CurrentStatus
    {
        get { lock (_lock) return _status; }
    }

    public IReadOnlyList<BareMetalRunRecord> RecentRuns
    {
        get { lock (_lock) return _history.ToList(); }
    }

    public BareMetalValidationResult ValidateTarget(string? rawTarget, IEnumerable<string>? extraVolumes) =>
        BareMetalValidator.Validate(rawTarget, extraVolumes, _probe);

    public IReadOnlyList<BareMetalVolumeInfo> GetSelectableExtraVolumes(string? currentTarget)
    {
        BareMetalValidator.TryNormalizeTarget(currentTarget, out string normTarget, out bool isUnc);
        string sys = _probe.SystemDriveLetter;
        return _probe.GetReadyVolumes()
            .Where(v => v.DriveType is DriveType.Fixed or DriveType.Removable &&
                        !string.Equals(v.DriveLetter, sys, StringComparison.OrdinalIgnoreCase) &&
                        (isUnc || !string.Equals(v.DriveLetter, normTarget, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(v => v.DriveLetter, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void CancelCurrentRun()
    {
        lock (_lock)
        {
            if (_activeCancelEvent != null)
            {
                try { _activeCancelEvent.Set(); } catch { }
                if (_status.IsActive)
                {
                    _status = _status with
                    {
                        Stage = BareMetalStage.Cancelling,
                        DetailLine = "Stopping bare-metal backup…",
                    };
                }
            }
        }
        Changed?.Invoke();
    }

    public static bool LaunchWindowsRecoveryDriveCreator(out string? error)
    {
        error = null;
        try
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "RecoveryDrive.exe");
            if (!File.Exists(exe))
            {
                error = "RecoveryDrive.exe was not found in System32.";
                return false;
            }
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            error = "Administrator permission was declined.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public async Task<BareMetalRunRecord?> StartBareMetalBackupAsync(
        string? rawTarget,
        IEnumerable<string>? extraVolumes = null,
        CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
            return null;

        string? statusFile = null;
        EventWaitHandle? cancelEvent = null;
        DateTime startedUtc = DateTime.UtcNow;

        try
        {
            var validation = ValidateTarget(rawTarget, extraVolumes);
            if (!validation.IsValid)
            {
                SetStatus(new BareMetalStatusSnapshot(
                    BareMetalStage.Failed, 0, string.Empty, validation.Message, startedUtc, DateTime.UtcNow, -1, validation.Message));
                return null;
            }

            Directory.CreateDirectory(_stateDir);
            string id = Guid.NewGuid().ToString("N");
            statusFile = Path.Combine(_stateDir, $"run-{id}.json");
            string cancelName = $"Local\\MicaStats_BareMetal_Cancel_{id}";
            cancelEvent = new EventWaitHandle(false, EventResetMode.ManualReset, cancelName);

            lock (_lock)
            {
                _activeCancelEvent = cancelEvent;
                _status = new BareMetalStatusSnapshot(
                    BareMetalStage.RequestingElevation,
                    2.0,
                    _probe.SystemDriveLetter,
                    "Waiting for Administrator confirmation (UAC)…",
                    startedUtc);
            }
            Changed?.Invoke();

            string exePath = Environment.ProcessPath
                ?? Path.Combine(AppContext.BaseDirectory, "MicaStats.exe");

            var req = new BareMetalHelperRequest(
                validation.NormalizedTarget,
                validation.IncludedExtraVolumes,
                statusFile,
                cancelName);

            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            foreach (string arg in BareMetalHelperArguments.BuildHelperArgs(req))
                psi.ArgumentList.Add(arg);

            Process? helper;
            try
            {
                helper = Process.Start(psi);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                const string declined = "Administrator permission was declined — bare-metal backup was not started.";
                SetStatus(new BareMetalStatusSnapshot(
                    BareMetalStage.Cancelled, 0, string.Empty, declined, startedUtc, DateTime.UtcNow, 1223, declined));
                return null;
            }

            if (helper == null)
            {
                const string startErr = "Could not start the elevated bare-metal backup helper.";
                SetStatus(new BareMetalStatusSnapshot(
                    BareMetalStage.Failed, 0, string.Empty, startErr, startedUtc, DateTime.UtcNow, -1, startErr));
                return null;
            }

            using (helper)
            using (ct.Register(() => { try { cancelEvent.Set(); } catch { } }))
            {
                SetStatus(new BareMetalStatusSnapshot(
                    BareMetalStage.CreatingShadowCopy,
                    5.0,
                    _probe.SystemDriveLetter,
                    "Creating Volume Shadow Copy (VSS) of critical boot & OS partitions…",
                    startedUtc));

                while (!helper.HasExited)
                {
                    await Task.Delay(350, CancellationToken.None).ConfigureAwait(false);
                    TryReadStatusFile(statusFile);
                }

                TryReadStatusFile(statusFile);
                int exitCode = helper.ExitCode;
                var latest = CurrentStatus;
                DateTime finishedUtc = DateTime.UtcNow;

                BareMetalStatusSnapshot finalStatus;
                if (exitCode == 0 || latest.Stage == BareMetalStage.Completed)
                {
                    finalStatus = latest with
                    {
                        Stage = BareMetalStage.Completed,
                        Percent = 100.0,
                        DetailLine = string.IsNullOrWhiteSpace(latest.DetailLine)
                            ? $"Bare-metal system image saved to {validation.ImageFolderPreview}"
                            : latest.DetailLine,
                        FinishedUtc = finishedUtc,
                        ExitCode = 0,
                        ErrorMessage = null,
                    };
                }
                else if (latest.Stage is BareMetalStage.Cancelling or BareMetalStage.Cancelled || cancelEvent.WaitOne(0))
                {
                    finalStatus = latest with
                    {
                        Stage = BareMetalStage.Cancelled,
                        DetailLine = "Bare-metal backup cancelled.",
                        FinishedUtc = finishedUtc,
                        ExitCode = exitCode,
                    };
                }
                else
                {
                    string errText = !string.IsNullOrWhiteSpace(latest.ErrorMessage)
                        ? latest.ErrorMessage
                        : !string.IsNullOrWhiteSpace(latest.DetailLine)
                            ? latest.DetailLine
                            : $"wbadmin exited with code {exitCode}.";
                    finalStatus = latest with
                    {
                        Stage = BareMetalStage.Failed,
                        DetailLine = errText,
                        FinishedUtc = finishedUtc,
                        ExitCode = exitCode,
                        ErrorMessage = errText,
                    };
                }

                SetStatus(finalStatus);

                var includedAll = new List<string> { "EFI", _probe.SystemDriveLetter };
                includedAll.AddRange(validation.IncludedExtraVolumes);

                var record = new BareMetalRunRecord(
                    StartedUtc: startedUtc,
                    FinishedUtc: finishedUtc,
                    Target: validation.NormalizedTarget,
                    IncludedVolumes: includedAll,
                    Status: finalStatus.Stage switch
                    {
                        BareMetalStage.Completed => "Succeeded",
                        BareMetalStage.Cancelled => "Cancelled",
                        _ => "Failed",
                    },
                    Detail: finalStatus.DetailLine);

                AppendHistory(record);
                return record;
            }
        }
        finally
        {
            lock (_lock) { _activeCancelEvent = null; }
            cancelEvent?.Dispose();
            if (statusFile != null)
            {
                try { if (File.Exists(statusFile)) File.Delete(statusFile); } catch { }
            }
            _gate.Release();
        }
    }

    /// <summary>
    /// Elevated one-shot entry point invoked by <c>App.OnStartup</c> before any UI or mutex initialization.
    /// Runs <c>C:\Windows\System32\wbadmin.exe</c> via <c>ArgumentList</c> and streams progress to <paramref name="request"/>.
    /// </summary>
    public static int RunElevatedHelper(BareMetalHelperRequest request)
    {
        DateTime startedUtc = DateTime.UtcNow;
        var current = new BareMetalStatusSnapshot(
            BareMetalStage.CreatingShadowCopy,
            5.0,
            WindowsBareMetalDriveProbe.Instance.SystemDriveLetter,
            "Starting Windows Block-Level Backup Engine (wbadmin)…",
            startedUtc);

        WriteStatusAtomically(request.StatusFilePath, current);

        string wbadminExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wbadmin.exe");
        if (!File.Exists(wbadminExe))
        {
            WriteStatusAtomically(request.StatusFilePath, current with
            {
                Stage = BareMetalStage.Failed,
                DetailLine = "C:\\Windows\\System32\\wbadmin.exe was not found on this Windows edition.",
                FinishedUtc = DateTime.UtcNow,
                ExitCode = 2,
                ErrorMessage = "wbadmin.exe not found in System32.",
            });
            return 2;
        }

        EventWaitHandle? cancelSignal = null;
        try { cancelSignal = EventWaitHandle.OpenExisting(request.CancelEventName); }
        catch { }

        var psi = new ProcessStartInfo(wbadminExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in BareMetalHelperArguments.BuildWbadminArgs(request))
            psi.ArgumentList.Add(arg);

        var sync = new object();
        long lastWriteMs = 0;
        var sw = Stopwatch.StartNew();
        bool cancelled = false;

        void UpdateFromLine(string line)
        {
            lock (sync)
            {
                var prevStage = current.Stage;
                current = BareMetalProgressParser.ApplyLine(current, line);
                long nowMs = sw.ElapsedMilliseconds;
                if (current.Stage != prevStage || nowMs - lastWriteMs >= 250)
                {
                    lastWriteMs = nowMs;
                    WriteStatusAtomically(request.StatusFilePath, current);
                }
            }
        }

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                WriteStatusAtomically(request.StatusFilePath, current with
                {
                    Stage = BareMetalStage.Failed,
                    FinishedUtc = DateTime.UtcNow,
                    ExitCode = 3,
                    ErrorMessage = "Failed to start wbadmin.exe.",
                });
                return 3;
            }

            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

            Task outPump = PumpLinesOnCrOrLfAsync(proc.StandardOutput, UpdateFromLine);
            Task errPump = PumpLinesOnCrOrLfAsync(proc.StandardError, UpdateFromLine);

            while (!proc.WaitForExit(300))
            {
                if (!cancelled && cancelSignal?.WaitOne(0) == true)
                {
                    cancelled = true;
                    lock (sync)
                    {
                        current = current with
                        {
                            Stage = BareMetalStage.Cancelling,
                            DetailLine = "Stopping wbadmin job…",
                        };
                        WriteStatusAtomically(request.StatusFilePath, current);
                    }
                    TryStopWbadminJob(wbadminExe);
                }
            }

            Task.WaitAll([outPump, errPump], TimeSpan.FromSeconds(5));
            int code = proc.ExitCode;

            lock (sync)
            {
                if (cancelled)
                {
                    current = current with
                    {
                        Stage = BareMetalStage.Cancelled,
                        DetailLine = "Bare-metal backup cancelled.",
                        FinishedUtc = DateTime.UtcNow,
                        ExitCode = code == 0 ? 1 : code,
                    };
                }
                else if (code == 0)
                {
                    current = current with
                    {
                        Stage = BareMetalStage.Completed,
                        Percent = 100.0,
                        DetailLine = string.IsNullOrWhiteSpace(current.DetailLine)
                            ? "Bare-metal system image completed successfully."
                            : current.DetailLine,
                        FinishedUtc = DateTime.UtcNow,
                        ExitCode = 0,
                    };
                }
                else
                {
                    current = current with
                    {
                        Stage = BareMetalStage.Failed,
                        FinishedUtc = DateTime.UtcNow,
                        ExitCode = code,
                        ErrorMessage = string.IsNullOrWhiteSpace(current.DetailLine)
                            ? $"wbadmin failed with exit code {code}."
                            : current.DetailLine,
                    };
                }

                WriteStatusAtomically(request.StatusFilePath, current);
            }

            return cancelled ? 1 : code;
        }
        catch (Exception ex)
        {
            WriteStatusAtomically(request.StatusFilePath, current with
            {
                Stage = BareMetalStage.Failed,
                DetailLine = ex.Message,
                FinishedUtc = DateTime.UtcNow,
                ExitCode = 4,
                ErrorMessage = ex.Message,
            });
            return 4;
        }
        finally
        {
            cancelSignal?.Dispose();
        }
    }

    private static async Task PumpLinesOnCrOrLfAsync(StreamReader reader, Action<string> onLine)
    {
        char[] buf = new char[512];
        var sb = new StringBuilder(256);
        int read;
        while ((read = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                char ch = buf[i];
                if (ch is '\r' or '\n')
                {
                    if (sb.Length > 0)
                    {
                        onLine(sb.ToString());
                        sb.Clear();
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }
        }
        if (sb.Length > 0)
            onLine(sb.ToString());
    }

    private static void TryStopWbadminJob(string wbadminExe)
    {
        try
        {
            var stopPsi = new ProcessStartInfo(wbadminExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            stopPsi.ArgumentList.Add("stop");
            stopPsi.ArgumentList.Add("job");
            stopPsi.ArgumentList.Add("-quiet");
            using var stopProc = Process.Start(stopPsi);
            stopProc?.WaitForExit(10_000);
        }
        catch
        {
        }
    }

    internal static void WriteStatusAtomically(string path, BareMetalStatusSnapshot snapshot)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
        }
    }

    private void TryReadStatusFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            string json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<BareMetalStatusSnapshot>(json, JsonOpts);
            if (parsed != null) SetStatus(parsed);
        }
        catch
        {
        }
    }

    private void SetStatus(BareMetalStatusSnapshot next)
    {
        lock (_lock) { _status = next; }
        Changed?.Invoke();
    }

    private string HistoryFilePath => Path.Combine(_stateDir, "history.json");

    private void LoadHistory()
    {
        try
        {
            if (!File.Exists(HistoryFilePath)) return;
            var loaded = JsonSerializer.Deserialize<List<BareMetalRunRecord>>(File.ReadAllText(HistoryFilePath), PrettyJsonOpts);
            if (loaded != null) _history = loaded.Take(MaxRetainedHistory).ToList();
        }
        catch
        {
        }
    }

    private void AppendHistory(BareMetalRunRecord record)
    {
        lock (_lock)
        {
            _history.Insert(0, record);
            if (_history.Count > MaxRetainedHistory)
                _history.RemoveRange(MaxRetainedHistory, _history.Count - MaxRetainedHistory);

            try
            {
                Directory.CreateDirectory(_stateDir);
                string tmp = HistoryFilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_history, PrettyJsonOpts));
                File.Move(tmp, HistoryFilePath, overwrite: true);
            }
            catch
            {
            }
        }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            _activeCancelEvent?.Dispose();
            _activeCancelEvent = null;
        }
    }
}
