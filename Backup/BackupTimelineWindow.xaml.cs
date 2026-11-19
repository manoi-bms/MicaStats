using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Kil0bitSystemMonitor.Helpers;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services;
using Kil0bitSystemMonitor.Services.Backup;
using Kil0bitSystemMonitor.Services.Localization;
using Kil0bitSystemMonitor.Services.Pad;

using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ListBox = System.Windows.Controls.ListBox;
using ListView = System.Windows.Controls.ListView;
using Orientation = System.Windows.Controls.Orientation;
using Path = System.IO.Path;
using TextBox = System.Windows.Controls.TextBox;
using TreeView = System.Windows.Controls.TreeView;

namespace Kil0bitSystemMonitor.Backup;

/// <summary>
/// Time Machine point-in-time recovery browser: vertical snapshot timeline scrubber, folder tree,
/// virtualized file status table, inline DiffPlex live comparison against disk, and safe restore actions.
/// </summary>
public partial class BackupTimelineWindow : Window
{
    public const int MaxPreviewBytes = 512 * 1024;

    private static BackupTimelineWindow? s_open;

    private static readonly SolidColorBrush DiffAddedTintBrush = FrozenBrush(0x28, 0x2E, 0xA0, 0x43);
    private static readonly SolidColorBrush DiffRemovedTintBrush = FrozenBrush(0x28, 0xF8, 0x51, 0x49);
    private static readonly SolidColorBrush DiffAddedMarkerBrush = FrozenBrush(0xFF, 0x56, 0xD3, 0x64);
    private static readonly SolidColorBrush DiffRemovedMarkerBrush = FrozenBrush(0xFF, 0xFF, 0x7B, 0x72);
    private static readonly SolidColorBrush DiffNeutralMarkerBrush = FrozenBrush(0x66, 0xED, 0xED, 0xF2);
    private static readonly SolidColorBrush DiffPrimaryInkBrush = FrozenBrush(0xF0, 0xED, 0xED, 0xF2);
    private static readonly SolidColorBrush DiffMutedInkBrush = FrozenBrush(0xCF, 0xED, 0xED, 0xF2);

    private static readonly SolidColorBrush StatusAddedBackBrush = FrozenBrush(0x26, 0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush StatusAddedForeBrush = FrozenBrush(0xFF, 0x6E, 0xE7, 0xB7);
    private static readonly SolidColorBrush StatusModifiedBackBrush = FrozenBrush(0x26, 0x3F, 0xD2, 0xE4);
    private static readonly SolidColorBrush StatusModifiedForeBrush = FrozenBrush(0xFF, 0x3F, 0xD2, 0xE4);
    private static readonly SolidColorBrush StatusDeletedBackBrush = FrozenBrush(0x26, 0xE8, 0xA5, 0x3C);
    private static readonly SolidColorBrush StatusDeletedForeBrush = FrozenBrush(0xFF, 0xF5, 0xD0, 0x8A);
    private static readonly SolidColorBrush StatusUnchangedBackBrush = FrozenBrush(0x18, 0xFF, 0xFF, 0xFF);
    private static readonly SolidColorBrush StatusUnchangedForeBrush = FrozenBrush(0x99, 0xED, 0xED, 0xF2);

    private static readonly SolidColorBrush BannerAmberBackBrush = FrozenBrush(0x22, 0xE8, 0xA5, 0x3C);
    private static readonly SolidColorBrush BannerAmberBorderBrush = FrozenBrush(0x66, 0xE8, 0xA5, 0x3C);
    private static readonly SolidColorBrush BannerCyanBackBrush = FrozenBrush(0x1E, 0x3F, 0xD2, 0xE4);
    private static readonly SolidColorBrush BannerCyanBorderBrush = FrozenBrush(0x55, 0x3F, 0xD2, 0xE4);
    private static readonly SolidColorBrush CyanForeBrush = FrozenBrush(0xFF, 0x3F, 0xD2, 0xE4);
    private static readonly SolidColorBrush AmberForeBrush = FrozenBrush(0xFF, 0xE8, 0xA5, 0x3C);

    private BackupService? _service;
    private List<BackupSnapshot> _allSnapshots = new();
    private readonly Dictionary<string, int> _snapshotIndexById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<BackupFileKey, BackupFileEntry>> _snapshotFileMap = new(StringComparer.Ordinal);

    private BackupSnapshot? _selectedSnapshot;
    private FolderTreeNode? _selectedFolder;
    private BackupFileKey? _selectedFileKey;
    private string? _lastRestoredPath;

    private bool _suppressTimelineSelection;
    private bool _suppressFolderSelection;
    private bool _suppressFileSelection;

    internal DiffOutcome? CurrentDiffOutcome { get; private set; }
    internal string CurrentSnapshotPreviewText { get; private set; } = string.Empty;

    public enum FileChangeStatus
    {
        Unchanged = 0,
        Added = 1,
        Modified = 2,
        DeletedLater = 3,
    }

    internal readonly record struct BackupFileKey(string SourceId, string RelativePath) : IEquatable<BackupFileKey>
    {
        public bool Equals(BackupFileKey other) =>
            string.Equals(SourceId, other.SourceId, StringComparison.Ordinal) &&
            string.Equals(RelativePath, other.RelativePath, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(SourceId ?? string.Empty),
                StringComparer.OrdinalIgnoreCase.GetHashCode(RelativePath ?? string.Empty));
    }

    public sealed class FolderTreeNode : INotifyPropertyChanged
    {
        private bool _isExpanded = true;
        private bool _isSelected;

        public string Title { get; init; } = string.Empty;
        public string Glyph { get; init; } = "\uED25";
        public string? SourceId { get; init; }
        public string? RelativePrefix { get; init; }
        public int FileCount { get; set; }
        public List<FolderTreeNode> Children { get; } = new();

        public string CountText => FileCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"({FileCount})")
            : string.Empty;

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public sealed record BackupFileRow(
        BackupSnapshot Snapshot,
        BackupFileEntry Entry,
        string Name,
        string FolderDisplay,
        string SizeText,
        string ModifiedText,
        FileChangeStatus Status,
        string StatusText,
        Brush StatusBackground,
        Brush StatusForeground)
    {
        internal BackupFileKey Key => new(Entry.SourceId, Entry.RelativePath);
    }

    public sealed record PreviewLineRow(
        DiffKind Kind,
        string OldLineText,
        string NewLineText,
        string Marker,
        string Text,
        Brush RowBackground,
        Brush MarkerForeground,
        Brush TextForeground);

    public sealed record TimelineSnapshotItem(
        BackupSnapshot Snapshot,
        string DisplayStamp,
        string Subtitle,
        string GroupHeader,
        Visibility GroupHeaderVisibility,
        Visibility PinnedVisibility);

    /// <summary>Opens the Time Machine recovery browser, or activates the existing instance.</summary>
    public static void ShowTimeline(BackupService? service)
    {
        if (s_open != null)
        {
            try
            {
                if (service != null && !ReferenceEquals(s_open._service, service))
                    s_open.AttachService(service);
                else
                    s_open.ReloadVaultAndTimeline();

                if (s_open.WindowState == WindowState.Minimized)
                    s_open.WindowState = WindowState.Normal;
                s_open.Activate();
                return;
            }
            catch
            {
                s_open = null;
            }
        }

        var window = new BackupTimelineWindow(service);
        s_open = window;
        window.Show();
    }

    internal BackupTimelineWindow(BackupService? service)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyDarkTitleBar();
        Closed += OnWindowClosed;
        AttachService(service);
    }

    private void AttachService(BackupService? service)
    {
        if (_service != null)
            _service.Changed -= OnServiceChanged;

        _service = service;
        if (_service != null)
            _service.Changed += OnServiceChanged;

        ReloadVaultAndTimeline();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_service != null)
        {
            _service.Changed -= OnServiceChanged;
            _service = null;
        }

        if (ReferenceEquals(s_open, this))
            s_open = null;
    }

    private void OnServiceChanged()
    {
        if (Dispatcher.CheckAccess())
            OnServiceChangedUi();
        else
            Dispatcher.BeginInvoke(new Action(OnServiceChangedUi));
    }

    private void OnServiceChangedUi()
    {
        // Avoid resetting active search/selection mid-backup tick; reload only when snapshot count or vault state changes.
        BackupVaultState state = _service?.GetVaultState() ?? BackupVaultState.Unconfigured;
        if (state != BackupVaultState.Ready)
        {
            ReloadVaultAndTimeline();
            return;
        }

        var latest = _service!.ListSnapshots(forceReload: false);
        bool snapshotListChanged = latest.Count != _allSnapshots.Count ||
            (latest.Count > 0 && _allSnapshots.Count > 0 && !string.Equals(latest[0].Id, _allSnapshots[0].Id, StringComparison.Ordinal));
        if (snapshotListChanged || VaultStateBanner.Visibility == Visibility.Visible)
        {
            ReloadVaultAndTimeline();
        }
    }

    private void ApplyDarkTitleBar()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int dark = 1;
            Win32Helper.DwmSetWindowAttribute(hwnd, Win32Helper.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        }
        catch { }
    }

    internal void ReloadVaultAndTimeline()
    {
        BackupVaultState state = _service?.GetVaultState() ?? BackupVaultState.Unconfigured;
        if (state != BackupVaultState.Ready)
        {
            ApplyVaultUnavailableState(state);
            return;
        }

        VaultStateBanner.Visibility = Visibility.Collapsed;
        UnlockErrorText.Visibility = Visibility.Collapsed;
        WorkspaceGrid.IsEnabled = true;
        WorkspaceGrid.Opacity = 1.0;

        _allSnapshots = _service!.ListSnapshots(forceReload: true).ToList();
        _snapshotIndexById.Clear();
        _snapshotFileMap.Clear();

        for (int i = 0; i < _allSnapshots.Count; i++)
        {
            var snap = _allSnapshots[i];
            _snapshotIndexById[snap.Id] = i;
            var map = new Dictionary<BackupFileKey, BackupFileEntry>(snap.Files.Count);
            foreach (var entry in snap.Files)
                map[new BackupFileKey(entry.SourceId, entry.RelativePath)] = entry;
            _snapshotFileMap[snap.Id] = map;
        }

        if (_selectedSnapshot != null)
            _selectedSnapshot = _allSnapshots.FirstOrDefault(s => string.Equals(s.Id, _selectedSnapshot.Id, StringComparison.Ordinal));
        _selectedSnapshot ??= _allSnapshots.FirstOrDefault();

        RebuildTimelineItems(preserveSelection: true);
        RebuildFolderTree();
        RebuildFilesList(preserveTrackedFileKey: true);
        UpdateTopHeaderAndActions();
    }

    private void ApplyVaultUnavailableState(BackupVaultState state)
    {
        _allSnapshots.Clear();
        _snapshotIndexById.Clear();
        _snapshotFileMap.Clear();
        _selectedSnapshot = null;
        _selectedFolder = null;

        TimelineList.ItemsSource = null;
        FolderTree.ItemsSource = null;
        FilesList.ItemsSource = null;
        DiffLinesList.ItemsSource = null;
        CurrentDiffOutcome = null;
        CurrentSnapshotPreviewText = string.Empty;

        VaultStateBanner.Visibility = Visibility.Visible;
        WorkspaceGrid.IsEnabled = false;
        WorkspaceGrid.Opacity = 0.45;

        if (state == BackupVaultState.LockedNeedsPassphrase)
        {
            VaultStateBanner.Background = BannerAmberBackBrush;
            VaultStateBanner.BorderBrush = BannerAmberBorderBrush;
            VaultBannerIcon.Text = "\uE72E";
            VaultBannerIcon.Foreground = AmberForeBrush;
            VaultBannerTitleText.Text = UiText.Tr("Backup vault is locked on this PC");
            VaultBannerBodyText.Text = UiText.Tr("Enter your recovery passphrase to unlock encrypted snapshots and browse or restore your files.");
            UnlockControlsPanel.Visibility = Visibility.Visible;
            SetupControlsPanel.Visibility = Visibility.Collapsed;
        }
        else if (state == BackupVaultState.DestinationOffline)
        {
            VaultStateBanner.Background = BannerAmberBackBrush;
            VaultStateBanner.BorderBrush = BannerAmberBorderBrush;
            VaultBannerIcon.Text = "\uE7BA";
            VaultBannerIcon.Foreground = AmberForeBrush;
            VaultBannerTitleText.Text = UiText.Tr("Backup drive is disconnected");
            VaultBannerBodyText.Text = UiText.Tr("Connect your backup drive or network share to browse snapshots, or check your vault folder in Time Machine Settings.");
            UnlockControlsPanel.Visibility = Visibility.Collapsed;
            SetupControlsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            VaultStateBanner.Background = BannerCyanBackBrush;
            VaultStateBanner.BorderBrush = BannerCyanBorderBrush;
            VaultBannerIcon.Text = "\uE81C";
            VaultBannerIcon.Foreground = CyanForeBrush;
            VaultBannerTitleText.Text = UiText.Tr("Set up Time Machine to start protecting files");
            VaultBannerBodyText.Text = UiText.Tr("Choose a backup folder and set a recovery passphrase in Time Machine Settings to capture encrypted snapshots.");
            UnlockControlsPanel.Visibility = Visibility.Collapsed;
            SetupControlsPanel.Visibility = Visibility.Visible;
        }

        SnapshotSummaryText.Text = UiText.Tr("No unlocked backup vault");
        FilesCountBadgeText.Text = string.Empty;
        DiffSummaryBadgeText.Text = "—";
        PreviewEmptyText.Text = UiText.Tr("Unlock or configure your Time Machine vault above to inspect snapshots.");
        PreviewEmptyText.Visibility = Visibility.Visible;
        StatusText.Text = UiText.Tr("Waiting for an unlocked Time Machine vault.");
        UpdateActionButtons();
    }

    // =========================================================================
    // Timeline Scrubber & "Changed versions only" Filtering
    // =========================================================================

    private void RebuildTimelineItems(bool preserveSelection)
    {
        bool changedOnly = ChangedOnlyCheck.IsChecked == true;
        var filteredSnapshots = new List<BackupSnapshot>(_allSnapshots.Count);

        for (int i = 0; i < _allSnapshots.Count; i++)
        {
            if (!changedOnly || DidSnapshotChangeForSelection(i))
                filteredSnapshots.Add(_allSnapshots[i]);
        }

        DateTime nowLocal = DateTime.Now;
        string? lastGroup = null;
        var items = new List<TimelineSnapshotItem>(filteredSnapshots.Count);

        foreach (var snap in filteredSnapshots)
        {
            DateTime local = snap.CreatedUtc.ToLocalTime();
            string group = ClassifyTimelineGroup(local, nowLocal);
            bool showGroupHeader = !string.Equals(group, lastGroup, StringComparison.Ordinal);
            lastGroup = group;

            string stamp = local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            string sub = !string.IsNullOrWhiteSpace(snap.Label)
                ? UiText.Format("{0} · {1} files", snap.Label, snap.TotalFiles)
                : UiText.Format("{0} files · {1}", snap.TotalFiles, FormatBytes(snap.TotalBytes));

            items.Add(new TimelineSnapshotItem(
                Snapshot: snap,
                DisplayStamp: stamp,
                Subtitle: sub,
                GroupHeader: group,
                GroupHeaderVisibility: showGroupHeader ? Visibility.Visible : Visibility.Collapsed,
                PinnedVisibility: snap.Pinned ? Visibility.Visible : Visibility.Collapsed));
        }

        string? previousSelectedId = preserveSelection ? _selectedSnapshot?.Id : null;

        _suppressTimelineSelection = true;
        try
        {
            TimelineList.ItemsSource = items;
            TimelineEmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            TimelineSnapshotItem? targetItem = null;
            if (previousSelectedId != null)
                targetItem = items.FirstOrDefault(it => string.Equals(it.Snapshot.Id, previousSelectedId, StringComparison.Ordinal));
            targetItem ??= items.FirstOrDefault();

            TimelineList.SelectedItem = targetItem;
            _selectedSnapshot = targetItem?.Snapshot;
        }
        finally
        {
            _suppressTimelineSelection = false;
        }

        if (!string.Equals(previousSelectedId, _selectedSnapshot?.Id, StringComparison.Ordinal))
        {
            RebuildFolderTree();
            RebuildFilesList(preserveTrackedFileKey: true);
            UpdateTopHeaderAndActions();
        }
    }

    private static string ClassifyTimelineGroup(DateTime localTime, DateTime nowLocal)
    {
        double ageDays = (nowLocal.Date - localTime.Date).TotalDays;
        if (ageDays <= 0.5)
            return UiText.Tr("Today");
        if (ageDays <= 30.5)
            return UiText.Tr("Last 30 days");
        return UiText.Tr("Older");
    }

    private bool DidSnapshotChangeForSelection(int snapIndex)
    {
        var snap = _allSnapshots[snapIndex];
        var olderSnap = snapIndex + 1 < _allSnapshots.Count ? _allSnapshots[snapIndex + 1] : null;
        var currMap = _snapshotFileMap[snap.Id];
        var olderMap = olderSnap != null ? _snapshotFileMap[olderSnap.Id] : null;

        // 1. Specific file selected/tracked:
        if (_selectedFileKey is { } fileKey)
        {
            bool inCurrent = currMap.TryGetValue(fileKey, out var currEntry);
            if (olderMap == null)
                return inCurrent; // Added in the initial snapshot.

            bool inOlder = olderMap.TryGetValue(fileKey, out var olderEntry);
            if (inCurrent && !inOlder) return true; // Added
            if (!inCurrent && inOlder) return true; // Deleted
            if (inCurrent && inOlder) return !HaveSameContent(currEntry!, olderEntry!); // Modified
            return false;
        }

        // 2. Folder scope (or All files):
        if (olderMap == null)
            return snap.Files.Any(MatchesSelectedFolder);

        foreach (var entry in snap.Files)
        {
            if (!MatchesSelectedFolder(entry)) continue;
            var key = new BackupFileKey(entry.SourceId, entry.RelativePath);
            if (!olderMap.TryGetValue(key, out var prev) || !HaveSameContent(entry, prev))
                return true;
        }

        foreach (var prevEntry in olderSnap!.Files)
        {
            if (!MatchesSelectedFolder(prevEntry)) continue;
            var key = new BackupFileKey(prevEntry.SourceId, prevEntry.RelativePath);
            if (!currMap.ContainsKey(key))
                return true;
        }

        return false;
    }

    // =========================================================================
    // Folder Tree
    // =========================================================================

    private void RebuildFolderTree()
    {
        string? prevSourceId = _selectedFolder?.SourceId;
        string? prevPrefix = _selectedFolder?.RelativePrefix;

        bool allDates = AllDatesSearchCheck.IsChecked == true;
        IEnumerable<BackupSnapshot> sourceSnapshots = allDates
            ? _allSnapshots
            : (_selectedSnapshot != null ? [_selectedSnapshot] : Array.Empty<BackupSnapshot>());

        var sourceLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenUniqueFiles = new HashSet<BackupFileKey>();
        var filesForTree = new List<BackupFileEntry>();

        foreach (var snap in sourceSnapshots)
        {
            foreach (var src in snap.Sources)
            {
                if (!sourceLabels.ContainsKey(src.Id))
                    sourceLabels[src.Id] = src.Label;
            }

            foreach (var file in snap.Files)
            {
                if (seenUniqueFiles.Add(new BackupFileKey(file.SourceId, file.RelativePath)))
                    filesForTree.Add(file);
            }
        }

        var rootNode = new FolderTreeNode
        {
            Title = UiText.Tr("All files"),
            Glyph = "\uE8B7",
            SourceId = null,
            RelativePrefix = null,
            FileCount = filesForTree.Count,
            IsExpanded = true,
        };

        var sourceNodes = new Dictionary<string, FolderTreeNode>(StringComparer.Ordinal);
        foreach (var (srcId, label) in sourceLabels)
        {
            var srcNode = new FolderTreeNode
            {
                Title = label,
                Glyph = "\uED25",
                SourceId = srcId,
                RelativePrefix = string.Empty,
                IsExpanded = true,
            };
            sourceNodes[srcId] = srcNode;
            rootNode.Children.Add(srcNode);
        }

        foreach (var entry in filesForTree)
        {
            if (!sourceNodes.TryGetValue(entry.SourceId, out var srcNode))
            {
                srcNode = new FolderTreeNode
                {
                    Title = entry.SourceId,
                    Glyph = "\uED25",
                    SourceId = entry.SourceId,
                    RelativePrefix = string.Empty,
                    IsExpanded = true,
                };
                sourceNodes[entry.SourceId] = srcNode;
                rootNode.Children.Add(srcNode);
            }

            srcNode.FileCount++;
            string normalized = entry.RelativePath.Replace('\\', '/');
            int lastSlash = normalized.LastIndexOf('/');
            if (lastSlash <= 0) continue;

            string[] parts = normalized[..lastSlash].Split('/', StringSplitOptions.RemoveEmptyEntries);
            FolderTreeNode parent = srcNode;
            var prefixBuilder = new StringBuilder();

            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) prefixBuilder.Append('/');
                prefixBuilder.Append(parts[i]);
                string currentPrefix = prefixBuilder.ToString();

                var child = parent.Children.FirstOrDefault(c =>
                    string.Equals(c.Title, parts[i], StringComparison.OrdinalIgnoreCase));
                if (child == null)
                {
                    child = new FolderTreeNode
                    {
                        Title = parts[i],
                        Glyph = "\uE8B7",
                        SourceId = entry.SourceId,
                        RelativePrefix = currentPrefix,
                        IsExpanded = i < 1,
                    };
                    parent.Children.Add(child);
                }

                child.FileCount++;
                parent = child;
            }
        }

        SortFolderChildrenRecursive(rootNode);

        FolderTreeNode selectedTarget = FindMatchingFolderNode(rootNode, prevSourceId, prevPrefix) ?? rootNode;
        selectedTarget.IsSelected = true;
        _selectedFolder = selectedTarget;

        _suppressFolderSelection = true;
        try
        {
            FolderTree.ItemsSource = new[] { rootNode };
        }
        finally
        {
            _suppressFolderSelection = false;
        }
    }

    private static void SortFolderChildrenRecursive(FolderTreeNode node)
    {
        if (node.Children.Count > 1 && node.SourceId != null)
            node.Children.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
        foreach (var child in node.Children)
            SortFolderChildrenRecursive(child);
    }

    private static FolderTreeNode? FindMatchingFolderNode(FolderTreeNode current, string? sourceId, string? relativePrefix)
    {
        if (string.Equals(current.SourceId, sourceId, StringComparison.Ordinal) &&
            string.Equals(current.RelativePrefix ?? string.Empty, relativePrefix ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        foreach (var child in current.Children)
        {
            var found = FindMatchingFolderNode(child, sourceId, relativePrefix);
            if (found != null) return found;
        }

        return null;
    }

    private bool MatchesSelectedFolder(BackupFileEntry entry)
    {
        if (_selectedFolder == null || _selectedFolder.SourceId == null)
            return true;

        if (!string.Equals(entry.SourceId, _selectedFolder.SourceId, StringComparison.Ordinal))
            return false;

        string? prefix = _selectedFolder.RelativePrefix;
        if (string.IsNullOrEmpty(prefix))
            return true;

        string normalized = entry.RelativePath.Replace('\\', '/');
        return normalized.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // Files List & File Status Computation
    // =========================================================================

    private void RebuildFilesList(bool preserveTrackedFileKey)
    {
        string query = SearchBox.Text.Trim();
        bool allDates = AllDatesSearchCheck.IsChecked == true;
        var rows = new List<BackupFileRow>();

        if (allDates && _allSnapshots.Count > 0)
        {
            var seenKeys = new HashSet<BackupFileKey>();

            // If a snapshot is currently selected, prefer its version for files that exist in it,
            // then append deleted/historical files from newer-to-older snapshots across all dates.
            IEnumerable<BackupSnapshot> orderedSearchOrder = _selectedSnapshot != null
                ? new[] { _selectedSnapshot }.Concat(_allSnapshots.Where(s => !string.Equals(s.Id, _selectedSnapshot.Id, StringComparison.Ordinal)))
                : _allSnapshots;

            foreach (var snap in orderedSearchOrder)
            {
                int snapIdx = _snapshotIndexById.GetValueOrDefault(snap.Id, 0);
                foreach (var entry in snap.Files)
                {
                    if (!MatchesSelectedFolder(entry)) continue;
                    if (!MatchesSearchQuery(snap, entry, query)) continue;

                    var key = new BackupFileKey(entry.SourceId, entry.RelativePath);
                    if (!seenKeys.Add(key)) continue;

                    rows.Add(BuildFileRow(snap, snapIdx, entry, includeSnapshotDateInFolder: !ReferenceEquals(snap, _selectedSnapshot)));
                }
            }
        }
        else if (_selectedSnapshot != null)
        {
            int snapIdx = _snapshotIndexById.GetValueOrDefault(_selectedSnapshot.Id, 0);
            foreach (var entry in _selectedSnapshot.Files)
            {
                if (!MatchesSelectedFolder(entry)) continue;
                if (!MatchesSearchQuery(_selectedSnapshot, entry, query)) continue;

                rows.Add(BuildFileRow(_selectedSnapshot, snapIdx, entry, includeSnapshotDateInFolder: false));
            }
        }

        rows.Sort((a, b) =>
        {
            int cmp = string.Compare(a.FolderDisplay, b.FolderDisplay, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        FilesCountBadgeText.Text = rows.Count == 1
            ? UiText.Tr("1 file")
            : UiText.Format("{0} files", rows.Count);

        FilesEmptyText.Text = !string.IsNullOrEmpty(query) && !allDates
            ? UiText.Tr("No matching files in this snapshot. Turn on 'Search all dates' to find deleted files.")
            : UiText.Tr("No matching files found.");
        FilesEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        BackupFileRow? toSelect = null;
        if (_selectedFileKey is { } trackedKey)
            toSelect = rows.FirstOrDefault(r => r.Key.Equals(trackedKey));

        if (toSelect == null && (!preserveTrackedFileKey || ChangedOnlyCheck.IsChecked != true))
            toSelect = rows.FirstOrDefault();

        _suppressFileSelection = true;
        try
        {
            FilesList.ItemsSource = rows;
            FilesList.SelectedItem = toSelect;
            if (toSelect != null)
                _selectedFileKey = toSelect.Key;
            else if (!preserveTrackedFileKey && ChangedOnlyCheck.IsChecked != true)
                _selectedFileKey = null;
        }
        finally
        {
            _suppressFileSelection = false;
        }

        UpdatePreviewAndDiff();
        UpdateActionButtons();
    }

    private static bool MatchesSearchQuery(BackupSnapshot snap, BackupFileEntry entry, string query)
    {
        if (string.IsNullOrEmpty(query)) return true;
        if (entry.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;

        var source = snap.Sources.FirstOrDefault(s => string.Equals(s.Id, entry.SourceId, StringComparison.Ordinal));
        return source != null && source.Label.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private BackupFileRow BuildFileRow(BackupSnapshot snap, int snapIndex, BackupFileEntry entry, bool includeSnapshotDateInFolder)
    {
        string normalized = entry.RelativePath.Replace('\\', '/');
        string name = Path.GetFileName(normalized);
        int slash = normalized.LastIndexOf('/');
        string subDir = slash > 0 ? normalized[..slash].Replace('/', '\\') : string.Empty;

        string sourceLabel = snap.Sources.FirstOrDefault(s => string.Equals(s.Id, entry.SourceId, StringComparison.Ordinal))?.Label
            ?? entry.SourceId;
        string folderDisplay = string.IsNullOrEmpty(subDir) ? sourceLabel : sourceLabel + "\\" + subDir;
        if (includeSnapshotDateInFolder)
        {
            string stamp = snap.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            folderDisplay = $"{folderDisplay} ({stamp})";
        }

        string sizeText = FormatBytes(entry.Size);
        string modifiedText = entry.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        FileChangeStatus status = ComputeFileStatus(snap, snapIndex, entry);
        (string statusText, Brush back, Brush fore) = status switch
        {
            FileChangeStatus.Added => (UiText.Tr("Added"), StatusAddedBackBrush, StatusAddedForeBrush),
            FileChangeStatus.Modified => (UiText.Tr("Modified"), StatusModifiedBackBrush, StatusModifiedForeBrush),
            FileChangeStatus.DeletedLater => (UiText.Tr("Deleted later"), StatusDeletedBackBrush, StatusDeletedForeBrush),
            _ => (UiText.Tr("Unchanged"), StatusUnchangedBackBrush, StatusUnchangedForeBrush),
        };

        return new BackupFileRow(
            Snapshot: snap,
            Entry: entry,
            Name: name,
            FolderDisplay: folderDisplay,
            SizeText: sizeText,
            ModifiedText: modifiedText,
            Status: status,
            StatusText: statusText,
            StatusBackground: back,
            StatusForeground: fore);
    }

    private FileChangeStatus ComputeFileStatus(BackupSnapshot snap, int snapIndex, BackupFileEntry entry)
    {
        var key = new BackupFileKey(entry.SourceId, entry.RelativePath);
        var newerSnap = snapIndex > 0 ? _allSnapshots[snapIndex - 1] : null;
        var newestSnap = _allSnapshots.Count > 0 ? _allSnapshots[0] : null;

        bool missingInNewerSnapshot =
            (newerSnap != null && !_snapshotFileMap[newerSnap.Id].ContainsKey(key)) ||
            (newestSnap != null && !ReferenceEquals(newestSnap, snap) && !_snapshotFileMap[newestSnap.Id].ContainsKey(key));

        string? diskPath = TryResolveDiskPath(snap, entry, out bool sourceRootExists);
        bool missingOnDisk = sourceRootExists && diskPath != null && !File.Exists(diskPath);

        if (missingInNewerSnapshot || missingOnDisk)
            return FileChangeStatus.DeletedLater;

        var olderSnap = snapIndex + 1 < _allSnapshots.Count ? _allSnapshots[snapIndex + 1] : null;
        if (olderSnap == null || !_snapshotFileMap[olderSnap.Id].TryGetValue(key, out var olderEntry))
            return FileChangeStatus.Added;

        if (!HaveSameContent(entry, olderEntry))
            return FileChangeStatus.Modified;

        return FileChangeStatus.Unchanged;
    }

    internal static bool HaveSameContent(BackupFileEntry a, BackupFileEntry b)
    {
        if (a.Size != b.Size || a.Chunks.Count != b.Chunks.Count)
            return false;

        for (int i = 0; i < a.Chunks.Count; i++)
        {
            if (!string.Equals(a.Chunks[i], b.Chunks[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    // =========================================================================
    // Live Preview & DiffPlex Comparison Against Current Disk
    // =========================================================================

    private void UpdatePreviewAndDiff()
    {
        CurrentDiffOutcome = null;
        CurrentSnapshotPreviewText = string.Empty;

        if (FilesList.SelectedItem is not BackupFileRow row)
        {
            PreviewTitleText.Text = UiText.Tr("LIVE PREVIEW AND DIFF");
            DiffSummaryBadgeText.Text = "—";
            DiffLinesList.ItemsSource = null;
            PreviewEmptyText.Text = _selectedFileKey != null && ChangedOnlyCheck.IsChecked == true
                ? UiText.Tr("The tracked file was deleted in this snapshot. Select an earlier snapshot on the timeline to inspect or restore it.")
                : UiText.Tr("Select a file above to preview its snapshot contents and compare with disk.");
            PreviewEmptyText.Visibility = Visibility.Visible;
            return;
        }

        var repo = _service?.TryEnsureRepositoryUnlocked();
        if (repo == null)
        {
            DiffLinesList.ItemsSource = null;
            DiffSummaryBadgeText.Text = "—";
            PreviewEmptyText.Text = UiText.Tr("Backup vault is locked.");
            PreviewEmptyText.Visibility = Visibility.Visible;
            return;
        }

        string snapStamp = row.Snapshot.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        PreviewTitleText.Text = $"{row.Name} · {snapStamp}";

        bool ok;
        string snapText;
        bool binaryOrLarge;
        try
        {
            ok = repo.TryReadTextPreview(row.Entry, MaxPreviewBytes, out snapText, out binaryOrLarge);
        }
        catch (Exception ex)
        {
            DiffLinesList.ItemsSource = null;
            DiffSummaryBadgeText.Text = UiText.Tr("Preview unavailable");
            PreviewEmptyText.Text = ex.Message;
            PreviewEmptyText.Visibility = Visibility.Visible;
            return;
        }

        if (!ok || binaryOrLarge)
        {
            DiffLinesList.ItemsSource = null;
            DiffSummaryBadgeText.Text = UiText.Tr("Binary / large file — preview not shown");
            PreviewEmptyText.Text = UiText.Tr("Binary / large file — preview not shown");
            PreviewEmptyText.Visibility = Visibility.Visible;
            return;
        }

        snapText = StripLeadingBom(snapText);
        CurrentSnapshotPreviewText = snapText;

        bool showRawOnly = RawPreviewToggle.IsChecked == true;
        string? diskPath = TryResolveDiskPath(row.Snapshot, row.Entry, out _);
        bool existsOnDisk = diskPath != null && File.Exists(diskPath);

        if (!existsOnDisk)
        {
            DiffSummaryBadgeText.Text = UiText.Tr("Deleted on disk — ready to restore");
            var rawRows = BuildRawPreviewRows(snapText);
            DiffLinesList.ItemsSource = rawRows;
            PreviewEmptyText.Text = UiText.Tr("Empty file (0 bytes).");
            PreviewEmptyText.Visibility = rawRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (!TryReadDiskText(diskPath!, MaxPreviewBytes, out string diskText))
        {
            DiffSummaryBadgeText.Text = UiText.Tr("Binary / large file — preview not shown");
            var rawRows = BuildRawPreviewRows(snapText);
            DiffLinesList.ItemsSource = rawRows;
            PreviewEmptyText.Visibility = rawRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        DiffOutcome diff = HistoryDiff.Compare(snapText, diskText);
        CurrentDiffOutcome = diff;

        if (diff.TooLarge)
        {
            DiffSummaryBadgeText.Text = UiText.Tr("Too large to compare");
        }
        else if (diff.Added == 0 && diff.Removed == 0)
        {
            DiffSummaryBadgeText.Text = UiText.Tr("Identical to current file on disk");
        }
        else
        {
            DiffSummaryBadgeText.Text = UiText.Format("+{0} −{1} lines", diff.Added, diff.Removed);
        }

        if (showRawOnly || diff.TooLarge)
        {
            var rawRows = BuildRawPreviewRows(snapText);
            DiffLinesList.ItemsSource = rawRows;
            PreviewEmptyText.Text = UiText.Tr("Empty file (0 bytes).");
            PreviewEmptyText.Visibility = rawRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        var diffRows = BuildDiffPreviewRows(diff.Rows);
        DiffLinesList.ItemsSource = diffRows;
        PreviewEmptyText.Text = UiText.Tr("Empty file (0 bytes).");
        PreviewEmptyText.Visibility = diffRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static List<PreviewLineRow> BuildRawPreviewRows(string text)
    {
        string[] lines = SplitLines(text);
        var list = new List<PreviewLineRow>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            list.Add(new PreviewLineRow(
                Kind: DiffKind.Unchanged,
                OldLineText: (i + 1).ToString(CultureInfo.InvariantCulture),
                NewLineText: string.Empty,
                Marker: " ",
                Text: lines[i],
                RowBackground: Brushes.Transparent,
                MarkerForeground: DiffNeutralMarkerBrush,
                TextForeground: DiffMutedInkBrush));
        }
        return list;
    }

    private static List<PreviewLineRow> BuildDiffPreviewRows(IReadOnlyList<DiffRow> rows)
    {
        var list = new List<PreviewLineRow>(rows.Count);
        foreach (var r in rows)
        {
            (string marker, Brush bg, Brush markerFg, Brush textFg) = r.Kind switch
            {
                DiffKind.Added => ("+", DiffAddedTintBrush, DiffAddedMarkerBrush, DiffPrimaryInkBrush),
                DiffKind.Removed => ("−", DiffRemovedTintBrush, DiffRemovedMarkerBrush, DiffPrimaryInkBrush),
                _ => (" ", Brushes.Transparent, DiffNeutralMarkerBrush, DiffMutedInkBrush),
            };

            list.Add(new PreviewLineRow(
                Kind: r.Kind,
                OldLineText: r.OldLine?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                NewLineText: r.NewLine?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                Marker: marker,
                Text: r.Text,
                RowBackground: bg,
                MarkerForeground: markerFg,
                TextForeground: textFg));
        }
        return list;
    }

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        if (normalized.EndsWith('\n') && lines.Length > 0 && lines[^1].Length == 0)
            return lines[..^1];
        return lines;
    }

    private static bool TryReadDiskText(string fullPath, int maxBytes, out string text)
    {
        text = string.Empty;
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32 * 1024);
            if (fs.Length > maxBytes)
                return false;

            byte[] raw = new byte[fs.Length];
            fs.ReadExactly(raw);

            int inspect = Math.Min(raw.Length, 4096);
            for (int i = 0; i < inspect; i++)
            {
                if (raw[i] == 0)
                    return false;
            }

            text = StripLeadingBom(Encoding.UTF8.GetString(raw));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string StripLeadingBom(string value) =>
        value.Length > 0 && value[0] == '\uFEFF' ? value[1..] : value;

    private static string? TryResolveDiskPath(BackupSnapshot snapshot, BackupFileEntry entry, out bool sourceRootExists)
    {
        sourceRootExists = false;
        var source = snapshot.Sources.FirstOrDefault(s => string.Equals(s.Id, entry.SourceId, StringComparison.Ordinal));
        if (source == null || string.IsNullOrWhiteSpace(source.RootPath))
            return null;

        try
        {
            string rootFull = Path.GetFullPath(source.RootPath);
            sourceRootExists = Directory.Exists(rootFull);
            string combined = Path.GetFullPath(Path.Combine(rootFull, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            string prefix = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? combined : null;
        }
        catch
        {
            return null;
        }
    }

    // =========================================================================
    // Header, Pinning & Safe Restore Actions
    // =========================================================================

    private void UpdateTopHeaderAndActions()
    {
        if (_selectedSnapshot == null)
        {
            SnapshotSummaryText.Text = _allSnapshots.Count == 0
                ? UiText.Tr("No snapshots saved in this vault yet")
                : UiText.Tr("No snapshot selected");
            PinSnapshotButton.IsEnabled = false;
            UpdateActionButtons();
            return;
        }

        string stamp = _selectedSnapshot.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        if (AllDatesSearchCheck.IsChecked == true)
        {
            SnapshotSummaryText.Text = UiText.Format("Searching across {0} snapshots · Selected {1} ({2})",
                _allSnapshots.Count, stamp, FormatBytes(_selectedSnapshot.TotalBytes));
        }
        else
        {
            SnapshotSummaryText.Text = UiText.Format("{0} · {1} files · {2}",
                stamp, _selectedSnapshot.TotalFiles, FormatBytes(_selectedSnapshot.TotalBytes));
        }

        PinSnapshotButton.IsEnabled = true;
        string pinLabel = _selectedSnapshot.Pinned
            ? UiText.Tr("Unpin snapshot")
            : UiText.Tr("Pin snapshot");
        PinSnapshotButton.Content = pinLabel;
        ButtonIcon.SetGlyph(PinSnapshotButton, _selectedSnapshot.Pinned ? "\uE77A" : "\uE718");
        AutomationProperties.SetName(PinSnapshotButton, pinLabel);

        UpdateActionButtons();
    }

    private void UpdateActionButtons()
    {
        bool vaultReady = _service?.GetVaultState() == BackupVaultState.Ready;
        bool hasSelectedFile = vaultReady && FilesList.SelectedItem is BackupFileRow;
        bool hasSelectedSnapshot = vaultReady && (_selectedSnapshot != null || FilesList.SelectedItem is BackupFileRow);

        RestoreCopyButton.IsEnabled = hasSelectedFile;
        ReplaceCurrentButton.IsEnabled = hasSelectedFile;
        RestoreToFolderButton.IsEnabled = hasSelectedSnapshot;
    }

    internal bool TogglePinSelectedSnapshot()
    {
        if (_selectedSnapshot == null) return false;
        var repo = _service?.TryEnsureRepositoryUnlocked();
        if (repo == null) return false;

        bool nextPinned = !_selectedSnapshot.Pinned;
        if (!repo.SetSnapshotPinned(_selectedSnapshot.Id, nextPinned))
            return false;

        ReloadVaultAndTimeline();
        StatusText.Text = nextPinned
            ? UiText.Tr("Snapshot pinned — protected from automatic thinning.")
            : UiText.Tr("Snapshot unpinned — normal Time Machine retention applies.");
        return true;
    }

    /// <summary>Safe default restore: writes a timestamped <c>(Restored ...)</c> copy beside the original file without overwriting.</summary>
    internal string RestoreSelectedCopy()
    {
        if (FilesList.SelectedItem is not BackupFileRow row)
            throw new InvalidOperationException("No snapshot file is selected.");

        var repo = _service?.TryEnsureRepositoryUnlocked()
            ?? throw new InvalidOperationException("Backup vault is not unlocked.");

        string restoredPath = repo.RestoreFileCopy(row.Snapshot, row.Entry);
        RecordCompletedRestore(restoredPath, UiText.Format("Restored copy: {0}", restoredPath));
        return restoredPath;
    }

    /// <summary>Atomically replaces the live file on disk with the selected snapshot version.</summary>
    internal string ReplaceSelectedCurrent()
    {
        if (FilesList.SelectedItem is not BackupFileRow row)
            throw new InvalidOperationException("No snapshot file is selected.");

        var repo = _service?.TryEnsureRepositoryUnlocked()
            ?? throw new InvalidOperationException("Backup vault is not unlocked.");

        string replacedPath = repo.RestoreFileReplace(row.Snapshot, row.Entry);
        RecordCompletedRestore(replacedPath, UiText.Format("Replaced current file: {0}", replacedPath));
        RebuildFilesList(preserveTrackedFileKey: true);
        return replacedPath;
    }

    internal int RestoreSelectionToDirectory(string destinationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        var repo = _service?.TryEnsureRepositoryUnlocked()
            ?? throw new InvalidOperationException("Backup vault is not unlocked.");

        if (FilesList.SelectedItem is BackupFileRow row)
        {
            int count = repo.RestoreSnapshotToDirectory(
                row.Snapshot,
                destinationDirectory,
                sourceIdFilter: row.Entry.SourceId,
                relativePrefixFilter: row.Entry.RelativePath);
            RecordCompletedRestore(destinationDirectory, UiText.Format("Restored {0} file to {1}", count, destinationDirectory));
            return count;
        }

        if (_selectedSnapshot == null)
            throw new InvalidOperationException("No snapshot is selected.");

        int restoredCount = repo.RestoreSnapshotToDirectory(
            _selectedSnapshot,
            destinationDirectory,
            sourceIdFilter: _selectedFolder?.SourceId,
            relativePrefixFilter: _selectedFolder?.RelativePrefix);
        RecordCompletedRestore(destinationDirectory, UiText.Format("Restored {0} files to {1}", restoredCount, destinationDirectory));
        return restoredCount;
    }

    private void RecordCompletedRestore(string path, string message)
    {
        _lastRestoredPath = path;
        StatusText.Text = message;
        ShowInExplorerButton.Visibility = Visibility.Visible;
        UpdatePreviewAndDiff();
    }

    // =========================================================================
    // Inline Unlock & UI Event Handlers
    // =========================================================================

    internal bool TryUnlockVaultInline(string? passphraseOverride = null)
    {
        if (_service == null) return false;

        string vaultPath = ResolveConfiguredVaultPath();
        string passphrase = passphraseOverride ?? UnlockPassphraseBox.Password;

        if (string.IsNullOrWhiteSpace(vaultPath))
        {
            ShowUnlockError(UiText.Tr("No backup vault path is configured."));
            return false;
        }

        if (string.IsNullOrEmpty(passphrase))
        {
            ShowUnlockError(UiText.Tr("Enter your recovery passphrase to unlock this vault."));
            return false;
        }

        bool unlocked = _service.TryUnlockWithPassphrase(vaultPath, passphrase);
        if (!unlocked)
        {
            ShowUnlockError(UiText.Tr("Incorrect recovery passphrase for this vault."));
            return false;
        }

        UnlockPassphraseBox.Password = string.Empty;
        UnlockErrorText.Visibility = Visibility.Collapsed;
        ReloadVaultAndTimeline();
        StatusText.Text = UiText.Tr("Backup vault unlocked.");
        return true;
    }

    private void ShowUnlockError(string message)
    {
        UnlockErrorText.Text = message;
        UnlockErrorText.Visibility = Visibility.Visible;
    }

    private string ResolveConfiguredVaultPath()
    {
        var repo = _service?.TryEnsureRepositoryUnlocked();
        if (repo != null && !string.IsNullOrWhiteSpace(repo.VaultPath))
            return repo.VaultPath;

        string? globalVaultPath = App.ConfigService?.Config.BackupVaultPath;
        if (!string.IsNullOrWhiteSpace(globalVaultPath))
            return globalVaultPath;

        if (_service != null &&
            typeof(BackupService).GetField("_config", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(_service) is AppConfig serviceConfig &&
            !string.IsNullOrWhiteSpace(serviceConfig.BackupVaultPath))
        {
            return serviceConfig.BackupVaultPath;
        }

        return string.Empty;
    }

    private void OnUnlockVaultClick(object sender, RoutedEventArgs e) => TryUnlockVaultInline();

    private void OnUnlockPassphraseKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        TryUnlockVaultInline();
        e.Handled = true;
    }

    private void OnOpenBackupSettingsClick(object sender, RoutedEventArgs e) => App.ShowSettingsSection("Backup");

    private void OnPinSnapshotClick(object sender, RoutedEventArgs e) => TogglePinSelectedSnapshot();

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        RebuildFilesList(preserveTrackedFileKey: false);
        UpdateTopHeaderAndActions();
    }

    private void OnAllDatesCheckChanged(object sender, RoutedEventArgs e)
    {
        RebuildFolderTree();
        RebuildFilesList(preserveTrackedFileKey: false);
        UpdateTopHeaderAndActions();
    }

    private void OnChangedOnlyCheckChanged(object sender, RoutedEventArgs e)
    {
        RebuildTimelineItems(preserveSelection: true);
        UpdatePreviewAndDiff();
    }

    private void OnRawPreviewToggleChanged(object sender, RoutedEventArgs e) => UpdatePreviewAndDiff();

    internal void SelectFolder(FolderTreeNode? node)
    {
        if (ReferenceEquals(_selectedFolder, node)) return;
        _suppressFolderSelection = true;
        try
        {
            if (_selectedFolder != null)
                _selectedFolder.IsSelected = false;
            _selectedFolder = node;
            if (_selectedFolder != null)
                _selectedFolder.IsSelected = true;
        }
        finally
        {
            _suppressFolderSelection = false;
        }

        RebuildFilesList(preserveTrackedFileKey: false);
        if (ChangedOnlyCheck.IsChecked == true)
            RebuildTimelineItems(preserveSelection: true);
    }

    private void OnFolderTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressFolderSelection) return;
        SelectFolder(e.NewValue as FolderTreeNode);
    }

    private void OnFilesSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFileSelection) return;
        if (FilesList.SelectedItem is BackupFileRow row)
            _selectedFileKey = row.Key;

        UpdatePreviewAndDiff();
        UpdateActionButtons();

        if (ChangedOnlyCheck.IsChecked == true)
            RebuildTimelineItems(preserveSelection: true);
    }

    private void OnTimelineSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTimelineSelection) return;
        _selectedSnapshot = (TimelineList.SelectedItem as TimelineSnapshotItem)?.Snapshot;
        RebuildFolderTree();
        RebuildFilesList(preserveTrackedFileKey: true);
        UpdateTopHeaderAndActions();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt)
        {
            if (key == Key.Up)
            {
                StepTimeline(-1);
                e.Handled = true;
                return;
            }
            if (key == Key.Down)
            {
                StepTimeline(+1);
                e.Handled = true;
                return;
            }
        }
    }

    internal void StepTimeline(int delta)
    {
        int count = TimelineList.Items.Count;
        if (count == 0) return;

        int current = TimelineList.SelectedIndex;
        int next = current < 0 ? 0 : Math.Clamp(current + delta, 0, count - 1);
        if (next == current) return;

        TimelineList.SelectedIndex = next;
        if (TimelineList.SelectedItem != null)
            TimelineList.ScrollIntoView(TimelineList.SelectedItem);
    }

    private void OnRestoreCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            RestoreSelectedCopy();
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("backup", "Restore copy failed", ex);
            StatusText.Text = UiText.Format("Restore failed: {0}", ex.Message);
        }
    }

    private void OnRestoreToFolderClick(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = UiText.Tr("Choose a destination folder for restored files"),
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
            return;

        try
        {
            RestoreSelectionToDirectory(dialog.SelectedPath);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("backup", "Restore to folder failed", ex);
            StatusText.Text = UiText.Format("Restore failed: {0}", ex.Message);
        }
    }

    private async void OnReplaceCurrentClick(object sender, RoutedEventArgs e)
    {
        if (FilesList.SelectedItem is not BackupFileRow row) return;

        string stamp = row.Snapshot.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string targetPath = TryResolveDiskPath(row.Snapshot, row.Entry, out _) ?? row.Entry.RelativePath;

        var dialog = new ModernWpf.Controls.ContentDialog
        {
            Owner = IsLoaded && IsVisible ? this : null,
            Title = UiText.Tr("Replace current file on disk?"),
            Content = UiText.Format("Overwrite '{0}' with the snapshot version from {1}? Use 'Restore Copy' instead if you want to keep both versions.",
                targetPath, stamp),
            PrimaryButtonText = UiText.Tr("Replace file"),
            CloseButtonText = UiText.Tr("Cancel"),
            DefaultButton = ModernWpf.Controls.ContentDialogButton.Close,
        };
        ModernWpf.ThemeManager.SetRequestedTheme(dialog, ModernWpf.ElementTheme.Dark);

        if (await dialog.ShowAsync() != ModernWpf.Controls.ContentDialogResult.Primary)
            return;

        try
        {
            ReplaceSelectedCurrent();
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("backup", "Replace current file failed", ex);
            StatusText.Text = UiText.Format("Restore failed: {0}", ex.Message);
        }
    }

    private void OnShowInExplorerClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastRestoredPath)) return;
        try
        {
            if (File.Exists(_lastRestoredPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastRestoredPath}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(_lastRestoredPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_lastRestoredPath}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("backup", "Opening Explorer for restored file failed", ex);
        }
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        double kb = bytes / 1024.0;
        if (kb < 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{kb:0.#} KB");
        double mb = kb / 1024.0;
        if (mb < 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{mb:0.#} MB");
        double gb = mb / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{gb:0.##} GB");
    }

    private static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
