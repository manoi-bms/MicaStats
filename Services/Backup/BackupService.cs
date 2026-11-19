using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Models;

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
    string RunHistoryFilePath)
{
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
    private CancellationTokenSource? _activeRunCts;
    private volatile bool _manualPause;
    private volatile bool _resumeOnceOverride;
    private BackupProgressSnapshot _progress = BackupProgressSnapshot.Idle;
    private List<BackupRunRecord> _recentRuns = new();
    private Timer? _scheduleTimer;
    private int _throughputTick;
    private bool _disposed;

    public Series SourceThroughputMbSeries { get; } = new(60, peakFloor: 1f);
    public Series VaultWriteThroughputMbSeries { get; } = new(60, peakFloor: 1f);

    public int ThroughputTick => Volatile.Read(ref _throughputTick);

    public event Action? Changed;

    public BackupService(AppConfig config, BackupEnvironmentProbes? probes = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _probes = probes ?? BackupEnvironmentProbes.Default();
        LoadRunHistory();
        TryEnsureRepositoryUnlocked();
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
        string path = _config.BackupVaultPath;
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

    public BackupRepository? TryEnsureRepositoryUnlocked()
    {
        lock (_stateLock)
        {
            string path = _config.BackupVaultPath;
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
            _config.BackupVaultPath = full;
        }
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
                _config.BackupVaultPath = full;
            }
        }
        if (ok) RaiseChanged();
        return ok;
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
        if (_disposed || !_config.BackupEnabled) return;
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
