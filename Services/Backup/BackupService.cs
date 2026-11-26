using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Ai;

using Timer = System.Threading.Timer;

namespace Kil0bitSystemMonitor.Services.Backup;

public enum BackupVaultState
{
    Unconfigured = 0,
    DestinationOffline = 1,
    NeedsVaultInit = 2,
    LockedNeedsPassphrase = 3,
    Ready = 4,
}

public sealed record BackupEnvironmentProbes(
    Func<bool> IsFullscreenActive,
    Func<bool> IsMeetingActive,
    Func<(bool OnBattery, int Percent)> ReadBattery,
    Action PreBackupFlush,
    string MicaStatsDataDir,
    string DpapiKeyDir,
    string RunHistoryFilePath,
    IBackupVolumeLookup? VolumeLookup = null)
{
    public IBackupVolumeLookup EffectiveVolumeLookup => VolumeLookup ?? WindowsBackupVolumeLookup.Instance;

    public static BackupEnvironmentProbes Default(Action? preBackupFlush = null)
    {
        string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicaStats");
        string localAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MicaStats");
        return new BackupEnvironmentProbes(
            IsFullscreenActive: () => false,
            IsMeetingActive: () => false,
            ReadBattery: () => (false, 100),
            PreBackupFlush: preBackupFlush ?? (() => { }),
            MicaStatsDataDir: appData,
            DpapiKeyDir: Path.Combine(localAppData, "BackupKeys"),
            RunHistoryFilePath: Path.Combine(localAppData, "BackupHistory", "runs.json"));
    }
}

/// <summary>
/// Background coordinator for MicaStats Time Machine backups:
/// manages vault setup/unlocking, hourly scheduling at <see cref="ThreadPriority.BelowNormal"/>,
/// 5-stage progress + 60-second dual throughput series, telemetry-aware pause rules, and 30-run history.
/// </summary>
public sealed class BackupService : IDisposable
{
    public const int MaxRetainedRuns = 30;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly AppConfig _config;
    private readonly BackupEnvironmentProbes _probes;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private BackupRepository? _repository;
    private string _openedVaultPath = string.Empty;
    private string? _lastKnownRepoId;
    private CancellationTokenSource? _activeRunCts;
    private volatile bool _manualPause;
    private volatile bool _resumeOnceOverride;
    private BackupProgressSnapshot _progress = BackupProgressSnapshot.Idle;
    private List<BackupRunRecord> _recentRuns = new();
    private Timer? _scheduleTimer;
    private int _throughputTick;
    private int _scrubPackCursor;
    private int _lastScrubCorruptedChunks;
    private BackupOffsiteSyncResult? _lastOffsiteSync;
    private volatile bool _isOffsiteSyncing;
    private volatile bool _cachedIsOverdue;
    private string _offsiteStatusText = string.Empty;
    private bool _disposed;

    public Series SourceThroughputMbSeries { get; } = new(60, peakFloor: 1f);
    public Series VaultWriteThroughputMbSeries { get; } = new(60, peakFloor: 1f);

    public int ThroughputTick => Volatile.Read(ref _throughputTick);

    public int LastScrubCorruptedChunks => Volatile.Read(ref _lastScrubCorruptedChunks);

    public BackupOffsiteSyncResult? LastOffsiteSync => _lastOffsiteSync;

    public bool IsOffsiteSyncing => _isOffsiteSyncing;

    /// <summary>
    /// Lock-free cached overdue state updated off the UI thread so HUD/panel/alert paths never
    /// acquire vault locks or touch disk I/O on the WPF Dispatcher.
    /// </summary>
    public bool IsBackupOverdueCached => _cachedIsOverdue;

    public string OffsiteStatusText => _offsiteStatusText;

    public event Action? Changed;

    public BackupService(AppConfig config, BackupEnvironmentProbes? probes = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _probes = probes ?? BackupEnvironmentProbes.Default();
        LoadRunHistory();
        TryEnsureRepositoryUnlocked();
        RefreshCachedHealth(notifyIfChanged: false);
    }

    public void StartScheduler(TimeSpan? checkPeriod = null)
    {
        if (_scheduleTimer != null) return;
        TimeSpan period = checkPeriod ?? TimeSpan.FromSeconds(30);
        _scheduleTimer = new Timer(_ => _ = CheckScheduleTickAsync(), null, TimeSpan.FromSeconds(15), period);
    }

    public BackupProgressSnapshot CurrentProgress
    {
        get { lock (_stateLock) return _progress; }
    }

    public IReadOnlyList<BackupRunRecord> RecentRuns
    {
        get { lock (_stateLock) return _recentRuns.ToList(); }
    }

    public bool IsManualPaused => _manualPause;

    public BackupVaultState GetVaultState()
    {
        string path = ResolveVaultPathIfRemapped();
        if (string.IsNullOrWhiteSpace(path)) return BackupVaultState.Unconfigured;

        string? root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
            return BackupVaultState.DestinationOffline;

        if (!BackupRepository.HasVaultAt(path))
            return BackupVaultState.NeedsVaultInit;

        if (TryEnsureRepositoryUnlocked() != null)
            return BackupVaultState.Ready;

        return BackupVaultState.LockedNeedsPassphrase;
    }

    /// <summary>
    /// Checks whether the configured USB/external vault drive was mounted under a reassigned drive letter
    /// (matched by Windows Volume GUID) and updates <see cref="AppConfig.BackupVaultPath"/> automatically.
    /// </summary>
    public string ResolveVaultPathIfRemapped()
    {
        lock (_stateLock)
        {
            return ResolveVaultPathNoLock();
        }
    }

    private string ResolveVaultPathNoLock()
    {
        string configured = _config.BackupVaultPath;
        if (string.IsNullOrWhiteSpace(configured))
            return string.Empty;

        string? root = Path.GetPathRoot(configured);
        bool configuredReady = (string.IsNullOrEmpty(root) || Directory.Exists(root)) && BackupRepository.HasVaultAt(configured);
        if (configuredReady)
        {
            CaptureVolumeIdNoLock(configured);
            return configured;
        }

        string? remapped = BackupVolumeResolver.TryResolveRemappedVaultPath(
            configured,
            _config.BackupVaultVolumeId,
            _probes.EffectiveVolumeLookup,
            _lastKnownRepoId);

        if (!string.IsNullOrWhiteSpace(remapped))
        {
            if (!string.Equals(_config.BackupVaultPath, remapped, StringComparison.OrdinalIgnoreCase))
            {
                DiagnosticsLog.Log("backup", $"Backup vault volume remapped from '{_config.BackupVaultPath}' to '{remapped}'.");
                _config.BackupVaultPath = remapped;
            }
            return remapped;
        }

        return configured;
    }

    private void CaptureVolumeIdNoLock(string vaultPath)
    {
        string? volId = _probes.EffectiveVolumeLookup.TryGetVolumeId(vaultPath);
        if (!string.IsNullOrWhiteSpace(volId) &&
            !string.Equals(_config.BackupVaultVolumeId, volId, StringComparison.OrdinalIgnoreCase))
        {
            _config.BackupVaultVolumeId = volId;
        }
    }

    public BackupRepository? TryEnsureRepositoryUnlocked()
    {
        lock (_stateLock)
        {
            string path = ResolveVaultPathNoLock();
            if (string.IsNullOrWhiteSpace(path))
            {
                CloseCurrentRepoNoLock();
                return null;
            }

            string full;
            try { full = Path.GetFullPath(path); }
            catch { return null; }

            if (_repository != null && string.Equals(_openedVaultPath, full, StringComparison.OrdinalIgnoreCase) &&
                BackupRepository.HasVaultAt(full))
            {
                return _repository;
            }

            CloseCurrentRepoNoLock();
            if (!BackupRepository.HasVaultAt(full)) return null;

            if (BackupRepository.TryOpenWithLocalDpapi(full, out var opened, _probes.DpapiKeyDir) && opened != null)
            {
                _repository = opened;
                _openedVaultPath = full;
                _lastKnownRepoId = opened.Header.RepoId;
                CaptureVolumeIdNoLock(full);
                return _repository;
            }

            return null;
        }
    }

    public BackupRepository InitializeNewVault(string vaultPath, string passphrase, int kdfIterations = BackupVaultKeys.DefaultKdfIterations)
    {
        string full = Path.GetFullPath(vaultPath);
        lock (_stateLock)
        {
            CloseCurrentRepoNoLock();
            var created = BackupRepository.InitializeNew(full, passphrase, _probes.DpapiKeyDir, kdfIterations);
            _repository = created;
            _openedVaultPath = full;
            _lastKnownRepoId = created.Header.RepoId;
            _config.BackupVaultPath = full;
            CaptureVolumeIdNoLock(full);
        }
        RefreshCachedHealth(notifyIfChanged: false);
        RaiseChanged();
        return _repository!;
    }

    public bool TryUnlockWithPassphrase(string vaultPath, string passphrase)
    {
        string full = Path.GetFullPath(vaultPath);
        bool ok;
        lock (_stateLock)
        {
            CloseCurrentRepoNoLock();
            ok = BackupRepository.TryOpenWithPassphrase(full, passphrase, out var opened, saveDpapiDirectory: _probes.DpapiKeyDir);
            if (ok && opened != null)
            {
                _repository = opened;
                _openedVaultPath = full;
                _lastKnownRepoId = opened.Header.RepoId;
                _config.BackupVaultPath = full;
                CaptureVolumeIdNoLock(full);
            }
        }
        if (ok)
        {
            RefreshCachedHealth(notifyIfChanged: false);
            RaiseChanged();
        }
        return ok;
    }

    /// <summary>
    /// Rotates the vault's recovery passphrase in <c>repo.json</c> without re-encrypting packfiles.
    /// </summary>
    public bool TryRotatePassphrase(string newPassphrase, string? currentPassphrase = null, int? kdfIterations = null)
    {
        var repo = TryEnsureRepositoryUnlocked();
        if (repo == null) return false;
        bool ok = repo.RotatePassphrase(newPassphrase, currentPassphrase, kdfIterations);
        if (ok) RaiseChanged();
        return ok;
    }

    /// <summary>
    /// Builds a printable, self-contained HTML Emergency Recovery Kit for the configured vault (never containing plaintext secrets).
    /// </summary>
    public string? BuildRecoveryKitHtml(DateTime? generatedUtc = null)
    {
        string path = ResolveVaultPathIfRemapped();
        if (string.IsNullOrWhiteSpace(path)) return null;

        BackupRepoHeader? header = TryEnsureRepositoryUnlocked()?.Header ?? BackupRepository.ReadHeader(path);
        if (header == null) return null;

        string? label = _probes.EffectiveVolumeLookup.TryGetVolumeLabel(path);
        return BackupRecoveryKit.BuildHtml(header, path, _config, label, generatedUtc);
    }

    /// <summary>
    /// Invoked when Windows reports a newly connected storage volume (<c>WM_DEVICECHANGE</c>).
    /// Remaps the vault drive letter if needed, unlocks via local DPAPI, and starts an automatic catch-up backup when due.
    /// </summary>
    public async Task<BackupRunRecord?> NotifyVolumeArrivedAsync()
    {
        if (_disposed || string.IsNullOrWhiteSpace(_config.BackupVaultPath))
            return null;

        BackupVaultState state = GetVaultState();
        RefreshCachedHealth(notifyIfChanged: false);
        RaiseChanged();

        if (!_config.BackupEnabled || !_config.BackupAutoResumeOnDriveArrival)
            return null;
        if (state != BackupVaultState.Ready || _runGate.CurrentCount == 0)
            return null;
        if (EvaluatePauseReason() != BackupPauseReason.None)
            return null;

        DateTime? lastSuccess = RecentRuns
            .Where(r => r.SnapshotId != null)
            .Select(r => (DateTime?)r.FinishedUtc)
            .FirstOrDefault()
            ?? ListSnapshots().FirstOrDefault()?.CreatedUtc;

        TimeSpan interval = TimeSpan.FromMinutes(Math.Clamp(_config.BackupIntervalMinutes, 15, 1440));
        if (lastSuccess == null || DateTime.UtcNow - lastSuccess.Value >= interval)
        {
            return await StartBackupAsync(pinned: false, label: "Drive connected").ConfigureAwait(false);
        }

        return null;
    }

    public IReadOnlyList<BackupSnapshot> ListSnapshots(bool forceReload = false)
    {
        var repo = TryEnsureRepositoryUnlocked();
        return repo?.ListSnapshots(forceReload) ?? Array.Empty<BackupSnapshot>();
    }

    public IReadOnlyList<BackupSourceSpec> BuildConfiguredSources()
    {
        var list = new List<BackupSourceSpec>();
        if (_config.BackupIncludeMicaStats && Directory.Exists(_probes.MicaStatsDataDir))
            list.Add(new BackupSourceSpec("micastats", "MicaStats & MicaPad", _probes.MicaStatsDataDir));

        if (_config.BackupIncludeDocuments)
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrWhiteSpace(docs) && Directory.Exists(docs))
                list.Add(new BackupSourceSpec("documents", "Documents", docs));
        }

        if (_config.BackupIncludeDesktop)
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
                list.Add(new BackupSourceSpec("desktop", "Desktop", desktop));
        }

        if (_config.BackupIncludePictures)
        {
            string pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (!string.IsNullOrWhiteSpace(pics) && Directory.Exists(pics))
                list.Add(new BackupSourceSpec("pictures", "Pictures", pics));
        }

        int idx = 1;
        foreach (string folder in _config.BackupCustomFolders.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(folder))
            {
                string name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(name)) name = folder;
                list.Add(new BackupSourceSpec($"custom-{idx}", name, folder));
            }
            idx++;
        }

        return list;
    }

    public BackupPauseReason EvaluatePauseReason()
    {
        if (!string.IsNullOrWhiteSpace(_config.BackupVaultPath))
        {
            string? root = Path.GetPathRoot(_config.BackupVaultPath);
            if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
                return BackupPauseReason.DestinationOffline;
        }

        if (_manualPause) return BackupPauseReason.ManualPause;
        if (_resumeOnceOverride) return BackupPauseReason.None;

        if (_config.BackupPauseInMeeting && _probes.IsMeetingActive())
            return BackupPauseReason.MeetingActive;
        if (_config.BackupPauseInFullscreen && _probes.IsFullscreenActive())
            return BackupPauseReason.FullscreenApp;
        if (_config.BackupPauseOnLowBattery)
        {
            var (onBattery, pct) = _probes.ReadBattery();
            if (onBattery && pct is > 0 and < 25)
                return BackupPauseReason.LowBattery;
        }

        return BackupPauseReason.None;
    }

    public void SetManualPause(bool paused)
    {
        _manualPause = paused;
        if (!paused) _resumeOnceOverride = true;
        RaiseChanged();
    }

    public void ResumeOnce()
    {
        _manualPause = false;
        _resumeOnceOverride = true;
        RaiseChanged();
    }

    public void CancelCurrentRun()
    {
        lock (_stateLock)
        {
            _activeRunCts?.Cancel();
        }
    }

    public async Task<BackupRunRecord?> StartBackupAsync(bool pinned = false, string label = "")
    {
        if (!await _runGate.WaitAsync(0, _disposeCts.Token).ConfigureAwait(false))
            return null; // Already running.

        CancellationTokenSource? linked = null;
        try
        {
            var repo = TryEnsureRepositoryUnlocked();
            if (repo == null) return null;

            var sources = BuildConfiguredSources();
            if (sources.Count == 0) return null;

            _manualPause = false;
            _resumeOnceOverride = false;
            SourceThroughputMbSeries.Clear();
            VaultWriteThroughputMbSeries.Clear();

            linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            lock (_stateLock) { _activeRunCts = linked; }

            var exclusions = new BackupExclusions(_config.BackupCustomExclusions, useDefaults: true);

            BackupRunRecord record = await RunOnBelowNormalThreadAsync(() =>
                repo.RunBackupAsync(
                    sources: sources,
                    exclusions: exclusions,
                    preBackupFlush: _probes.PreBackupFlush,
                    checkPauseReason: EvaluatePauseReason,
                    onProgress: OnEngineProgress,
                    pinned: pinned,
                    label: label,
                    ct: linked.Token)).ConfigureAwait(false);

            AppendRunRecord(record);
            RefreshCachedHealth(notifyIfChanged: false);

            // Rolling anti-bit-rot scrub: verify 1 packfile per successful run at BelowNormal priority.
            if (record.SnapshotId != null)
            {
                await RunOnBelowNormalThreadAsync(() =>
                {
                    var (_, corrupted, nextCursor) = repo.VerifyRollingPacks(maxPacks: 1, _scrubPackCursor);
                    _scrubPackCursor = nextCursor;
                    Interlocked.Exchange(ref _lastScrubCorruptedChunks, corrupted);
                    if (corrupted > 0)
                        DiagnosticsLog.Warn("backup", $"Rolling pack scrub detected {corrupted} corrupted chunk(s) in '{repo.VaultPath}'.");
                    return Task.FromResult(0);
                }).ConfigureAwait(false);

                if (_config.BackupOffsiteEnabled &&
                    !string.IsNullOrWhiteSpace(_config.BackupS3EndpointUrl) &&
                    !string.IsNullOrWhiteSpace(_config.BackupS3Bucket))
                {
                    _ = await SyncVaultToS3Async(ct: linked.Token).ConfigureAwait(false);
                }
            }

            RaiseChanged();
            return record;
        }
        finally
        {
            lock (_stateLock) { _activeRunCts = null; }
            linked?.Dispose();
            _resumeOnceOverride = false;
            _runGate.Release();
        }
    }

    private void OnEngineProgress(BackupProgressSnapshot snapshot)
    {
        lock (_stateLock)
        {
            _progress = snapshot;
            if (snapshot.IsActive)
            {
                SourceThroughputMbSeries.Add((float)(snapshot.SourceReadBps / (1024.0 * 1024.0)));
                VaultWriteThroughputMbSeries.Add((float)(snapshot.VaultWriteBps / (1024.0 * 1024.0)));
                Interlocked.Increment(ref _throughputTick);
            }
        }
        RaiseChanged();
    }

    private async Task CheckScheduleTickAsync()
    {
        if (_disposed) return;
        RefreshCachedHealth(notifyIfChanged: true);
        if (!_config.BackupEnabled) return;
        if (_runGate.CurrentCount == 0) return;
        if (GetVaultState() != BackupVaultState.Ready) return;
        if (EvaluatePauseReason() != BackupPauseReason.None) return;

        DateTime? lastSuccess = RecentRuns
            .Where(r => r.SnapshotId != null)
            .Select(r => (DateTime?)r.FinishedUtc)
            .FirstOrDefault();

        if (lastSuccess == null)
        {
            var latestSnap = ListSnapshots().FirstOrDefault();
            lastSuccess = latestSnap?.CreatedUtc;
        }

        TimeSpan interval = TimeSpan.FromMinutes(Math.Clamp(_config.BackupIntervalMinutes, 15, 1440));
        if (lastSuccess == null || DateTime.UtcNow - lastSuccess.Value >= interval)
        {
            await StartBackupAsync(pinned: false, label: "Scheduled").ConfigureAwait(false);
        }
    }

    private static Task<T> RunOnBelowNormalThreadAsync<T>(Func<Task<T>> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                T result = work().GetAwaiter().GetResult();
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "MicaStats.BackupWorker",
        };
        thread.Start();
        return tcs.Task;
    }

    private void AppendRunRecord(BackupRunRecord record)
    {
        lock (_stateLock)
        {
            _recentRuns.Insert(0, record);
            if (_recentRuns.Count > MaxRetainedRuns)
                _recentRuns.RemoveRange(MaxRetainedRuns, _recentRuns.Count - MaxRetainedRuns);
            SaveRunHistoryNoLock();
        }
    }

    private void LoadRunHistory()
    {
        try
        {
            if (!File.Exists(_probes.RunHistoryFilePath)) return;
            var loaded = JsonSerializer.Deserialize<List<BackupRunRecord>>(File.ReadAllText(_probes.RunHistoryFilePath), JsonOpts);
            if (loaded != null) _recentRuns = loaded.Take(MaxRetainedRuns).ToList();
        }
        catch { }
    }

    private void SaveRunHistoryNoLock()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_probes.RunHistoryFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = _probes.RunHistoryFilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_recentRuns, JsonOpts));
            File.Move(temp, _probes.RunHistoryFilePath, overwrite: true);
        }
        catch { }
    }

    private void CloseCurrentRepoNoLock()
    {
        _repository?.Dispose();
        _repository = null;
        _openedVaultPath = string.Empty;
    }

    private void RaiseChanged() => Changed?.Invoke();

    /// <summary>
    /// True when automatic backups are enabled and the latest completed snapshot is older than
    /// <c>max(24 hours, 3 × BackupIntervalMinutes)</c>.
    /// </summary>
    public bool IsBackupOverdue(DateTime? utcNow = null)
    {
        if (!_config.BackupEnabled || GetVaultState() != BackupVaultState.Ready)
        {
            if (utcNow == null) _cachedIsOverdue = false;
            return false;
        }

        DateTime? last = RecentRuns.FirstOrDefault(r => r.SnapshotId != null)?.FinishedUtc
            ?? ListSnapshots().FirstOrDefault()?.CreatedUtc;
        if (last == null)
        {
            if (utcNow == null) _cachedIsOverdue = false;
            return false;
        }

        TimeSpan threshold = TimeSpan.FromMinutes(Math.Max(24 * 60, _config.BackupIntervalMinutes * 3));
        bool overdue = (utcNow ?? DateTime.UtcNow) - last.Value > threshold;
        if (utcNow == null) _cachedIsOverdue = overdue;
        return overdue;
    }

    public void RefreshCachedHealth(bool notifyIfChanged = true)
    {
        try
        {
            bool previous = _cachedIsOverdue;
            bool current = IsBackupOverdue();
            if (notifyIfChanged && previous != current)
                RaiseChanged();
        }
        catch { }
    }

    public S3VaultReplicaClient? TryCreateS3Client(
        out string? configurationError,
        SecretStore? secrets = null,
        HttpMessageHandler? httpHandler = null)
    {
        configurationError = null;
        string endpoint = (_config.BackupS3EndpointUrl ?? string.Empty).Trim();
        string bucket = (_config.BackupS3Bucket ?? string.Empty).Trim();
        string accessKey = (_config.BackupS3AccessKeyId ?? string.Empty).Trim();
        var store = secrets ?? new SecretStore(SecretStore.DefaultPath);
        string? secretKey = store.Get(SecretNames.BackupS3SecretKey)?.Trim();

        if (string.IsNullOrWhiteSpace(endpoint))
        {
            configurationError = "Enter an S3 Endpoint URL (e.g. Cloudflare R2, Backblaze B2, AWS S3, or MinIO).";
            return null;
        }
        if (string.IsNullOrWhiteSpace(bucket))
        {
            configurationError = "Enter an S3 bucket name.";
            return null;
        }
        if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            configurationError = "Enter and save your S3 Access Key ID and Secret Access Key.";
            return null;
        }

        try
        {
            var opts = new BackupS3Options(
                EndpointUrl: endpoint,
                Bucket: bucket,
                Region: string.IsNullOrWhiteSpace(_config.BackupS3Region) ? "auto" : _config.BackupS3Region.Trim(),
                Prefix: string.IsNullOrWhiteSpace(_config.BackupS3Prefix) ? "micavault" : _config.BackupS3Prefix.Trim(),
                AccessKeyId: accessKey,
                SecretAccessKey: secretKey);
            return new S3VaultReplicaClient(opts, httpHandler);
        }
        catch (Exception ex)
        {
            configurationError = ex.Message;
            return null;
        }
    }

    public async Task<(bool Success, string Message)> TestS3ConnectionAsync(
        SecretStore? secrets = null,
        HttpMessageHandler? httpHandler = null,
        CancellationToken ct = default)
    {
        using var client = TryCreateS3Client(out string? err, secrets, httpHandler);
        if (client == null)
            return (false, err ?? "S3 is not configured.");

        var (ok, _, msg) = await client.TestConnectionAsync(ct).ConfigureAwait(false);
        return (ok, msg);
    }

    public async Task<BackupOffsiteSyncResult> SyncVaultToS3Async(
        SecretStore? secrets = null,
        HttpMessageHandler? httpHandler = null,
        CancellationToken ct = default)
    {
        string vaultPath = _config.BackupVaultPath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(vaultPath) || !BackupRepository.HasVaultAt(vaultPath))
        {
            var noVault = new BackupOffsiteSyncResult(0, 0, 0, 0, DateTime.UtcNow, "No initialized local Time Machine vault.");
            _lastOffsiteSync = noVault;
            return noVault;
        }

        using var client = TryCreateS3Client(out string? err, secrets, httpHandler);
        if (client == null)
        {
            var badCfg = new BackupOffsiteSyncResult(0, 0, 0, 0, DateTime.UtcNow, err ?? "S3 is not configured.");
            _lastOffsiteSync = badCfg;
            return badCfg;
        }

        _isOffsiteSyncing = true;
        _offsiteStatusText = "Syncing encrypted vault to S3…";
        RaiseChanged();
        try
        {
            var result = await client.SyncLocalToRemoteAsync(
                vaultPath,
                deletePrunedRemote: true,
                onStatus: s => { _offsiteStatusText = s; RaiseChanged(); },
                ct: ct).ConfigureAwait(false);
            _lastOffsiteSync = result;
            _offsiteStatusText = result.Succeeded
                ? $"Synced ({result.FilesUploaded} uploaded, {result.FilesDeletedRemote} pruned)"
                : $"Sync failed: {result.Error}";
            return result;
        }
        finally
        {
            _isOffsiteSyncing = false;
            RaiseChanged();
        }
    }

    public async Task<BackupOffsiteSyncResult> PullVaultFromS3Async(
        string destinationVaultPath,
        SecretStore? secrets = null,
        HttpMessageHandler? httpHandler = null,
        CancellationToken ct = default)
    {
        using var client = TryCreateS3Client(out string? err, secrets, httpHandler);
        if (client == null)
        {
            return new BackupOffsiteSyncResult(0, 0, 0, 0, DateTime.UtcNow, err ?? "S3 is not configured.");
        }

        _isOffsiteSyncing = true;
        _offsiteStatusText = "Pulling encrypted vault from S3…";
        RaiseChanged();
        try
        {
            var result = await client.PullRemoteToLocalAsync(
                destinationVaultPath,
                onStatus: s => { _offsiteStatusText = s; RaiseChanged(); },
                ct: ct).ConfigureAwait(false);
            _lastOffsiteSync = result;
            if (result.Succeeded)
            {
                _config.BackupVaultPath = destinationVaultPath;
                TryEnsureRepositoryUnlocked();
                _offsiteStatusText = $"Pulled {result.FilesDownloaded} encrypted vault objects.";
            }
            else
            {
                _offsiteStatusText = $"Pull failed: {result.Error}";
            }
            return result;
        }
        finally
        {
            _isOffsiteSyncing = false;
            RaiseChanged();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scheduleTimer?.Dispose();
        _disposeCts.Cancel();
        lock (_stateLock)
        {
            _activeRunCts?.Cancel();
            CloseCurrentRepoNoLock();
        }
        _disposeCts.Dispose();
    }
}
