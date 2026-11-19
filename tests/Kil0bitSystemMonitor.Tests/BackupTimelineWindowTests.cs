using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Kil0bitSystemMonitor.Backup;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Backup;
using Kil0bitSystemMonitor.Services.Pad;
using Xunit;

using Path = System.IO.Path;

namespace Kil0bitSystemMonitor.Tests;

public sealed class BackupTimelineWindowTests : IDisposable
{
    private const string VaultPassphrase = "timeline-passphrase-2026";

    private readonly string _tempRoot;
    private readonly string _sourceDir;
    private readonly string _vaultDir;
    private readonly string _dpapiDir;
    private readonly string _micaDir;
    private readonly string _historyFile;

    private static readonly DateTime T1Utc = new(2026, 11, 19, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T2Utc = new(2026, 11, 19, 2, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T3Utc = new(2026, 11, 19, 3, 0, 0, DateTimeKind.Utc);

    private const string RoadmapV1Text = "# Roadmap\nLine 1: alpha\nLine 2: beta\n";
    private const string RoadmapV3Text = "# Roadmap\nLine 1: alpha\nLine 2: gamma (v3)\n";
    private const string RoadmapLiveDiskText = "# Roadmap\nLine 1: alpha\nLine 2: delta (live disk)\nLine 3: added on disk\n";
    private const string DeletedFileV1Text = "Important draft that existed in V1 and was deleted before V3.\n";

    public BackupTimelineWindowTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "MicaStatsTimelineTests-" + Guid.NewGuid().ToString("N"));
        _sourceDir = Path.Combine(_tempRoot, "workspace");
        _vaultDir = Path.Combine(_tempRoot, "vault");
        _dpapiDir = Path.Combine(_tempRoot, "dpapi");
        _micaDir = Path.Combine(_tempRoot, "micastats");
        _historyFile = Path.Combine(_tempRoot, "history", "runs.json");
        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_micaDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private BackupEnvironmentProbes CreateProbes() => new(
        IsFullscreenActive: () => false,
        IsMeetingActive: () => false,
        ReadBattery: () => (false, 100),
        PreBackupFlush: () => { },
        MicaStatsDataDir: _micaDir,
        DpapiKeyDir: _dpapiDir,
        RunHistoryFilePath: _historyFile);

    private AppConfig CreateConfig() => new()
    {
        BackupVaultPath = _vaultDir,
        BackupIncludeMicaStats = false,
        BackupIncludeDocuments = false,
        BackupIncludeDesktop = false,
        BackupIncludePictures = false,
        BackupCustomFolders = [_sourceDir],
    };

    private async Task<(BackupService Service, string RoadmapPath, string DeletedPath)> BuildThreeSnapshotScenarioAsync()
    {
        var config = CreateConfig();
        var service = new BackupService(config, CreateProbes());
        var repo = service.InitializeNewVault(_vaultDir, VaultPassphrase, kdfIterations: 10_000);
        var sources = service.BuildConfiguredSources();

        string roadmapPath = Path.Combine(_sourceDir, "notes", "roadmap.md");
        string deletedPath = Path.Combine(_sourceDir, "docs", "deleted-later.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(roadmapPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(deletedPath)!);

        // Snapshot V1: both roadmap.md and deleted-later.txt created.
        await File.WriteAllTextAsync(roadmapPath, RoadmapV1Text);
        File.SetLastWriteTimeUtc(roadmapPath, T1Utc);
        await File.WriteAllTextAsync(deletedPath, DeletedFileV1Text);
        File.SetLastWriteTimeUtc(deletedPath, T1Utc);
        var r1 = await repo.RunBackupAsync(sources, label: "V1", nowUtcOverride: T1Utc);
        Assert.Equal("Succeeded", r1.Status);

        // Snapshot V2: neither file changed (unchanged snapshot).
        var r2 = await repo.RunBackupAsync(sources, label: "V2", nowUtcOverride: T2Utc);
        Assert.Equal("Succeeded", r2.Status);

        // Snapshot V3: roadmap.md modified, deleted-later.txt deleted before V3.
        await File.WriteAllTextAsync(roadmapPath, RoadmapV3Text);
        File.SetLastWriteTimeUtc(roadmapPath, T3Utc);
        File.Delete(deletedPath);
        var r3 = await repo.RunBackupAsync(sources, label: "V3", nowUtcOverride: T3Utc);
        Assert.Equal("Succeeded", r3.Status);

        // Post-V3 edit on live disk so V3 vs current disk produces a real diff.
        await File.WriteAllTextAsync(roadmapPath, RoadmapLiveDiskText);
        File.SetLastWriteTimeUtc(roadmapPath, T3Utc.AddMinutes(15));

        return (service, roadmapPath, deletedPath);
    }

    [Fact]
    public async Task timeline_loads_all_snapshots_and_changed_only_filters_to_versions_where_selected_file_changed()
    {
        var (service, _, _) = await BuildThreeSnapshotScenarioAsync();
        using (service)
        {
            UiThread.Run(() =>
            {
                var window = new BackupTimelineWindow(service);
                try
                {
                    Assert.Equal(3, window.TimelineList.Items.Count);

                    var allItems = window.TimelineList.Items.Cast<BackupTimelineWindow.TimelineSnapshotItem>().ToList();
                    Assert.Equal(new[] { T3Utc, T2Utc, T1Utc }, allItems.Select(i => i.Snapshot.CreatedUtc));

                    var roadmapRow = window.FilesList.Items
                        .Cast<BackupTimelineWindow.BackupFileRow>()
                        .Single(r => r.Name == "roadmap.md");
                    window.FilesList.SelectedItem = roadmapRow;
                    Assert.Equal(BackupTimelineWindow.FileChangeStatus.Modified, roadmapRow.Status);

                    // Enable "Changed versions only": V2 (unchanged) must be filtered out, leaving V3 (modified) and V1 (added).
                    window.ChangedOnlyCheck.IsChecked = true;
                    var changedItems = window.TimelineList.Items.Cast<BackupTimelineWindow.TimelineSnapshotItem>().ToList();
                    Assert.Equal(2, changedItems.Count);
                    Assert.Equal(new[] { T3Utc, T1Utc }, changedItems.Select(i => i.Snapshot.CreatedUtc));

                    // Step timeline down to V1 and verify roadmap.md status in V1 is Added.
                    window.StepTimeline(+1);
                    Assert.Equal(T1Utc, ((BackupTimelineWindow.TimelineSnapshotItem)window.TimelineList.SelectedItem!).Snapshot.CreatedUtc);
                    var v1RoadmapRow = window.FilesList.Items
                        .Cast<BackupTimelineWindow.BackupFileRow>()
                        .Single(r => r.Name == "roadmap.md");
                    Assert.Equal(BackupTimelineWindow.FileChangeStatus.Added, v1RoadmapRow.Status);

                    // Turning ChangedOnlyCheck off restores all 3 snapshots.
                    window.ChangedOnlyCheck.IsChecked = false;
                    Assert.Equal(3, window.TimelineList.Items.Count);
                }
                finally
                {
                    window.Close();
                }
            });
        }
    }

    [Fact]
    public async Task all_dates_search_finds_file_that_existed_in_v1_but_was_deleted_before_v3()
    {
        var (service, _, deletedPath) = await BuildThreeSnapshotScenarioAsync();
        using (service)
        {
            Assert.False(File.Exists(deletedPath));

            UiThread.Run(() =>
            {
                var window = new BackupTimelineWindow(service);
                try
                {
                    // Latest snapshot V3 does not contain deleted-later.txt when searching single snapshot.
                    window.SearchBox.Text = "deleted-later";
                    Assert.Empty(window.FilesList.Items);

                    // Turning on AllDatesSearchCheck locates deleted-later.txt from earlier snapshots.
                    window.AllDatesSearchCheck.IsChecked = true;
                    var foundRow = Assert.Single(window.FilesList.Items.Cast<BackupTimelineWindow.BackupFileRow>());
                    Assert.Equal("deleted-later.txt", foundRow.Name);
                    Assert.Equal(BackupTimelineWindow.FileChangeStatus.DeletedLater, foundRow.Status);

                    window.FilesList.SelectedItem = foundRow;
                    Assert.Equal(DeletedFileV1Text, window.CurrentSnapshotPreviewText);
                    Assert.Null(window.CurrentDiffOutcome);
                    Assert.True(window.DiffLinesList.Items.Count >= 1);
                }
                finally
                {
                    window.Close();
                }
            });
        }
    }

    [Fact]
    public async Task diff_preview_computes_history_diff_against_modified_file_on_disk()
    {
        var (service, _, _) = await BuildThreeSnapshotScenarioAsync();
        using (service)
        {
            UiThread.Run(() =>
            {
                var window = new BackupTimelineWindow(service);
                try
                {
                    var roadmapRow = window.FilesList.Items
                        .Cast<BackupTimelineWindow.BackupFileRow>()
                        .Single(r => r.Name == "roadmap.md");
                    window.FilesList.SelectedItem = roadmapRow;

                    DiffOutcome? diff = window.CurrentDiffOutcome;
                    Assert.NotNull(diff);
                    Assert.False(diff!.TooLarge);
                    Assert.Equal(2, diff.Added);
                    Assert.Equal(1, diff.Removed);

                    var renderedRows = window.DiffLinesList.Items.Cast<BackupTimelineWindow.PreviewLineRow>().ToList();
                    Assert.Contains(renderedRows, r => r.Kind == DiffKind.Removed && r.Marker == "−" && r.Text == "Line 2: gamma (v3)");
                    Assert.Contains(renderedRows, r => r.Kind == DiffKind.Added && r.Marker == "+" && r.Text == "Line 2: delta (live disk)");
                    Assert.Contains(renderedRows, r => r.Kind == DiffKind.Added && r.Marker == "+" && r.Text == "Line 3: added on disk");

                    // Toggle raw snapshot view and verify raw V3 snapshot lines are shown.
                    window.RawPreviewToggle.IsChecked = true;
                    var rawRows = window.DiffLinesList.Items.Cast<BackupTimelineWindow.PreviewLineRow>().ToList();
                    Assert.Equal(3, rawRows.Count);
                    Assert.All(rawRows, r => Assert.Equal(DiffKind.Unchanged, r.Kind));
                    Assert.Equal("Line 2: gamma (v3)", rawRows[2].Text);
                }
                finally
                {
                    window.Close();
                }
            });
        }
    }

    [Fact]
    public async Task restore_selected_copy_writes_non_destructive_copy_and_replace_and_pin_work()
    {
        var (service, roadmapPath, _) = await BuildThreeSnapshotScenarioAsync();
        using (service)
        {
            string? restoredCopyPath = null;

            UiThread.Run(() =>
            {
                var window = new BackupTimelineWindow(service);
                try
                {
                    // Select oldest snapshot V1 on the timeline.
                    window.TimelineList.SelectedIndex = 2;
                    var v1Item = (BackupTimelineWindow.TimelineSnapshotItem)window.TimelineList.SelectedItem!;
                    Assert.Equal(T1Utc, v1Item.Snapshot.CreatedUtc);

                    var v1Roadmap = window.FilesList.Items
                        .Cast<BackupTimelineWindow.BackupFileRow>()
                        .Single(r => r.Name == "roadmap.md");
                    window.FilesList.SelectedItem = v1Roadmap;

                    // 1. Safe non-destructive Restore Copy:
                    restoredCopyPath = window.RestoreSelectedCopy();
                    Assert.NotEqual(roadmapPath, restoredCopyPath);
                    Assert.Contains("(Restored ", Path.GetFileName(restoredCopyPath), StringComparison.Ordinal);
                    Assert.True(File.Exists(restoredCopyPath));
                    Assert.Equal(RoadmapV1Text, File.ReadAllText(restoredCopyPath));
                    Assert.Equal(RoadmapLiveDiskText, File.ReadAllText(roadmapPath));
                    Assert.Equal(Visibility.Visible, window.ShowInExplorerButton.Visibility);

                    // 2. Pin milestone toggle:
                    Assert.True(window.TogglePinSelectedSnapshot());
                    Assert.True(service.ListSnapshots(forceReload: true).Last().Pinned);

                    // 3. Replace Current overwrites live file with V1 and updates diff to identical:
                    string replaced = window.ReplaceSelectedCurrent();
                    Assert.Equal(roadmapPath, replaced);
                    Assert.Equal(RoadmapV1Text, File.ReadAllText(roadmapPath));
                    Assert.NotNull(window.CurrentDiffOutcome);
                    Assert.Equal(0, window.CurrentDiffOutcome!.Added);
                    Assert.Equal(0, window.CurrentDiffOutcome!.Removed);
                }
                finally
                {
                    window.Close();
                }
            });
        }
    }

    [Fact]
    public async Task locked_vault_displays_inline_passphrase_unlock_banner_and_unlocks_timeline()
    {
        var (initialService, _, _) = await BuildThreeSnapshotScenarioAsync();
        initialService.Dispose();

        // Remove local DPAPI slot to simulate opening the portable vault on a new PC.
        Directory.Delete(_dpapiDir, recursive: true);

        using var lockedService = new BackupService(CreateConfig(), CreateProbes());
        Assert.Equal(BackupVaultState.LockedNeedsPassphrase, lockedService.GetVaultState());

        UiThread.Run(() =>
        {
            var window = new BackupTimelineWindow(lockedService);
            try
            {
                Assert.Equal(Visibility.Visible, window.VaultStateBanner.Visibility);
                Assert.Equal(Visibility.Visible, window.UnlockControlsPanel.Visibility);
                Assert.Empty(window.TimelineList.Items);

                Assert.False(window.TryUnlockVaultInline("wrong-passphrase"));
                Assert.Equal(Visibility.Visible, window.UnlockErrorText.Visibility);

                window.UnlockPassphraseBox.Password = VaultPassphrase;
                Assert.True(window.TryUnlockVaultInline());
                Assert.Equal(Visibility.Collapsed, window.VaultStateBanner.Visibility);
                Assert.Equal(3, window.TimelineList.Items.Count);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
