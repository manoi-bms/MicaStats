using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Kil0bitSystemMonitor.Helpers;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Ai;
using Kil0bitSystemMonitor.Services.Backup;
using Kil0bitSystemMonitor.Services.Localization;

using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using UserControl = System.Windows.Controls.UserControl;

namespace Kil0bitSystemMonitor.Backup;

/// <summary>Settings &gt; Time Machine: vault setup, folder selection, and 5-stage live progress inspector.</summary>
public partial class BackupSettingsPanel : UserControl
{
    private static readonly SolidColorBrush ActivePillBack = FrozenBrush(0x2E, 0x3F, 0xD2, 0xE4);
    private static readonly SolidColorBrush ActivePillBorder = FrozenBrush(0x99, 0x3F, 0xD2, 0xE4);
    private static readonly SolidColorBrush DonePillBack = FrozenBrush(0x22, 0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush DonePillBorder = FrozenBrush(0x66, 0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush IdlePillBack = FrozenBrush(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush IdlePillBorder = FrozenBrush(0x24, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush GreenBrush = FrozenBrush(0xFF, 0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush AmberBrush = FrozenBrush(0xFF, 0xE8, 0xA5, 0x3C);
    private static readonly SolidColorBrush RedBrush = FrozenBrush(0xFF, 0xFF, 0x7A, 0x7A);

    private BackupService? _service;
    private BareMetalBackupService? _bareMetal;
    private AppConfig? _config;
    private bool _loading;
    private int _uiRefreshQueued;
    private bool _dirtyWhileHidden;
    private string? _lastCustomFoldersKey;
    private string? _lastRecentRunsKey;

    public sealed class ExtraVolumeChoice
    {
        public required string DriveLetter { get; init; }
        public required string Label { get; init; }
        public bool IsSelected { get; set; }
    }

    public sealed record RunRow(
        string Headline,
        string StatusBadge,
        Brush StatusBrush,
        string MetricsLine,
        string SkippedLine,
        Visibility SkippedVisibility);

    public BackupSettingsPanel()
    {
        InitializeComponent();
        Unloaded += (_, _) => Detach();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _dirtyWhileHidden)
            {
                _dirtyWhileHidden = false;
                Refresh();
            }
        };
    }

    public void Load(BackupService? service, AppConfig config, BareMetalBackupService? bareMetal = null)
    {
        Detach();
        _service = service;
        _bareMetal = bareMetal ?? App.BareMetal;
        _config = config;
        _loading = true;
        try
        {
            EnabledToggle.IsOn = config.BackupEnabled;
            VaultPathBox.Text = config.BackupVaultPath;
            IncludeMicaStatsCheck.IsChecked = config.BackupIncludeMicaStats;
            IncludeDocumentsCheck.IsChecked = config.BackupIncludeDocuments;
            IncludeDesktopCheck.IsChecked = config.BackupIncludeDesktop;
            IncludePicturesCheck.IsChecked = config.BackupIncludePictures;
            AutoResumeDriveCheck.IsChecked = config.BackupAutoResumeOnDriveArrival;
            PauseFullscreenCheck.IsChecked = config.BackupPauseInFullscreen;
            PauseMeetingCheck.IsChecked = config.BackupPauseInMeeting;
            PauseBatteryCheck.IsChecked = config.BackupPauseOnLowBattery;
            AiBackupInAskCheck.IsChecked = config.AiBackupInAsk;
            AiBackupInMcpCheck.IsChecked = config.AiBackupInMcp;
            ExclusionsBox.Text = string.Join(", ", config.BackupCustomExclusions);
            SelectIntervalItem(config.BackupIntervalMinutes);

            OffsiteEnabledToggle.IsOn = config.BackupOffsiteEnabled;
            S3EndpointUrlBox.Text = config.BackupS3EndpointUrl;
            S3BucketBox.Text = config.BackupS3Bucket;
            S3RegionBox.Text = string.IsNullOrWhiteSpace(config.BackupS3Region) ? "auto" : config.BackupS3Region;
            S3PrefixBox.Text = string.IsNullOrWhiteSpace(config.BackupS3Prefix) ? "micavault" : config.BackupS3Prefix;
            S3AccessKeyBox.Text = config.BackupS3AccessKeyId;
            RefreshS3SecretState();

            BareMetalTargetBox.Text = config.BareMetalTarget;
            RebuildBareMetalVolumeChoices();

            if (_service != null)
            {
                ThroughputGraph.Series = _service.SourceThroughputMbSeries;
                ThroughputGraph.SecondarySeries = _service.VaultWriteThroughputMbSeries;
            }
        }
        finally
        {
            _loading = false;
        }

        if (_service != null)
            _service.Changed += OnServiceChanged;
        if (_bareMetal != null)
            _bareMetal.Changed += OnServiceChanged;

        Refresh();
    }

    public void Detach()
    {
        if (_service != null)
            _service.Changed -= OnServiceChanged;
        if (_bareMetal != null)
            _bareMetal.Changed -= OnServiceChanged;
        _service = null;
        _bareMetal = null;
        _dirtyWhileHidden = false;
    }

    private void OnServiceChanged()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _uiRefreshQueued, 1, 0) != 0)
            return;

        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Background,
            new Action(ProcessCoalescedServiceChange));
    }

    private void ProcessCoalescedServiceChange()
    {
        System.Threading.Interlocked.Exchange(ref _uiRefreshQueued, 0);
        if (_config == null || (_service == null && _bareMetal == null))
            return;

        // Skip expensive drive/snapshot queries while the Time Machine tab is hidden inside SettingsWindow.
        if (Parent != null && !IsVisible)
        {
            _dirtyWhileHidden = true;
            return;
        }

        BackupProgressSnapshot progress = _service?.CurrentProgress ?? BackupProgressSnapshot.Idle;
        bool bmActive = _bareMetal?.CurrentStatus.IsActive == true;
        if (progress.IsActive && !bmActive)
        {
            RefreshActiveProgressFastPath(progress);
            return;
        }

        Refresh();
    }

    private void RefreshActiveProgressFastPath(BackupProgressSnapshot progress)
    {
        BackUpNowButton.IsEnabled = false;
        PinMilestoneButton.IsEnabled = false;
        VerifyVaultButton.IsEnabled = false;
        ToggleChangePassphraseButton.IsEnabled = false;
        PullS3VaultButton.IsEnabled = false;
        if (!string.IsNullOrEmpty(_service?.OffsiteStatusText))
            S3SyncStatusText.Text = _service!.OffsiteStatusText;
        RefreshProgressInspector(progress);
    }

    internal void Refresh()
    {
        if (_config == null) return;
        _dirtyWhileHidden = false;

        string customFoldersKey = string.Join("\n", _config.BackupCustomFolders);
        if (!string.Equals(customFoldersKey, _lastCustomFoldersKey, StringComparison.Ordinal))
        {
            _lastCustomFoldersKey = customFoldersKey;
            CustomFoldersList.ItemsSource = _config.BackupCustomFolders.ToList();
        }

        BackupVaultState vaultState = _service?.GetVaultState() ??
            (string.IsNullOrWhiteSpace(_config.BackupVaultPath) ? BackupVaultState.Unconfigured : BackupVaultState.NeedsVaultInit);

        if (!VaultPathBox.IsKeyboardFocusWithin &&
            !string.Equals(VaultPathBox.Text, _config.BackupVaultPath, StringComparison.Ordinal))
        {
            VaultPathBox.Text = _config.BackupVaultPath;
        }

        VaultStatusText.Text = vaultState switch
        {
            BackupVaultState.Unconfigured => UiText.Tr("Choose a vault folder below to set up Time Machine."),
            BackupVaultState.DestinationOffline => UiText.Format("Vault drive is offline ({0}). Backups will resume automatically when connected.", _config.BackupVaultPath),
            BackupVaultState.NeedsVaultInit => UiText.Tr("Folder selected. Set a recovery passphrase below to initialize the encrypted vault."),
            BackupVaultState.LockedNeedsPassphrase => UiText.Tr("Vault is locked on this PC. Enter your recovery passphrase below to unlock."),
            BackupVaultState.Ready => _service?.IsBackupOverdue() == true
                ? UiText.Format("Backup overdue · Last snapshot is older than schedule ({0}).", _config.BackupVaultPath)
                : _config.BackupEnabled
                    ? UiText.Format("Ready · Automatic backups are on ({0}).", _config.BackupVaultPath)
                    : UiText.Format("Vault unlocked ({0}) · Turn on the switch above for scheduled backups.", _config.BackupVaultPath),
            _ => string.Empty,
        };

        var snapshots = vaultState == BackupVaultState.Ready ? (_service?.ListSnapshots() ?? Array.Empty<BackupSnapshot>()) : Array.Empty<BackupSnapshot>();
        if (snapshots.Count > 0)
        {
            var newest = snapshots[0];
            string stamp = newest.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            LatestSnapshotText.Text = UiText.Format("Latest snapshot: {0} · {1} snapshots retained · {2} protected",
                stamp, snapshots.Count, FormatBytes(newest.TotalBytes));
        }
        else
        {
            LatestSnapshotText.Text = UiText.Tr("No snapshots saved in this vault yet.");
        }

        if (vaultState is BackupVaultState.NeedsVaultInit or BackupVaultState.LockedNeedsPassphrase)
        {
            PassphrasePanel.Visibility = Visibility.Visible;
            bool isInit = vaultState == BackupVaultState.NeedsVaultInit;
            PassphrasePromptTitle.Text = isInit
                ? UiText.Tr("Set a recovery passphrase")
                : UiText.Tr("Unlock existing backup vault");
            InitOrUnlockButton.Content = isInit
                ? UiText.Tr("Create encrypted vault")
                : UiText.Tr("Unlock vault");
        }
        else
        {
            PassphrasePanel.Visibility = Visibility.Collapsed;
            PassphraseFeedbackText.Visibility = Visibility.Collapsed;
        }

        BackupProgressSnapshot progress = _service?.CurrentProgress ?? BackupProgressSnapshot.Idle;
        bool active = progress.IsActive;
        bool canStart = vaultState == BackupVaultState.Ready && !active;
        BackUpNowButton.IsEnabled = canStart;
        PinMilestoneButton.IsEnabled = canStart;
        BrowseTimelineButton.IsEnabled = vaultState is BackupVaultState.Ready or BackupVaultState.LockedNeedsPassphrase;

        bool s3Busy = _service?.IsOffsiteSyncing == true;
        TestS3Button.IsEnabled = !s3Busy;
        SyncS3NowButton.IsEnabled = !s3Busy && BackupRepository.HasVaultAt(_config.BackupVaultPath);
        PullS3VaultButton.IsEnabled = !s3Busy && !active;
        if (!string.IsNullOrEmpty(_service?.OffsiteStatusText))
            S3SyncStatusText.Text = _service!.OffsiteStatusText;
        VerifyVaultButton.IsEnabled = canStart;
        SaveRecoveryKitButton.IsEnabled = BackupRepository.HasVaultAt(_config.BackupVaultPath);
        ToggleChangePassphraseButton.IsEnabled = canStart;
        if (vaultState != BackupVaultState.Ready)
            RotatePassphrasePanel.Visibility = Visibility.Collapsed;

        RefreshProgressInspector(progress);
        RefreshBareMetalSection();
        RefreshRecentRuns();
    }

    private void RefreshProgressInspector(BackupProgressSnapshot p)
    {
        if (_service != null)
            ThroughputGraph.Tick = _service.ThroughputTick;

        StageProgressBar.Value = p.Percent;

        int activeStep = p.Stage switch
        {
            BackupStage.Preparing => 1,
            BackupStage.Scanning => 2,
            BackupStage.BackingUp or BackupStage.Paused => 3,
            BackupStage.Committing => 4,
            BackupStage.Thinning => 5,
            BackupStage.Completed => 6,
            _ => 0,
        };

        ApplyStagePill(Stage1Pill, Stage1Text, 1, activeStep, UiText.Tr("1. Prepare"));
        ApplyStagePill(Stage2Pill, Stage2Text, 2, activeStep, UiText.Tr("2. Scan changes"));
        ApplyStagePill(Stage3Pill, Stage3Text, 3, activeStep, UiText.Tr("3. Back up"));
        ApplyStagePill(Stage4Pill, Stage4Text, 4, activeStep, UiText.Tr("4. Commit"));
        ApplyStagePill(Stage5Pill, Stage5Text, 5, activeStep, UiText.Tr("5. Thin history"));

        ProgressStageTitle.Text = p.Stage switch
        {
            BackupStage.Preparing => UiText.Tr("Preparing backup…"),
            BackupStage.Scanning => UiText.Format("Scanning changes ({0} files checked)…", p.FilesScanned),
            BackupStage.BackingUp => UiText.Format("Backing up — {0:0}%", p.Percent),
            BackupStage.Paused => UiText.Format("Backup paused — {0:0}%", p.Percent),
            BackupStage.Committing => UiText.Tr("Committing encrypted packfiles & snapshot…"),
            BackupStage.Thinning => UiText.Tr("Applying Time Machine retention…"),
            BackupStage.Completed => UiText.Tr("Last backup completed"),
            BackupStage.Cancelled => UiText.Tr("Backup cancelled"),
            BackupStage.Failed => UiText.Tr("Backup failed"),
            _ => UiText.Tr("Idle — waiting for next backup"),
        };

        ProgressSummarySubtitle.Text = p.Stage switch
        {
            BackupStage.Idle => UiText.Tr("Live stage, throughput, and deduplication metrics appear here while a backup runs."),
            BackupStage.Failed when !string.IsNullOrEmpty(p.ErrorMessage) => p.ErrorMessage!,
            _ => UiText.Format("Scanned {0} files · {1} changed · {2} packfiles sealed",
                p.FilesScanned, p.FilesChanged, p.PacksCommitted),
        };

        ProgressEtaText.Text = p.EtaSeconds is { } sec
            ? UiText.Format("~{0} left", FormatDuration(sec))
            : p.IsActive ? $"{p.Percent:0}%" : "";

        BackupPauseReason effectivePause = p.Stage == BackupStage.Paused ? p.PauseReason : (_service?.EvaluatePauseReason() ?? BackupPauseReason.None);
        if (effectivePause != BackupPauseReason.None && (p.IsActive || _config?.BackupEnabled == true))
        {
            PauseBanner.Visibility = Visibility.Visible;
            PauseReasonText.Text = DescribePauseReason(effectivePause);
            ResumeOnceButton.Visibility = effectivePause == BackupPauseReason.DestinationOffline ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            PauseBanner.Visibility = Visibility.Collapsed;
        }

        ChangedDataValueText.Text = p.Stage == BackupStage.Idle
            ? "—"
            : $"{FormatBytes(p.BytesProcessed)} / {FormatBytes(p.BytesChanged)} ({p.FilesCompleted}/{p.FilesChanged})";

        SavingsValueText.Text = p.BytesProcessed > 0
            ? UiText.Format("Saved {0:0}% ({1} written)", p.DedupSavingsPercent, FormatBytes(p.VaultBytesWritten))
            : p.Stage == BackupStage.Completed ? UiText.Format("{0} written", FormatBytes(p.VaultBytesWritten)) : "—";

        ChunksValueText.Text = (p.ReusedChunks > 0 || p.NewChunks > 0)
            ? UiText.Format("{0} reused · {1} new", p.ReusedChunks, p.NewChunks)
            : "—";

        ThroughputValueText.Text = p.IsActive && p.PauseReason == BackupPauseReason.None
            ? UiText.Format("Scan {0} · Write {1}", FormatRate(p.SourceReadBps), FormatRate(p.VaultWriteBps))
            : "—";

        CurrentFileText.Text = !string.IsNullOrEmpty(p.CurrentFile)
            ? UiText.Format("Current file: {0}", p.CurrentFile)
            : p.SnapshotsPruned > 0
                ? UiText.Format("Pruned {0} old snapshots · Reclaimed {1}", p.SnapshotsPruned, FormatBytes(p.BytesReclaimed))
                : string.Empty;

        ActiveRunControls.Visibility = p.IsActive ? Visibility.Visible : Visibility.Collapsed;
        bool manualPaused = _service?.IsManualPaused == true;
        PauseResumeButton.Content = manualPaused ? UiText.Tr("Resume") : UiText.Tr("Pause");
        ButtonIcon.SetGlyph(PauseResumeButton, manualPaused ? "\uE768" : "\uE769");
    }

    private void RefreshRecentRuns()
    {
        var runs = _service?.RecentRuns ?? Array.Empty<BackupRunRecord>();
        NoRunsText.Visibility = runs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        string runsKey = runs.Count == 0
            ? "0"
            : $"{runs.Count}|{runs[0].FinishedUtc.Ticks}|{runs[0].Status}|{runs[0].Skipped.Count}";
        if (string.Equals(runsKey, _lastRecentRunsKey, StringComparison.Ordinal))
            return;
        _lastRecentRunsKey = runsKey;

        var rows = runs.Take(12).Select(r =>
        {
            string stamp = r.FinishedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            int secs = Math.Max(1, (int)Math.Round((r.FinishedUtc - r.StartedUtc).TotalSeconds));
            string headline = $"{stamp} · {FormatDuration(secs)}";

            (string badge, Brush brush) = r.Status switch
            {
                "Succeeded" => (UiText.Tr("Succeeded"), GreenBrush),
                "CompletedWithWarnings" => (UiText.Format("{0} skipped", r.Skipped.Count), AmberBrush),
                "Cancelled" => (UiText.Tr("Cancelled"), AmberBrush),
                _ => (UiText.Tr("Failed"), RedBrush),
            };

            long saved = Math.Max(0, r.BytesProcessed - r.VaultBytesWritten);
            double pct = r.BytesProcessed > 0 ? 100.0 * saved / r.BytesProcessed : 0;
            string metrics = UiText.Format("Scanned {0} files · {1} changed ({2} processed → {3} written, {4:0}% saved)",
                r.FilesScanned, r.FilesChanged, FormatBytes(r.BytesProcessed), FormatBytes(r.VaultBytesWritten), pct);

            string skippedLine = r.Skipped.Count > 0
                ? UiText.Format("Locked / skipped: {0}", string.Join(", ", r.Skipped.Take(4).Select(s => s.RelativePath)))
                : !string.IsNullOrEmpty(r.ErrorMessage) ? r.ErrorMessage! : string.Empty;

            return new RunRow(
                headline,
                badge,
                brush,
                metrics,
                skippedLine,
                string.IsNullOrEmpty(skippedLine) ? Visibility.Collapsed : Visibility.Visible);
        }).ToList();

        RecentRunsList.ItemsSource = rows;
    }

    internal static string DescribePauseReason(BackupPauseReason reason) => reason switch
    {
        BackupPauseReason.ManualPause => UiText.Tr("Paused by you. Click Resume when ready."),
        BackupPauseReason.FullscreenApp => UiText.Tr("Paused automatically while a fullscreen application or game is active."),
        BackupPauseReason.MeetingActive => UiText.Tr("Paused automatically while Meeting Assistant is listening."),
        BackupPauseReason.LowBattery => UiText.Tr("Paused automatically because battery is below 25% on battery power."),
        BackupPauseReason.DestinationOffline => UiText.Tr("Waiting for the backup drive to be connected."),
        _ => string.Empty,
    };

    private static void ApplyStagePill(Border pill, TextBlock label, int stepIndex, int activeStep, string baseText)
    {
        if (activeStep > stepIndex)
        {
            pill.Background = DonePillBack;
            pill.BorderBrush = DonePillBorder;
            label.Text = "✓ " + baseText;
            label.FontWeight = FontWeights.SemiBold;
        }
        else if (activeStep == stepIndex)
        {
            pill.Background = ActivePillBack;
            pill.BorderBrush = ActivePillBorder;
            label.Text = baseText;
            label.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            pill.Background = IdlePillBack;
            pill.BorderBrush = IdlePillBorder;
            label.Text = baseText;
            label.FontWeight = FontWeights.Normal;
        }
    }

    private void SelectIntervalItem(int minutes)
    {
        foreach (var item in IntervalCombo.Items.OfType<ComboBoxItem>())
        {
            if (int.TryParse(item.Tag?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tagMin) && tagMin == minutes)
            {
                IntervalCombo.SelectedItem = item;
                return;
            }
        }
        IntervalCombo.SelectedIndex = 1;
    }

    private void OnEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || _config == null) return;
        _config.BackupEnabled = EnabledToggle.IsOn;
        Refresh();
    }

    private void OnIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _config == null) return;
        if (IntervalCombo.SelectedItem is ComboBoxItem item &&
            int.TryParse(item.Tag?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int mins))
        {
            _config.BackupIntervalMinutes = mins;
        }
    }

    private void OnVaultPathCommitted(object sender, RoutedEventArgs e) => CommitVaultPath();

    private void OnVaultPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitVaultPath();
        e.Handled = true;
    }

    private void CommitVaultPath()
    {
        if (_loading || _config == null) return;
        _config.BackupVaultPath = VaultPathBox.Text.Trim();
        _service?.TryEnsureRepositoryUnlocked();
        Refresh();
    }

    private void OnBrowseVaultFolder(object sender, RoutedEventArgs e)
    {
        if (_config == null) return;
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = UiText.Tr("Choose a folder for your Time Machine backup vault"),
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;

        string chosen = dialog.SelectedPath;
        if (!BackupRepository.HasVaultAt(chosen) && !chosen.EndsWith(".vault", StringComparison.OrdinalIgnoreCase))
            chosen = Path.Combine(chosen, "MicaStatsBackup.vault");

        VaultPathBox.Text = chosen;
        CommitVaultPath();
    }

    private void OnPassphraseKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        OnInitOrUnlockVault(sender, e);
        e.Handled = true;
    }

    private void OnInitOrUnlockVault(object sender, RoutedEventArgs e)
    {
        if (_service == null || _config == null) return;
        string path = VaultPathBox.Text.Trim();
        string pass = PassphraseBox.Password;
        if (string.IsNullOrWhiteSpace(path))
        {
            ShowPassphraseError(UiText.Tr("Choose a vault folder first."));
            return;
        }
        if (pass.Length < 6)
        {
            ShowPassphraseError(UiText.Tr("Use a recovery passphrase of at least 6 characters."));
            return;
        }

        try
        {
            if (BackupRepository.HasVaultAt(path))
            {
                if (!_service.TryUnlockWithPassphrase(path, pass))
                {
                    ShowPassphraseError(UiText.Tr("Incorrect recovery passphrase for this vault."));
                    return;
                }
            }
            else
            {
                _service.InitializeNewVault(path, pass);
            }

            PassphraseBox.Password = string.Empty;
            PassphraseFeedbackText.Visibility = Visibility.Collapsed;
            Refresh();
        }
        catch (Exception ex)
        {
            ShowPassphraseError(ex.Message);
        }
    }

    private void ShowPassphraseError(string message)
    {
        PassphraseFeedbackText.Text = message;
        PassphraseFeedbackText.Visibility = Visibility.Visible;
    }

    private async void OnBackUpNow(object sender, RoutedEventArgs e)
    {
        if (_service == null) return;
        await _service.StartBackupAsync(pinned: false, label: "Manual");
        Refresh();
    }

    private async void OnBackUpPinned(object sender, RoutedEventArgs e)
    {
        if (_service == null) return;
        await _service.StartBackupAsync(pinned: true, label: "Milestone");
        Refresh();
    }

    private void OnBrowseTimeline(object sender, RoutedEventArgs e) => App.OpenBackupTimeline();

    private void OnPauseResume(object sender, RoutedEventArgs e)
    {
        if (_service == null) return;
        _service.SetManualPause(!_service.IsManualPaused);
        Refresh();
    }

    private void OnResumeOnce(object sender, RoutedEventArgs e)
    {
        _service?.ResumeOnce();
        Refresh();
    }

    private void OnCancelRun(object sender, RoutedEventArgs e) => _service?.CancelCurrentRun();

    private void OnVerifyVault(object sender, RoutedEventArgs e)
    {
        var repo = _service?.TryEnsureRepositoryUnlocked();
        if (repo == null) return;
        var (verified, corrupted) = repo.VerifyIntegritySample(300);
        IntegrityResultText.Foreground = corrupted == 0 ? GreenBrush : RedBrush;
        IntegrityResultText.Text = corrupted == 0
            ? UiText.Format("Verified {0} encrypted chunks — all intact.", verified)
            : UiText.Format("Warning: {0} corrupted chunks detected out of {1}.", corrupted, verified + corrupted);
    }

    private void OnSaveRecoveryKit(object sender, RoutedEventArgs e)
    {
        string? html = _service?.BuildRecoveryKitHtml();
        if (string.IsNullOrEmpty(html)) return;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = UiText.Tr("Save Emergency Recovery Kit"),
            FileName = "MicaStats-TimeMachine-Recovery-Kit.html",
            Filter = "HTML Recovery Sheet (*.html)|*.html",
            DefaultExt = ".html",
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        File.WriteAllText(dialog.FileName, html, System.Text.Encoding.UTF8);
        IntegrityResultText.Foreground = GreenBrush;
        IntegrityResultText.Text = UiText.Format("Recovery Kit saved to {0}", Path.GetFileName(dialog.FileName));
    }

    private void OnToggleChangePassphrase(object sender, RoutedEventArgs e)
    {
        bool opening = RotatePassphrasePanel.Visibility != Visibility.Visible;
        RotatePassphrasePanel.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        RotatePassphraseFeedbackText.Visibility = Visibility.Collapsed;
        CurrentPassphraseBox.Password = string.Empty;
        NewPassphraseBox.Password = string.Empty;
    }

    private void OnCancelRotatePassphrase(object sender, RoutedEventArgs e)
    {
        CurrentPassphraseBox.Password = string.Empty;
        NewPassphraseBox.Password = string.Empty;
        RotatePassphraseFeedbackText.Visibility = Visibility.Collapsed;
        RotatePassphrasePanel.Visibility = Visibility.Collapsed;
    }

    private void OnApplyRotatePassphrase(object sender, RoutedEventArgs e)
    {
        if (_service == null) return;
        string current = CurrentPassphraseBox.Password;
        string next = NewPassphraseBox.Password;

        if (string.IsNullOrEmpty(current))
        {
            RotatePassphraseFeedbackText.Text = UiText.Tr("Current recovery passphrase is incorrect.");
            RotatePassphraseFeedbackText.Visibility = Visibility.Visible;
            return;
        }
        if (next.Length < 6)
        {
            RotatePassphraseFeedbackText.Text = UiText.Tr("Use a recovery passphrase of at least 6 characters.");
            RotatePassphraseFeedbackText.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            if (!_service.TryRotatePassphrase(next, current))
            {
                RotatePassphraseFeedbackText.Text = UiText.Tr("Current recovery passphrase is incorrect.");
                RotatePassphraseFeedbackText.Visibility = Visibility.Visible;
                return;
            }

            CurrentPassphraseBox.Password = string.Empty;
            NewPassphraseBox.Password = string.Empty;
            RotatePassphraseFeedbackText.Visibility = Visibility.Collapsed;
            RotatePassphrasePanel.Visibility = Visibility.Collapsed;
            IntegrityResultText.Foreground = GreenBrush;
            IntegrityResultText.Text = UiText.Tr("Recovery passphrase updated.");
        }
        catch (Exception ex)
        {
            RotatePassphraseFeedbackText.Text = ex.Message;
            RotatePassphraseFeedbackText.Visibility = Visibility.Visible;
        }
    }

    private void OnScopeChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _config == null) return;
        _config.BackupIncludeMicaStats = IncludeMicaStatsCheck.IsChecked == true;
        _config.BackupIncludeDocuments = IncludeDocumentsCheck.IsChecked == true;
        _config.BackupIncludeDesktop = IncludeDesktopCheck.IsChecked == true;
        _config.BackupIncludePictures = IncludePicturesCheck.IsChecked == true;
        _config.BackupAutoResumeOnDriveArrival = AutoResumeDriveCheck.IsChecked == true;
        _config.BackupPauseInFullscreen = PauseFullscreenCheck.IsChecked == true;
        _config.BackupPauseInMeeting = PauseMeetingCheck.IsChecked == true;
        _config.BackupPauseOnLowBattery = PauseBatteryCheck.IsChecked == true;
        _config.AiBackupInAsk = AiBackupInAskCheck.IsChecked == true;
        _config.AiBackupInMcp = AiBackupInMcpCheck.IsChecked == true;
    }

    private void RefreshS3SecretState()
    {
        var store = new SecretStore(SecretStore.DefaultPath);
        bool saved = store.Has(SecretNames.BackupS3SecretKey);
        S3SecretStateText.Text = saved
            ? UiText.Tr("Secret key saved")
            : UiText.Tr("No secret key saved");
        RemoveS3SecretButton.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CommitS3Fields()
    {
        if (_loading || _config == null) return;
        _config.BackupOffsiteEnabled = OffsiteEnabledToggle.IsOn;
        _config.BackupS3EndpointUrl = S3EndpointUrlBox.Text.Trim();
        _config.BackupS3Bucket = S3BucketBox.Text.Trim();
        _config.BackupS3Region = string.IsNullOrWhiteSpace(S3RegionBox.Text) ? "auto" : S3RegionBox.Text.Trim();
        _config.BackupS3Prefix = string.IsNullOrWhiteSpace(S3PrefixBox.Text) ? "micavault" : S3PrefixBox.Text.Trim();
        _config.BackupS3AccessKeyId = S3AccessKeyBox.Text.Trim();
    }

    private void OnOffsiteToggled(object sender, RoutedEventArgs e) => CommitS3Fields();

    private void OnS3FieldCommitted(object sender, RoutedEventArgs e) => CommitS3Fields();

    private void OnSaveS3Secret(object sender, RoutedEventArgs e)
    {
        string secret = S3SecretKeyBox.Password.Trim();
        if (string.IsNullOrEmpty(secret)) return;
        var store = new SecretStore(SecretStore.DefaultPath);
        store.Set(SecretNames.BackupS3SecretKey, secret);
        S3SecretKeyBox.Password = string.Empty;
        RefreshS3SecretState();
    }

    private void OnRemoveS3Secret(object sender, RoutedEventArgs e)
    {
        var store = new SecretStore(SecretStore.DefaultPath);
        store.Remove(SecretNames.BackupS3SecretKey);
        S3SecretKeyBox.Password = string.Empty;
        RefreshS3SecretState();
    }

    private async void OnTestS3Connection(object sender, RoutedEventArgs e)
    {
        if (_service == null) return;
        CommitS3Fields();
        if (!string.IsNullOrWhiteSpace(S3SecretKeyBox.Password))
            OnSaveS3Secret(sender, e);

        TestS3Button.IsEnabled = false;
        S3SyncStatusText.Text = UiText.Tr("Testing S3 connection…");
        try
        {
            var (ok, message) = await _service.TestS3ConnectionAsync();
            S3SyncStatusText.Text = message;
            S3SyncStatusText.Foreground = ok ? GreenBrush : RedBrush;
        }
        finally
        {
            TestS3Button.IsEnabled = true;
        }
    }

    private async void OnSyncS3Now(object sender, RoutedEventArgs e)
    {
        if (_service == null) return;
        CommitS3Fields();
        if (!string.IsNullOrWhiteSpace(S3SecretKeyBox.Password))
            OnSaveS3Secret(sender, e);

        var res = await _service.SyncVaultToS3Async();
        S3SyncStatusText.Foreground = res.Succeeded ? GreenBrush : RedBrush;
        Refresh();
    }

    private async void OnPullVaultFromS3(object sender, RoutedEventArgs e)
    {
        if (_service == null || _config == null) return;
        CommitS3Fields();
        if (!string.IsNullOrWhiteSpace(S3SecretKeyBox.Password))
            OnSaveS3Secret(sender, e);

        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = UiText.Tr("Choose a local folder to download the encrypted cloud vault into"),
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;

        string targetDir = dialog.SelectedPath;
        if (!BackupRepository.HasVaultAt(targetDir) && !targetDir.EndsWith(".vault", StringComparison.OrdinalIgnoreCase))
            targetDir = Path.Combine(targetDir, "MicaStatsRestored.vault");

        var res = await _service.PullVaultFromS3Async(targetDir);
        VaultPathBox.Text = _config.BackupVaultPath;
        S3SyncStatusText.Foreground = res.Succeeded ? GreenBrush : RedBrush;
        Refresh();
    }

    private void OnAddCustomFolder(object sender, RoutedEventArgs e)
    {
        if (_config == null) return;
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = UiText.Tr("Choose a folder to protect with Time Machine"),
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;

        string chosen = Path.GetFullPath(dialog.SelectedPath);
        if (!_config.BackupCustomFolders.Contains(chosen, StringComparer.OrdinalIgnoreCase))
        {
            var next = _config.BackupCustomFolders.ToList();
            next.Add(chosen);
            _config.BackupCustomFolders = next;
            Refresh();
        }
    }

    private void OnRemoveCustomFolder(object sender, RoutedEventArgs e)
    {
        if (_config == null || sender is not Button { Tag: string path }) return;
        _config.BackupCustomFolders = _config.BackupCustomFolders
            .Where(f => !string.Equals(f, path, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Refresh();
    }

    private void OnExclusionsCommitted(object sender, RoutedEventArgs e) => CommitExclusions();

    private void OnExclusionsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitExclusions();
        e.Handled = true;
    }

    private void CommitExclusions()
    {
        if (_loading || _config == null) return;
        _config.BackupCustomExclusions = ExclusionsBox.Text
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void RebuildBareMetalVolumeChoices()
    {
        if (_config == null) return;
        var bm = _bareMetal ?? new BareMetalBackupService();
        var selectable = bm.GetSelectableExtraVolumes(_config.BareMetalTarget);
        var selectedSet = new HashSet<string>(_config.BareMetalExtraVolumes, StringComparer.OrdinalIgnoreCase);

        var choices = selectable.Select(v =>
        {
            string name = string.IsNullOrWhiteSpace(v.VolumeLabel) ? v.DriveLetter : $"{v.DriveLetter} ({v.VolumeLabel})";
            string fs = string.IsNullOrWhiteSpace(v.FileSystem) ? "" : $"{v.FileSystem} · ";
            return new ExtraVolumeChoice
            {
                DriveLetter = v.DriveLetter,
                Label = $"{name} — {fs}{FormatBytes(v.UsedBytes)}",
                IsSelected = selectedSet.Contains(v.DriveLetter),
            };
        }).ToList();

        BareMetalExtraVolumesList.ItemsSource = choices;
        BareMetalExtraVolumesSection.Visibility = choices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshBareMetalSection()
    {
        if (_config == null) return;
        var bm = _bareMetal;
        var validation = bm != null
            ? bm.ValidateTarget(_config.BareMetalTarget, _config.BareMetalExtraVolumes)
            : BareMetalValidator.Validate(_config.BareMetalTarget, _config.BareMetalExtraVolumes);

        BareMetalValidationText.Text = validation.Message;
        BareMetalValidationText.Foreground = !validation.IsValid
            ? (validation.Error == BareMetalValidationError.EmptyTarget ? GrayStatusBrush() : RedBrush)
            : (validation.HasSpaceWarning ? AmberBrush : GreenBrush);

        BareMetalStatusSnapshot status = bm?.CurrentStatus ?? BareMetalStatusSnapshot.Idle;
        bool active = status.IsActive;

        StartBareMetalButton.IsEnabled = !active && validation.IsValid;
        CancelBareMetalButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        if (status.Stage != BareMetalStage.Idle)
        {
            BareMetalProgressPanel.Visibility = Visibility.Visible;
            BareMetalProgressBar.Value = status.Percent;
            BareMetalStageHeadlineText.Text = status.Stage switch
            {
                BareMetalStage.RequestingElevation => UiText.Tr("Requesting Administrator permission (UAC)…"),
                BareMetalStage.CreatingShadowCopy => UiText.Tr("Creating Volume Shadow Copy (VSS)…"),
                BareMetalStage.ImagingVolumes => UiText.Format("Bare-metal image ({0}) — {1:0}%",
                    string.IsNullOrEmpty(status.CurrentVolume) ? "OS" : status.CurrentVolume, status.Percent),
                BareMetalStage.Verifying => UiText.Tr("Verifying bare-metal image…"),
                BareMetalStage.Cancelling => UiText.Tr("Stopping bare-metal image…"),
                BareMetalStage.Completed => UiText.Tr("Last backup completed"),
                BareMetalStage.Cancelled => UiText.Tr("Bare-metal backup cancelled."),
                BareMetalStage.Failed => UiText.Tr("Backup failed"),
                _ => string.Empty,
            };
            BareMetalDetailLineText.Text = status.DetailLine;
        }
        else
        {
            BareMetalProgressPanel.Visibility = Visibility.Collapsed;
        }

        var latestRun = bm?.RecentRuns.FirstOrDefault();
        if (latestRun != null)
        {
            string stamp = latestRun.FinishedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            BareMetalLastRunText.Text = UiText.Format("Last bare-metal image: {0} → {1} ({2})",
                stamp, latestRun.Target, UiText.Tr(latestRun.Status));
        }
        else if (validation.IsValid && bm?.DriveProbe.TryInspectExistingImage(validation.NormalizedTarget) is { } existing)
        {
            string stamp = existing.LastModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            BareMetalLastRunText.Text = UiText.Format("Existing WindowsImageBackup detected on {0} (updated {1})",
                existing.ImageFolderPath, stamp);
        }
        else
        {
            BareMetalLastRunText.Text = UiText.Tr("No bare-metal system image recorded yet.");
        }
    }

    private Brush GrayStatusBrush() => TryFindResource("SystemControlPageTextBaseMediumBrush") as Brush ?? IdlePillBorder;

    private void CommitBareMetalTarget()
    {
        if (_loading || _config == null) return;
        string raw = BareMetalTargetBox.Text.Trim();
        if (BareMetalValidator.TryNormalizeTarget(raw, out string norm, out _))
        {
            _config.BareMetalTarget = norm;
            if (!BareMetalTargetBox.IsKeyboardFocusWithin)
                BareMetalTargetBox.Text = norm;
        }
        else
        {
            _config.BareMetalTarget = raw;
        }

        // Ensure target drive is removed from extra source volumes if selected earlier.
        if (BareMetalValidator.TryNormalizeTarget(_config.BareMetalTarget, out string normDrive, out bool isUnc) && !isUnc)
        {
            _config.BareMetalExtraVolumes = _config.BareMetalExtraVolumes
                .Where(v => !string.Equals(v, normDrive, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        RebuildBareMetalVolumeChoices();
        RefreshBareMetalSection();
    }

    private void OnBareMetalTargetCommitted(object sender, RoutedEventArgs e) => CommitBareMetalTarget();

    private void OnBareMetalTargetKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitBareMetalTarget();
        e.Handled = true;
    }

    private void OnBrowseBareMetalTarget(object sender, RoutedEventArgs e)
    {
        if (_config == null) return;
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = UiText.Tr("Choose a target drive or network folder for the Windows bare-metal system image"),
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;

        BareMetalTargetBox.Text = dialog.SelectedPath;
        CommitBareMetalTarget();
    }

    private void OnBareMetalExtraVolumeToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || _config == null) return;
        if (BareMetalExtraVolumesList.ItemsSource is IEnumerable<ExtraVolumeChoice> choices)
        {
            _config.BareMetalExtraVolumes = choices
                .Where(c => c.IsSelected)
                .Select(c => c.DriveLetter)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            RefreshBareMetalSection();
        }
    }

    private async void OnStartBareMetal(object sender, RoutedEventArgs e)
    {
        if (_config == null) return;
        CommitBareMetalTarget();
        var bm = _bareMetal ??= new BareMetalBackupService();
        bm.Changed -= OnServiceChanged;
        bm.Changed += OnServiceChanged;
        await bm.StartBareMetalBackupAsync(_config.BareMetalTarget, _config.BareMetalExtraVolumes);
        RefreshBareMetalSection();
    }

    private void OnCancelBareMetal(object sender, RoutedEventArgs e)
    {
        _bareMetal?.CancelCurrentRun();
        RefreshBareMetalSection();
    }

    private void OnCreateRecoveryUsb(object sender, RoutedEventArgs e)
    {
        if (!BareMetalBackupService.LaunchWindowsRecoveryDriveCreator(out string? err) && !string.IsNullOrEmpty(err))
        {
            BareMetalLastRunText.Text = err;
            BareMetalLastRunText.Foreground = RedBrush;
        }
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        double kb = bytes / 1024.0;
        if (kb < 1024) return string.Create(CultureInfo.InvariantCulture, $"{kb:0.#} KB");
        double mb = kb / 1024.0;
        if (mb < 1024) return string.Create(CultureInfo.InvariantCulture, $"{mb:0.1} MB");
        double gb = mb / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{gb:0.2} GB");
    }

    internal static string FormatRate(double bytesPerSec) => FormatBytes((long)Math.Max(0, bytesPerSec)) + "/s";

    internal static string FormatDuration(int seconds)
    {
        if (seconds < 60) return $"{seconds}s";
        int mins = seconds / 60;
        int rem = seconds % 60;
        if (mins < 60) return rem > 0 ? $"{mins}m {rem}s" : $"{mins}m";
        return $"{mins / 60}h {mins % 60}m";
    }

    private static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
