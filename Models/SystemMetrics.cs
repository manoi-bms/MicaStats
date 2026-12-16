using System;
using System.Windows.Media;
using System.Linq;
using System.Collections.Generic;

namespace Kil0bitSystemMonitor.Models
{
    /// <summary>
    /// Whether a metric series has usable data. A graph has no "N/A" glyph, so a series that
    /// cannot be read must be distinguishable from one reading zero — otherwise a flat line at
    /// the baseline asserts "idle" when the truth is "unreadable".
    /// </summary>
    public enum Availability
    {
        /// <summary>The sensor could not be read at all (no counter, no driver, access denied).</summary>
        Unavailable,
        /// <summary>The sensor works but no sample has arrived yet.</summary>
        NoDataYet,
        /// <summary>At least one real sample is present.</summary>
        Value
    }

    public class DiskMetric
    {
        public string Name { get; set; } = "";
        public float SpacePercent { get; set; }
        public float ActivityPercent { get; set; }

        /// <summary>Free capacity in bytes, or 0 if the drive was not ready.</summary>
        public ulong FreeBytes { get; set; }

        /// <summary>Total capacity in bytes, or 0 if the drive was not ready.</summary>
        public ulong TotalBytes { get; set; }
    }

    /// <summary>
    /// Which slice of the stats panel is shown. <see cref="All"/> is the full click-opened
    /// panel; the rest are the per-module hover dropdowns, one per taskbar section — the
    /// iStat Menus model where every menu bar item owns its own dropdown.
    /// </summary>
    public enum PanelSection
    {
        All,
        Cpu,
        Memory,
        Gpu,
        Network,
        Disks,
        Battery
    }

    public class SystemMetrics
    {
        public float CpuUsage { get; set; }
        public float RamPercent { get; set; }
        public float GpuUsage { get; set; }

        /// <summary>GPU temperature in Celsius, or -1 when no source could supply it.</summary>
        public float GpuTemperature { get; set; }

        public float NetUpKbps { get; set; }
        public float NetDownKbps { get; set; }
        public string NetUpText { get; set; } = "0 KB/s";
        public string NetDownText { get; set; } = "0 KB/s";
        public float DiskUsage { get; set; }
        public float DiskPercent { get; set; }
        public System.Collections.Generic.List<DiskMetric> Disks { get; set; } = new();

        /// <summary>
        /// Per-logical-processor usage, ordered by (NUMA node, index-within-node). Empty when
        /// per-core sampling is unavailable. The array index is a display ordinal, not a
        /// processor number — the counter's second field restarts per NUMA node.
        /// </summary>
        public float[] CoreUsage { get; set; } = System.Array.Empty<float>();

        /// <summary>Total physical memory in bytes, or 0 if unknown.</summary>
        public ulong RamTotalBytes { get; set; }

        /// <summary>Physical memory currently in use in bytes, or 0 if unknown.</summary>
        public ulong RamUsedBytes { get; set; }

        /// <summary>
        /// Share of total CPU time spent in kernel mode ("% Privileged Time" of the totals
        /// instance), or -1 when the counter could not be read. Drives the iStat-style
        /// User/System split; 0 is a legitimate reading, so the sentinel must be negative.
        /// </summary>
        public float CpuSystem { get; set; } = -1f;

        /// <summary>
        /// Commit charge in use as a percentage of the commit limit, or 0 if unknown. The
        /// closest Windows analogue to macOS "memory pressure" for the panel's second ring.
        /// </summary>
        public float CommitPercent { get; set; }

        /// <summary>Commit charge in use, bytes. 0 if unknown.</summary>
        public ulong CommitUsedBytes { get; set; }

        /// <summary>Commit limit, bytes. 0 if unknown.</summary>
        public ulong CommitLimitBytes { get; set; }

        /// <summary>System file cache, bytes. 0 if unknown.</summary>
        public ulong CachedBytes { get; set; }

        /// <summary>
        /// Hottest CPU core in Celsius, published by Core Temp or a hardware-monitor app; -1
        /// when no publisher is running (the die sensors need ring-0, which this app avoids).
        /// </summary>
        public float CpuTemperature { get; set; } = -1f;

        /// <summary>
        /// Every reading the sensor registry produced this tick — thermal zones, per-adapter
        /// GPU temperature, fan, power and throttle state. Empty when no source is available,
        /// which is the normal state on a machine with no monitoring tool installed and no
        /// thermal zone, and is why the panel must render absence deliberately.
        /// </summary>
        public System.Collections.Generic.IReadOnlyList<Services.Sensors.SensorReading> Sensors { get; set; }
            = System.Array.Empty<Services.Sensors.SensorReading>();

        /// <summary>Effective CPU clock in GHz (base clock x performance ratio), or 0 if unknown.</summary>
        public float CpuFrequencyGhz { get; set; }

        /// <summary>Dedicated GPU memory in use, bytes. 0 if unknown.</summary>
        public ulong GpuVramUsedBytes { get; set; }

        /// <summary>The monitored adapter's name, or empty when none matched.</summary>
        public string NetAdapterName { get; set; } = "";

        /// <summary>The monitored adapter's IPv4 address, or empty when unknown.</summary>
        public string NetIpAddress { get; set; } = "";

        /// <summary>Bytes received since this app started sampling.</summary>
        public ulong NetSessionDownBytes { get; set; }

        /// <summary>Bytes sent since this app started sampling.</summary>
        public ulong NetSessionUpBytes { get; set; }

        // ----- Battery ----------------------------------------------------------------------
        // Sampled on a slower cadence than the rest (WMI is not free) and cached between ticks.

        /// <summary>Charge percentage, or -1 when this machine has no battery.</summary>
        public int BatteryPercent { get; set; } = -1;

        /// <summary>True when a battery is present and the machine is on mains power.</summary>
        public bool BatteryOnAc { get; set; }

        public bool BatteryCharging { get; set; }

        /// <summary>Charge or discharge power in watts, or 0 when idle or unreported.</summary>
        public float BatteryWatts { get; set; }

        /// <summary>
        /// Minutes of charge left at the measured draw, or -1 when that cannot be computed.
        /// Deliberately not Windows' own estimate, which reports a 136-year sentinel when it
        /// does not know.
        /// </summary>
        public int BatteryMinutesLeft { get; set; } = -1;

        /// <summary>Wear as a percentage of design capacity, or -1 until it has been read.</summary>
        public float BatteryHealthPercent { get; set; } = -1f;

        /// <summary>True when a battery was found at all.</summary>
        public bool HasBattery => BatteryPercent >= 0;
    }

    /// <summary>A paired display device. Only a hash of its token is kept.</summary>
    public sealed record RemoteDisplayDevice(string Id, string Name, string TokenHash, DateTime PairedAt, DateTime LastSeen);

    public class AppConfig : System.ComponentModel.INotifyPropertyChanged
    {
        /// <summary>
        /// Schema version of the persisted file. Bumped when a field's meaning changes so a
        /// future build can migrate rather than guess.
        /// </summary>
        public const int CurrentVersion = 3;

        private int _configVersion = CurrentVersion;
        private string _appLanguage = "th";

        private bool _showOverlay = true;
        private bool _lockPosition = false;
        // On by default: a monitor that has to be started by hand is off exactly when something
        // goes wrong. ConfigService writes the Run key from this on every launch, so this — not
        // the installer — is where the default lives.
        private bool _launchOnStartup = true;
        private bool _showCpu = true;
        private bool _showRam = true;
        private bool _showGpu = true;
        private bool _showTemp = true;
        private bool _showDisk = true;
        private bool _showDiskSpeed = true;
        private bool _showNetUp = true;
        private bool _showNetDown = true;
        private string _networkAdapter = "Default";
        private string _gpuAdapter = "Default";
        private string _selectedDisks = "All";
        private string _displayStyle = "Text";
        private string _fontFamily = "Segoe UI";
        private string _accentColorHex = "#FFFFFF";
        private string _labelColorHex = "#00CCFF";
        private double _x = 100;
        private double _y = 100;
        private bool _hideOnFullscreen = true;
        private bool _stickToTaskbar = true;
        private bool _showBackground = false;
        private string _backgroundColorHex = "#B4141414";
        private double _scaleFactor = 1.0;
        private bool _isTextBold = true;
        private int _columnSpacing = 6;

        private string _theme = "Default";
        private int _updateInterval = 1000;
        private int _gpuIndex = 0;
        private bool _showPods = true;
        private string _podColorHex = "#0FFFFFFF";
        private bool _alwaysOnTop = true;

        // Sparkline rendering. Deliberately orthogonal to DisplayStyle, which is really a
        // label-width axis ("CPU" vs "C") — a third DisplayStyle value would make
        // compact-labels-plus-graphs unexpressible.
        private bool _showGraphs = false;
        private int _graphHistorySeconds = 60;
        private bool _showPanelOnClick = true;
        private bool _stackedTaskbar = true;
        private bool _hoverPanels = true;
        private bool _avoidStartMenu = true;

        // Screen capture
        private string _captureFolder = "";
        private string _captureNameTemplate = "MicaStats_{yyyy}-{MM}-{dd}_{HH}-{mm}-{ss}";
        private string _captureFormat = "Png";
        private int _captureJpegQuality = 92;
        private bool _captureIncludeCursor;
        private bool _captureCopyToClipboard = true;
        private bool _captureAutoSave = true;
        private bool _captureOpenEditor = true;
        private int _captureDelaySeconds;
        private string _captureRedactStyle = "Pixelate";
        private bool _captureHotkeysEnabled = true;
        private string _captureOcrLanguage = "";
        private string _captureOcrApiMode = "OpenAiVision";
        private string _captureOcrApiUrl = "";
        private string _captureOcrApiModel = "";
        private string _captureOcrApiFieldName = "file";

        // Updates
        private bool _autoCheckUpdates = true;
        private string _lastUpdateCheckUtc = "";
        private string _skippedUpdateVersion = "";

        // Appearance follow-up
        private string _overlayTheme = "Auto";

        // Diagnostics
        private bool _showBattery = true;
        private bool _slowdownRecording = true;
        private bool _slowdownAutoCapture = true;
        private int _slowdownWindowSeconds = 300;
        private int _slowdownCpuPercent = 90;
        private int _slowdownDiskMbPerSec = 150;
        private int _slowdownMemoryPercent = 92;
        private int _slowdownSustainSeconds = 8;
        private bool _alertsEnabled = true;
        private string _alertRules = "";

        // Orphan search watchdog. Thresholds are deliberately conservative: a missed orphan
        // costs a core until the next scan, a false positive destroys work somebody intended.
        private bool _watchOrphanedSearches = true;
        private int _orphanCpuSecondsThreshold = 120;
        private int _orphanGraceMinutes = 5;
        private int _orphanTrustedMaxDepth = 3;
        private string[] _orphanBinaryAllowlist = new[] { @"\Git\usr\bin\find.exe" };
        private string[] _orphanExpectedParents = new[] { "bash.exe", "sh.exe", "pwsh.exe", "cmd.exe" };
        private string _captureHotkeyRegion = "Ctrl+Shift+1";
        private string _captureHotkeyWindow = "Ctrl+Shift+2";
        private string _captureHotkeyFullScreen = "Ctrl+Shift+3";
        private string _captureHotkeyScrolling = "Ctrl+Shift+4";
        private string _captureHotkeyOcr = "Ctrl+Shift+5";

        // Per-section label colors (null = use global LabelColorHex)
        private string? _netLabelColorHex = null;
        private string? _cpuRamLabelColorHex = null;
        private string? _gpuLabelColorHex = null;
        private string? _diskLabelColorHex = null;

        // Per-section metric/accent colors (null = use global AccentColorHex)
        private string? _netAccentColorHex = null;
        private string? _cpuRamAccentColorHex = null;
        private string? _gpuAccentColorHex = null;
        private string? _diskAccentColorHex = null;

        public int ConfigVersion { get => _configVersion; set { Set(ref _configVersion, value); } }

        /// <summary>
        /// Language used by application chrome. This deliberately does not set the process culture:
        /// notes, timestamps and imported data must keep their existing formatting semantics.
        /// </summary>
        public string AppLanguage
        {
            get => _appLanguage;
            set => Set(ref _appLanguage, string.Equals(value?.Trim(), "en", StringComparison.OrdinalIgnoreCase) ? "en" : "th");
        }

        public bool ShowOverlay { get => _showOverlay; set { Set(ref _showOverlay, value); } }
        public bool LockPosition { get => _lockPosition; set { Set(ref _lockPosition, value); } }
        public bool LaunchOnStartup { get => _launchOnStartup; set { Set(ref _launchOnStartup, value); } }

        public bool ShowCpu { get => _showCpu; set { Set(ref _showCpu, value); } }
        public bool ShowRam { get => _showRam; set { Set(ref _showRam, value); } }
        public bool ShowGpu { get => _showGpu; set { Set(ref _showGpu, value); } }
        public bool ShowTemp { get => _showTemp; set { Set(ref _showTemp, value); } }
        public bool ShowDisk { get => _showDisk; set { Set(ref _showDisk, value); } }
        public bool ShowDiskSpeed { get => _showDiskSpeed; set { Set(ref _showDiskSpeed, value); } }
        public bool ShowNetUp { get => _showNetUp; set { Set(ref _showNetUp, value); } }
        public bool ShowNetDown { get => _showNetDown; set { Set(ref _showNetDown, value); } }

        public string NetworkAdapter { get => _networkAdapter; set { Set(ref _networkAdapter, value); } }
        public string GpuAdapter { get => _gpuAdapter; set { Set(ref _gpuAdapter, value); } }
        public string SelectedDisks { get => _selectedDisks; set { Set(ref _selectedDisks, value); } }
        public string DisplayStyle { get => _displayStyle; set { Set(ref _displayStyle, value); } }
        public string FontFamily { get => _fontFamily; set { Set(ref _fontFamily, value); } }

        public string AccentColorHex { get => _accentColorHex; set { if (Set(ref _accentColorHex, value)) OnPropertyChanged(nameof(AccentColor)); } }
        public string LabelColorHex { get => _labelColorHex; set { if (Set(ref _labelColorHex, value)) OnPropertyChanged(nameof(LabelColor)); } }
        public string BackgroundColorHex { get => _backgroundColorHex; set { if (Set(ref _backgroundColorHex, value)) OnPropertyChanged(nameof(BackgroundColor)); } }

        public double ScaleFactor { get => _scaleFactor; set { Set(ref _scaleFactor, value); } }
        public bool IsTextBold { get => _isTextBold; set { Set(ref _isTextBold, value); } }
        public int ColumnSpacing { get => _columnSpacing; set { Set(ref _columnSpacing, Math.Clamp(value, 0, 20)); } }

        public string Theme { get => _theme; set { Set(ref _theme, value); } }
        public int UpdateInterval { get => _updateInterval; set { Set(ref _updateInterval, value); } }
        public int GpuIndex { get => _gpuIndex; set { Set(ref _gpuIndex, value); } }
        public bool ShowPods { get => _showPods; set { Set(ref _showPods, value); } }
        public string PodColorHex { get => _podColorHex; set { if (Set(ref _podColorHex, value)) OnPropertyChanged(nameof(PodColor)); } }
        public bool AlwaysOnTop { get => _alwaysOnTop; set { Set(ref _alwaysOnTop, value); } }

        /// <summary>Render a live sparkline beside each metric value in the overlay.</summary>
        public bool ShowGraphs { get => _showGraphs; set { Set(ref _showGraphs, value); } }

        /// <summary>Seconds of history the detail panel graphs span.</summary>
        public int GraphHistorySeconds { get => _graphHistorySeconds; set { Set(ref _graphHistorySeconds, Math.Clamp(value, 10, 300)); } }

        /// <summary>Whether tapping the overlay opens the detail panel.</summary>
        public bool ShowPanelOnClick { get => _showPanelOnClick; set { Set(ref _showPanelOnClick, value); } }

        /// <summary>
        /// iStat-style taskbar layout: each metric is its own module with a small dim label
        /// stacked above a bold value (network as paired ↑/↓ lines). Orthogonal to
        /// DisplayStyle and ShowGraphs for the same reason ShowGraphs is — combining either
        /// with stacking must stay expressible. Off = the classic two-row inline layout.
        /// </summary>
        public bool StackedTaskbar { get => _stackedTaskbar; set { Set(ref _stackedTaskbar, value); } }

        /// <summary>
        /// Hovering a stacked-taskbar module opens that section's own detail dropdown after a
        /// short dwell, iStat-style. Only active while <see cref="StackedTaskbar"/> is on,
        /// because the classic layout fuses two metrics per column.
        /// </summary>
        public bool HoverPanels { get => _hoverPanels; set { Set(ref _hoverPanels, value); } }

        /// <summary>
        /// Cap the stacked overlay's width so it never overlaps the taskbar's own buttons.
        /// A centred Windows 11 taskbar moves its Start button LEFT as icons are added, so a
        /// fixed-position overlay eventually collides; with this on, sparklines hide first,
        /// then trailing modules, and everything returns once the space is back.
        /// </summary>
        public bool AvoidStartMenu { get => _avoidStartMenu; set { Set(ref _avoidStartMenu, value); } }

        // ----- Screen capture ---------------------------------------------------------------

        /// <summary>Where captures are saved. Empty means Pictures\MicaStats.</summary>
        public string CaptureFolder { get => _captureFolder; set { Set(ref _captureFolder, value); } }

        /// <summary>File-name template; see CaptureFileNamer for the tokens.</summary>
        public string CaptureNameTemplate { get => _captureNameTemplate; set { Set(ref _captureNameTemplate, value); } }

        /// <summary>"Png" or "Jpeg". Stored as text so the config file stays readable.</summary>
        public string CaptureFormat { get => _captureFormat; set { Set(ref _captureFormat, value); } }

        public int CaptureJpegQuality { get => _captureJpegQuality; set { Set(ref _captureJpegQuality, value); } }

        /// <summary>Composite the mouse pointer into the capture.</summary>
        public bool CaptureIncludeCursor { get => _captureIncludeCursor; set { Set(ref _captureIncludeCursor, value); } }

        public bool CaptureCopyToClipboard { get => _captureCopyToClipboard; set { Set(ref _captureCopyToClipboard, value); } }

        public bool CaptureAutoSave { get => _captureAutoSave; set { Set(ref _captureAutoSave, value); } }

        /// <summary>Open the annotation editor after a capture instead of finishing silently.</summary>
        public bool CaptureOpenEditor { get => _captureOpenEditor; set { Set(ref _captureOpenEditor, value); } }

        /// <summary>Seconds to wait before capturing, for catching menus and hover states.</summary>
        public int CaptureDelaySeconds { get => _captureDelaySeconds; set { Set(ref _captureDelaySeconds, value); } }

        /// <summary>"Pixelate", "Blur" or "Solid".</summary>
        public string CaptureRedactStyle { get => _captureRedactStyle; set { Set(ref _captureRedactStyle, value); } }

        public bool CaptureHotkeysEnabled { get => _captureHotkeysEnabled; set { Set(ref _captureHotkeysEnabled, value); } }

        // ----- Updates ----------------------------------------------------------------------

        /// <summary>Check GitHub for a newer release in the background, at most once a day.</summary>
        public bool AutoCheckUpdates { get => _autoCheckUpdates; set { Set(ref _autoCheckUpdates, value); } }

        /// <summary>When the last check ran, as a round-trip UTC timestamp. Empty means never.</summary>
        public string LastUpdateCheckUtc { get => _lastUpdateCheckUtc; set { Set(ref _lastUpdateCheckUtc, value); } }

        /// <summary>A version the user chose not to be reminded about again.</summary>
        public string SkippedUpdateVersion { get => _skippedUpdateVersion; set { Set(ref _skippedUpdateVersion, value); } }

        /// <summary>
        /// Which colours the taskbar overlay draws with: "Auto", "Light" or "Dark".
        ///
        /// <para>
        /// The overlay paints directly onto the taskbar, so its colours only work against
        /// whatever the taskbar is. <b>Auto</b> follows the Windows setting — a light taskbar
        /// gets dark ink and darkened accents, a dark one keeps exactly the colours the app has
        /// always used. Light and Dark pin it regardless of Windows.
        /// </para>
        ///
        /// <para>
        /// A colour you have customised yourself is never overridden; only values still at
        /// their shipped default follow the theme.
        /// </para>
        /// </summary>
        public string OverlayTheme { get => _overlayTheme; set { Set(ref _overlayTheme, value); } }

        // ----- Diagnostics ------------------------------------------------------------------

        /// <summary>Show the battery module in the taskbar overlay. Ignored on a desktop.</summary>
        public bool ShowBattery { get => _showBattery; set { Set(ref _showBattery, value); } }

        /// <summary>
        /// Keep a rolling window of per-process activity so a stall can be explained after it
        /// has passed. Off means the app cannot answer "what was that?" — nothing else in
        /// Windows keeps that history either.
        /// </summary>
        public bool SlowdownRecording { get => _slowdownRecording; set { Set(ref _slowdownRecording, value); } }

        /// <summary>Write a report by itself when a threshold is crossed.</summary>
        public bool SlowdownAutoCapture { get => _slowdownAutoCapture; set { Set(ref _slowdownAutoCapture, value); } }

        /// <summary>Seconds of history retained for the report.</summary>
        public int SlowdownWindowSeconds
        {
            get => _slowdownWindowSeconds;
            set { Set(ref _slowdownWindowSeconds, Math.Clamp(value, 60, 900)); }
        }

        public int SlowdownCpuPercent
        {
            get => _slowdownCpuPercent;
            set { Set(ref _slowdownCpuPercent, Math.Clamp(value, 50, 100)); }
        }

        public int SlowdownDiskMbPerSec
        {
            get => _slowdownDiskMbPerSec;
            set { Set(ref _slowdownDiskMbPerSec, Math.Clamp(value, 10, 5000)); }
        }

        public int SlowdownMemoryPercent
        {
            get => _slowdownMemoryPercent;
            set { Set(ref _slowdownMemoryPercent, Math.Clamp(value, 50, 100)); }
        }

        public int SlowdownSustainSeconds
        {
            get => _slowdownSustainSeconds;
            set { Set(ref _slowdownSustainSeconds, Math.Clamp(value, 2, 120)); }
        }

        /// <summary>Say something when a threshold rule is breached.</summary>
        public bool AlertsEnabled { get => _alertsEnabled; set { Set(ref _alertsEnabled, value); } }

        /// <summary>
        /// The alert rules, as <c>id:enabled:threshold:sustain</c> separated by semicolons.
        /// See AlertRuleSettings for why this is a flat string rather than nested JSON.
        /// </summary>
        public string AlertRules { get => _alertRules; set { Set(ref _alertRules, value); } }

        /// <summary>Whether to watch for whole-drive searches left running with no parent.</summary>
        public bool WatchOrphanedSearches
        {
            get => _watchOrphanedSearches;
            set { Set(ref _watchOrphanedSearches, value); }
        }

        // Windows handle leak watchdog: enabled by default using a single low-cost kernel snapshot.
        private bool _watchHandleLeaks = true;
        private int _handleLeakCriticalThreshold = 10_000;
        private int _handleLeakMinGrowth = 1_500;

        /// <summary>Whether to watch for Windows kernel/GUI handle leaks and show a warning toast.</summary>
        public bool WatchHandleLeaks
        {
            get => _watchHandleLeaks;
            set { Set(ref _watchHandleLeaks, value); }
        }

        /// <summary>Absolute handle count ceiling for non-System processes before warning.</summary>
        public int HandleLeakCriticalThreshold
        {
            get => _handleLeakCriticalThreshold;
            set { Set(ref _handleLeakCriticalThreshold, Math.Clamp(value, 2_000, 200_000)); }
        }

        /// <summary>Minimum sustained handle growth over baseline before flagging a leak.</summary>
        public int HandleLeakMinGrowth
        {
            get => _handleLeakMinGrowth;
            set { Set(ref _handleLeakMinGrowth, Math.Clamp(value, 200, 50_000)); }
        }

        /// <summary>Rule 3. Clamped so a hand-edited config cannot disable the guard entirely.</summary>
        public int OrphanCpuSecondsThreshold
        {
            get => _orphanCpuSecondsThreshold;
            set { Set(ref _orphanCpuSecondsThreshold, Math.Clamp(value, 10, 86_400)); }
        }

        /// <summary>Rule 4, in minutes. Clamped for the same reason.</summary>
        public int OrphanGraceMinutes
        {
            get => _orphanGraceMinutes;
            set { Set(ref _orphanGraceMinutes, Math.Clamp(value, 1, 1440)); }
        }

        /// <summary>
        /// Rule 2. The deepest <c>-maxdepth</c> trusted as a bound on a whole-drive scan. Kept
        /// small because under Git Bash <c>/</c> is every drive at once; clamped to 0..32 so a
        /// hand-edited config cannot make every depth look shallow.
        /// </summary>
        public int OrphanTrustedMaxDepth
        {
            get => _orphanTrustedMaxDepth;
            set { Set(ref _orphanTrustedMaxDepth, Math.Clamp(value, 0, 32)); }
        }

        /// <summary>
        /// Rule 1. Image-path suffixes, not names: <c>C:\Windows\System32\find.exe</c> is an
        /// unrelated Microsoft tool that shares the file name and must never match.
        /// </summary>
        public string[] OrphanBinaryAllowlist
        {
            get => _orphanBinaryAllowlist;
            set { Set(ref _orphanBinaryAllowlist, value ?? Array.Empty<string>()); }
        }

        /// <summary>Rule 5. Parent images that mean a human is still receiving the output.</summary>
        public string[] OrphanExpectedParents
        {
            get => _orphanExpectedParents;
            set { Set(ref _orphanExpectedParents, value ?? Array.Empty<string>()); }
        }

        public string CaptureHotkeyRegion { get => _captureHotkeyRegion; set { Set(ref _captureHotkeyRegion, value); } }
        public string CaptureHotkeyWindow { get => _captureHotkeyWindow; set { Set(ref _captureHotkeyWindow, value); } }
        public string CaptureHotkeyFullScreen { get => _captureHotkeyFullScreen; set { Set(ref _captureHotkeyFullScreen, value); } }
        public string CaptureHotkeyScrolling { get => _captureHotkeyScrolling; set { Set(ref _captureHotkeyScrolling, value); } }
        public string CaptureHotkeyOcr { get => _captureHotkeyOcr; set { Set(ref _captureHotkeyOcr, value); } }
        public string CaptureOcrLanguage { get => _captureOcrLanguage; set { Set(ref _captureOcrLanguage, value ?? string.Empty); } }
        public string CaptureOcrApiMode { get => _captureOcrApiMode; set { Set(ref _captureOcrApiMode, string.IsNullOrWhiteSpace(value) ? "OpenAiVision" : value.Trim()); } }
        public string CaptureOcrApiUrl { get => _captureOcrApiUrl; set { Set(ref _captureOcrApiUrl, value?.Trim() ?? string.Empty); } }
        public string CaptureOcrApiModel { get => _captureOcrApiModel; set { Set(ref _captureOcrApiModel, value?.Trim() ?? string.Empty); } }
        public string CaptureOcrApiFieldName { get => _captureOcrApiFieldName; set { Set(ref _captureOcrApiFieldName, string.IsNullOrWhiteSpace(value) ? "file" : value.Trim()); } }

        // Per-section label colors (null/empty = inherit global LabelColorHex)
        public string? NetLabelColorHex { get => _netLabelColorHex; set { Set(ref _netLabelColorHex, value); } }
        public string? CpuRamLabelColorHex { get => _cpuRamLabelColorHex; set { Set(ref _cpuRamLabelColorHex, value); } }
        public string? GpuLabelColorHex { get => _gpuLabelColorHex; set { Set(ref _gpuLabelColorHex, value); } }
        public string? DiskLabelColorHex { get => _diskLabelColorHex; set { Set(ref _diskLabelColorHex, value); } }

        // Per-section metric/accent colors (null/empty = inherit global AccentColorHex)
        public string? NetAccentColorHex { get => _netAccentColorHex; set { Set(ref _netAccentColorHex, value); } }
        public string? CpuRamAccentColorHex { get => _cpuRamAccentColorHex; set { Set(ref _cpuRamAccentColorHex, value); } }
        public string? GpuAccentColorHex { get => _gpuAccentColorHex; set { Set(ref _gpuAccentColorHex, value); } }
        public string? DiskAccentColorHex { get => _diskAccentColorHex; set { Set(ref _diskAccentColorHex, value); } }

        public double X { get => _x; set { Set(ref _x, value); } }
        public double Y { get => _y; set { Set(ref _y, value); } }
        public bool HideOnFullscreen { get => _hideOnFullscreen; set { Set(ref _hideOnFullscreen, value); } }
        public bool StickToTaskbar { get => _stickToTaskbar; set { Set(ref _stickToTaskbar, value); } }
        public bool ShowBackground { get => _showBackground; set { Set(ref _showBackground, value); } }

        // ----- MicaPad ----------------------------------------------------------------------

        private string _padHotkey = "Ctrl+Alt+N";
        private string _padFontFamily = "Cascadia Mono";
        private double _padFontSize = 14;
        private bool _padWordWrap = true;
        private bool _padShowLineNumbers = true;
        private int _padHistoryDays = 90;
        private bool _padReopenAtLogin = true;
        private string _padTheme = Kil0bitSystemMonitor.Services.Pad.PadThemes.Dark;
        private bool _padMarkdown = true;
        private bool _padAutoClose = true;
        private bool _padDiagrams = true;
        private bool _padKroki;
        private bool _padReadingFont = true;
        private bool _padWebImages;
        private bool _padSemanticSearch;
        private bool _padAiEnabled;
        private string _padEmbeddingServer = "";
        private string _padEmbeddingModel = "";
        private bool _padRerank;
        private string _padRerankServer = "";
        private string _padRerankModel = "";
        private string _padKrokiServer = Kil0bitSystemMonitor.Services.Pad.KrokiClient.DefaultServer;

        /// <summary>Global shortcut that shows MicaPad, in <c>HotkeyParser</c> syntax. Empty turns it off.</summary>
        public string PadHotkey { get => _padHotkey; set { Set(ref _padHotkey, value ?? ""); } }

        /// <summary>Editor font; a blank value falls back to Cascadia Mono.</summary>
        public string PadFontFamily
        {
            get => _padFontFamily;
            set { Set(ref _padFontFamily, string.IsNullOrWhiteSpace(value) ? "Cascadia Mono" : value.Trim()); }
        }

        /// <summary>Editor font size in device-independent pixels, 8 to 48. Zoom multiplies it.</summary>
        public double PadFontSize { get => _padFontSize; set { Set(ref _padFontSize, Math.Clamp(value, 8, 48)); } }

        /// <summary>Word wrap in MicaPad; also toggled with Alt+Z.</summary>
        public bool PadWordWrap { get => _padWordWrap; set { Set(ref _padWordWrap, value); } }

        /// <summary>Show line numbers in the editor; also toggled from MicaPad's menu (Ctrl+G is Go to line).</summary>
        public bool PadShowLineNumbers { get => _padShowLineNumbers; set { Set(ref _padShowLineNumbers, value); } }

        /// <summary>
        /// Days of history kept per note, and the age at which closed notes go to the Recycle Bin.
        /// At least 7, so the hourly tier of the history policy always exists.
        /// </summary>
        public int PadHistoryDays { get => _padHistoryDays; set { Set(ref _padHistoryDays, Math.Clamp(value, 7, 3650)); } }

        /// <summary>Reopen MicaPad at login when it was open at shutdown.</summary>
        public bool PadReopenAtLogin { get => _padReopenAtLogin; set { Set(ref _padReopenAtLogin, value); } }

        /// <summary>
        /// MicaPad's own theme, "Dark" or "Light"; any other value reads as Dark. Nothing else in
        /// MicaStats follows it.
        /// </summary>
        public string PadTheme
        {
            get => _padTheme;
            set { Set(ref _padTheme, Kil0bitSystemMonitor.Services.Pad.PadThemes.Normalize(value)); }
        }

        /// <summary>
        /// Markdown formatting for notes and .md/.markdown/.txt files; off shows them as plain text.
        /// A language chosen for a tab still wins.
        /// </summary>
        public bool PadMarkdown { get => _padMarkdown; set { Set(ref _padMarkdown, value); } }

        /// <summary>Show original Markdown beside a read-only live preview when that workspace is available.</summary>
        public bool PadMarkdownSplitPreview { get => _padMarkdownSplitPreview; set { Set(ref _padMarkdownSplitPreview, value); } }

        /// <summary>The preview's share of the source/preview workspace; independent of AI/Search pane width.</summary>
        public double PadMarkdownPreviewRatio
        {
            get => _padMarkdownPreviewRatio;
            set { Set(ref _padMarkdownPreviewRatio, double.IsFinite(value) ? Math.Clamp(value, 0.2, 0.8) : 0.5); }
        }

        /// <summary>Auto-close brackets and quotes in MicaPad.</summary>
        public bool PadAutoClose { get => _padAutoClose; set { Set(ref _padAutoClose, value); } }

        /// <summary>Draw a picture under each diagram block (Mermaid, Graphviz, Markmap; the rest through Kroki) in Markdown tabs.</summary>
        public bool PadDiagrams { get => _padDiagrams; set { Set(ref _padDiagrams, value); } }

        /// <summary>
        /// Draw the types MicaPad cannot draw itself (PlantUML, D2, ...) by sending that block's
        /// text to <see cref="PadKrokiServer"/>. Off by default: nothing leaves the PC until it is on.
        /// </summary>
        public bool PadKroki { get => _padKroki; set { Set(ref _padKroki, value); } }

        /// <summary>The Kroki server: an http or https address, kept without its trailing slash; anything else reads as https://kroki.io.</summary>
        public string PadKrokiServer
        {
            get => _padKrokiServer;
            set
            {
                Set(ref _padKrokiServer, Kil0bitSystemMonitor.Services.Pad.KrokiClient.TryParseServer(value, out var server)
                    ? server
                    : Kil0bitSystemMonitor.Services.Pad.KrokiClient.DefaultServer);
            }
        }

        /// <summary>
        /// Prose in Markdown tabs in a reading font (Segoe UI Variable Text); code, inline code and
        /// tables stay in the editor font (Wiki.js spec 1.1).
        /// </summary>
        public bool PadReadingFont { get => _padReadingFont; set { Set(ref _padReadingFont, value); } }

        /// <summary>
        /// Download images with an http or https address in Markdown notes (Wiki.js spec 6.3). Off by
        /// default: like Kroki, nothing leaves the PC until it is on, and a web image tells its server
        /// that the note was opened.
        /// </summary>
        public bool PadWebImages { get => _padWebImages; set { Set(ref _padWebImages, value); } }

        /// <summary>
        /// The width of MicaPad's side pane (the AI pane or Search notes), set by dragging the splitter.
        /// Stored within 260..900 (NaN is the default 360); the window fits it again to its own size.
        /// </summary>
        public double PadPaneWidth
        {
            get => _padPaneWidth;
            set { Set(ref _padPaneWidth, double.IsNaN(value) ? 360 : Math.Clamp(value, 260, 900)); }
        }

        /// <summary>
        /// Search notes by meaning (search spec 2): passages of the notes are sent to
        /// <see cref="PadEmbeddingServer"/>. Off by default: keyword search needs no server and
        /// nothing leaves the PC until it is on. Turning it off deletes the stored vectors.
        /// </summary>
        public bool PadSemanticSearch { get => _padSemanticSearch; set { Set(ref _padSemanticSearch, value); } }

        /// <summary>
        /// AI actions in MicaPad (MicaPad AI spec 1). Off by default: nothing goes to the AI provider
        /// until the user turns this on and runs an action.
        /// </summary>
        public bool PadAiEnabled { get => _padAiEnabled; set { Set(ref _padAiEnabled, value); } }

        /// <summary>The embedding server's base address (MicaPad adds <c>/embeddings</c>), normalized like the Kroki server; anything else reads as empty.</summary>
        public string PadEmbeddingServer
        {
            get => _padEmbeddingServer;
            set { Set(ref _padEmbeddingServer, Kil0bitSystemMonitor.Services.Pad.KrokiClient.TryParseServer(value, out var server) ? server : ""); }
        }

        /// <summary>The embedding model name sent with each request; empty sends none.</summary>
        public string PadEmbeddingModel { get => _padEmbeddingModel; set { Set(ref _padEmbeddingModel, (value ?? "").Trim()); } }

        /// <summary>Reorder results with <see cref="PadRerankServer"/>; only used while <see cref="PadSemanticSearch"/> is on.</summary>
        public bool PadRerank { get => _padRerank; set { Set(ref _padRerank, value); } }

        /// <summary>The reranker's base address (MicaPad adds <c>/rerank</c>), normalized; anything else reads as empty.</summary>
        public string PadRerankServer
        {
            get => _padRerankServer;
            set { Set(ref _padRerankServer, Kil0bitSystemMonitor.Services.Pad.KrokiClient.TryParseServer(value, out var server) ? server : ""); }
        }

        /// <summary>The rerank model name; empty sends none.</summary>
        public string PadRerankModel { get => _padRerankModel; set { Set(ref _padRerankModel, (value ?? "").Trim()); } }

        private bool _useGpuRendering;

        /// <summary>
        /// Draw MicaStats' windows with the GPU (WPF's Direct3D 9 path). Off by default: on the
        /// owner's machine that path got stuck rebuilding its swap chain every frame, and each
        /// rebuild enumerates the display devices under Windows' display lock, which froze Explorer
        /// and the taskbar (2026-09-30 and 2026-10-01). Read at startup; a change needs a restart.
        /// </summary>
        public bool UseGpuRendering { get => _useGpuRendering; set { Set(ref _useGpuRendering, value); } }

        // Meeting preferences only. Audio, transcript and selected notes never enter config.json.
        private string _meetingMicrophoneId = "";
        private string _meetingOutputId = "";
        private string _meetingAsrService = "ASR2";
        private string _meetingAiResponseLanguage = "auto";
        private string _meetingAsr1BaseUrl = "";
        private string _meetingAsr2BaseUrl = "";
        private string _meetingTtsBaseUrl = "";
        public string MeetingMicrophoneId { get => _meetingMicrophoneId; set => Set(ref _meetingMicrophoneId, value ?? ""); }
        public string MeetingOutputId { get => _meetingOutputId; set => Set(ref _meetingOutputId, value ?? ""); }
        public string MeetingAsrService { get => _meetingAsrService; set => Set(ref _meetingAsrService, value is "ASR1" or "Both" ? value : "ASR2"); }
        /// <summary>Language for generated meeting analysis; auto follows the conversation.</summary>
        public string MeetingAiResponseLanguage { get => _meetingAiResponseLanguage; set => Set(ref _meetingAiResponseLanguage, value is "th" or "en" ? value : "auto"); }
        /// <summary>ASR1 service base URL including its API prefix, such as <c>https://asr.example/v1</c>. Empty means unconfigured.</summary>
        public string MeetingAsr1BaseUrl { get => _meetingAsr1BaseUrl; set => Set(ref _meetingAsr1BaseUrl, (value ?? "").Trim()); }
        /// <summary>ASR2 service base URL including its API prefix, such as <c>https://asr.example/v1</c>. Empty means unconfigured.</summary>
        public string MeetingAsr2BaseUrl { get => _meetingAsr2BaseUrl; set => Set(ref _meetingAsr2BaseUrl, (value ?? "").Trim()); }
        /// <summary>TTS service base URL including its API prefix, such as <c>https://tts.example/v1</c>. Empty means unconfigured.</summary>
        public string MeetingTtsBaseUrl { get => _meetingTtsBaseUrl; set => Set(ref _meetingTtsBaseUrl, (value ?? "").Trim()); }
        private string _meetingPlaybackDeviceId = "";
        private string _meetingVoice = "default";
        public string MeetingPlaybackDeviceId { get => _meetingPlaybackDeviceId; set => Set(ref _meetingPlaybackDeviceId, value ?? ""); }
        public string MeetingVoice { get => _meetingVoice; set => Set(ref _meetingVoice, string.IsNullOrWhiteSpace(value) ? "default" : value.Trim()); }

        // ----- StackChan companion -----------------------------------------------------------
        // The remembered address identifies only the robot the user selected. MicaStats never
        // connects to an arbitrary nearby BLE device, and automatic head movement stays opt-in.
        private bool _stackChanEnabled;
        private bool _stackChanUseUsb;
        private bool _stackChanAutoReconnect;
        private string _stackChanDeviceAddress = "";
        private string _stackChanDeviceName = "";
        private bool _stackChanReactToLoad = true;
        private bool _stackChanReactToAlerts = true;
        private bool _stackChanReactToAi = true;
        private bool _stackChanReactToMeeting = true;
        private bool _stackChanAllowAutoMotion;
        private bool _stackChanQuietMode;
        private int _stackChanLedBrightness = 30;
        private int _stackChanUpdateSeconds = 5;

        public bool StackChanEnabled { get => _stackChanEnabled; set => Set(ref _stackChanEnabled, value); }
        public bool StackChanUseUsb { get => _stackChanUseUsb; set => Set(ref _stackChanUseUsb, value); }
        public bool StackChanAutoReconnect { get => _stackChanAutoReconnect; set => Set(ref _stackChanAutoReconnect, value); }
        // The companion lives in robot memory; after a robot restart, reconnecting loads it again (RAM only, no flash).
        private bool _stackChanAutoStartCompanion = true;
        public bool StackChanAutoStartCompanion { get => _stackChanAutoStartCompanion; set => Set(ref _stackChanAutoStartCompanion, value); }

        // Phone & tablet display: off by default, so nothing listens until the owner turns it on.
        private bool _remoteDisplayEnabled;
        private int _remoteDisplayPort = 47615;
        private bool _remoteDisplayAdbEnabled = true;
        private bool _remoteDisplayBluetoothEnabled = true;
        private string _remoteDisplayAdbPath = "";
        private string _remoteDisplayPcId = "";
        private System.Collections.Generic.List<RemoteDisplayDevice> _remoteDisplayDevices = new();
        public bool RemoteDisplayEnabled { get => _remoteDisplayEnabled; set => Set(ref _remoteDisplayEnabled, value); }
        public int RemoteDisplayPort { get => _remoteDisplayPort; set => Set(ref _remoteDisplayPort, Math.Clamp(value, 1024, 65534)); }
        public bool RemoteDisplayAdbEnabled { get => _remoteDisplayAdbEnabled; set => Set(ref _remoteDisplayAdbEnabled, value); }
        public bool RemoteDisplayBluetoothEnabled { get => _remoteDisplayBluetoothEnabled; set => Set(ref _remoteDisplayBluetoothEnabled, value); }
        public string RemoteDisplayAdbPath { get => _remoteDisplayAdbPath; set => Set(ref _remoteDisplayAdbPath, (value ?? "").Trim()); }
        public string RemoteDisplayPcId { get => _remoteDisplayPcId; set => Set(ref _remoteDisplayPcId, value ?? ""); }
        /// <summary>Paired phones and tablets; replaced as a whole on change so the config saves.</summary>
        public System.Collections.Generic.List<RemoteDisplayDevice> RemoteDisplayDevices
        {
            get => _remoteDisplayDevices;
            set => Set(ref _remoteDisplayDevices, value ?? new());
        }

        // Time Machine backup ("MicaVault"): off by default; unlocks silently via local DPAPI or via recovery passphrase.
        private bool _backupEnabled;
        private string _backupVaultPath = "";
        private string _backupVaultVolumeId = "";
        private bool _backupAutoResumeOnDriveArrival = true;
        private int _backupIntervalMinutes = 60;
        private bool _backupIncludeMicaStats = true;
        private bool _backupIncludeDocuments;
        private bool _backupIncludeDesktop;
        private bool _backupIncludePictures;
        private System.Collections.Generic.List<string> _backupCustomFolders = new();
        private System.Collections.Generic.List<string> _backupCustomExclusions = new();
        private bool _backupPauseInFullscreen = true;
        private bool _backupPauseInMeeting = true;
        private bool _backupPauseOnLowBattery = true;
        private bool _backupOffsiteEnabled;
        private string _backupS3EndpointUrl = "";
        private string _backupS3Bucket = "";
        private string _backupS3Region = "auto";
        private string _backupS3Prefix = "micavault";
        private string _backupS3AccessKeyId = "";
        private string _bareMetalTarget = "";
        private System.Collections.Generic.List<string> _bareMetalExtraVolumes = new();
        private bool _aiBackupInAsk;
        private bool _aiBackupInMcp;

        public bool BackupEnabled { get => _backupEnabled; set => Set(ref _backupEnabled, value); }
        public string BackupVaultPath { get => _backupVaultPath; set => Set(ref _backupVaultPath, (value ?? "").Trim()); }
        public string BackupVaultVolumeId { get => _backupVaultVolumeId; set => Set(ref _backupVaultVolumeId, (value ?? "").Trim()); }
        public bool BackupAutoResumeOnDriveArrival { get => _backupAutoResumeOnDriveArrival; set => Set(ref _backupAutoResumeOnDriveArrival, value); }
        public int BackupIntervalMinutes { get => _backupIntervalMinutes; set => Set(ref _backupIntervalMinutes, Math.Clamp(value, 15, 1440)); }
        public bool BackupIncludeMicaStats { get => _backupIncludeMicaStats; set => Set(ref _backupIncludeMicaStats, value); }
        public bool BackupIncludeDocuments { get => _backupIncludeDocuments; set => Set(ref _backupIncludeDocuments, value); }
        public bool BackupIncludeDesktop { get => _backupIncludeDesktop; set => Set(ref _backupIncludeDesktop, value); }
        public bool BackupIncludePictures { get => _backupIncludePictures; set => Set(ref _backupIncludePictures, value); }
        public System.Collections.Generic.List<string> BackupCustomFolders
        {
            get => _backupCustomFolders;
            set => Set(ref _backupCustomFolders, value ?? new());
        }
        public System.Collections.Generic.List<string> BackupCustomExclusions
        {
            get => _backupCustomExclusions;
            set => Set(ref _backupCustomExclusions, value ?? new());
        }
        public bool BackupPauseInFullscreen { get => _backupPauseInFullscreen; set => Set(ref _backupPauseInFullscreen, value); }
        public bool BackupPauseInMeeting { get => _backupPauseInMeeting; set => Set(ref _backupPauseInMeeting, value); }
        public bool BackupPauseOnLowBattery { get => _backupPauseOnLowBattery; set => Set(ref _backupPauseOnLowBattery, value); }
        public bool BackupOffsiteEnabled { get => _backupOffsiteEnabled; set => Set(ref _backupOffsiteEnabled, value); }
        public string BackupS3EndpointUrl { get => _backupS3EndpointUrl; set => Set(ref _backupS3EndpointUrl, (value ?? "").Trim()); }
        public string BackupS3Bucket { get => _backupS3Bucket; set => Set(ref _backupS3Bucket, (value ?? "").Trim()); }
        public string BackupS3Region { get => _backupS3Region; set => Set(ref _backupS3Region, string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim()); }
        public string BackupS3Prefix { get => _backupS3Prefix; set => Set(ref _backupS3Prefix, (value ?? "").Trim()); }
        public string BackupS3AccessKeyId { get => _backupS3AccessKeyId; set => Set(ref _backupS3AccessKeyId, (value ?? "").Trim()); }
        public string BareMetalTarget { get => _bareMetalTarget; set => Set(ref _bareMetalTarget, (value ?? "").Trim()); }
        public System.Collections.Generic.List<string> BareMetalExtraVolumes
        {
            get => _bareMetalExtraVolumes;
            set => Set(ref _bareMetalExtraVolumes, value ?? new());
        }
        public bool AiBackupInAsk { get => _aiBackupInAsk; set => Set(ref _aiBackupInAsk, value); }
        public bool AiBackupInMcp { get => _aiBackupInMcp; set => Set(ref _aiBackupInMcp, value); }
        public string StackChanDeviceAddress { get => _stackChanDeviceAddress; set => Set(ref _stackChanDeviceAddress, (value ?? "").Trim()); }
        public string StackChanDeviceName { get => _stackChanDeviceName; set => Set(ref _stackChanDeviceName, (value ?? "").Trim()); }
        public bool StackChanReactToLoad { get => _stackChanReactToLoad; set => Set(ref _stackChanReactToLoad, value); }
        public bool StackChanReactToAlerts { get => _stackChanReactToAlerts; set => Set(ref _stackChanReactToAlerts, value); }
        public bool StackChanReactToAi { get => _stackChanReactToAi; set => Set(ref _stackChanReactToAi, value); }
        public bool StackChanReactToMeeting { get => _stackChanReactToMeeting; set => Set(ref _stackChanReactToMeeting, value); }
        public bool StackChanAllowAutoMotion { get => _stackChanAllowAutoMotion; set => Set(ref _stackChanAllowAutoMotion, value); }
        public bool StackChanQuietMode { get => _stackChanQuietMode; set => Set(ref _stackChanQuietMode, value); }
        public int StackChanLedBrightness { get => _stackChanLedBrightness; set => Set(ref _stackChanLedBrightness, Math.Clamp(value, 0, 100)); }
        public int StackChanUpdateSeconds { get => _stackChanUpdateSeconds; set => Set(ref _stackChanUpdateSeconds, Math.Clamp(value, 2, 60)); }

        // Presence: the robot camera, analysed in memory on this PC's GPU. Off until the owner turns it on.
        private bool _stackChanPresenceEnabled;
        private bool _stackChanGuardVault = true;
        private bool _stackChanGuardBlur = true;
        private bool _stackChanLockWindowsWhenAway;
        private int _stackChanLockWindowsMinutes = 5;
        private int _stackChanBreakMinutes = 50;
        private bool _stackChanHeadInvertYaw;
        private bool _stackChanHeadInvertPitch;
        private bool _stackChanHeadDirectionChecked;

        public bool StackChanPresenceEnabled { get => _stackChanPresenceEnabled; set => Set(ref _stackChanPresenceEnabled, value); }
        public bool StackChanGuardVault { get => _stackChanGuardVault; set => Set(ref _stackChanGuardVault, value); }
        public bool StackChanGuardBlur { get => _stackChanGuardBlur; set => Set(ref _stackChanGuardBlur, value); }
        public bool StackChanLockWindowsWhenAway { get => _stackChanLockWindowsWhenAway; set => Set(ref _stackChanLockWindowsWhenAway, value); }
        public int StackChanLockWindowsMinutes { get => _stackChanLockWindowsMinutes; set => Set(ref _stackChanLockWindowsMinutes, Math.Clamp(value, 1, 60)); }
        public int StackChanBreakMinutes { get => _stackChanBreakMinutes; set => Set(ref _stackChanBreakMinutes, Math.Clamp(value, 15, 180)); }
        public bool StackChanHeadInvertYaw { get => _stackChanHeadInvertYaw; set => Set(ref _stackChanHeadInvertYaw, value); }
        public bool StackChanHeadInvertPitch { get => _stackChanHeadInvertPitch; set => Set(ref _stackChanHeadInvertPitch, value); }
        public bool StackChanHeadDirectionChecked { get => _stackChanHeadDirectionChecked; set => Set(ref _stackChanHeadDirectionChecked, value); }

        // ----- Turzx USB display -------------------------------------------------------------
        private bool _turzxEnabled;
        private bool _turzxAutoConnect = true;
        private string _turzxPortName = "";
        private string _turzxDeviceName = "";
        private string _turzxOrientation = "Landscape";
        private int _turzxBrightness = 85;
        private string _turzxViewMode = "Dashboard";

        public bool TurzxEnabled { get => _turzxEnabled; set => Set(ref _turzxEnabled, value); }
        public bool TurzxAutoConnect { get => _turzxAutoConnect; set => Set(ref _turzxAutoConnect, value); }
        public string TurzxPortName
        {
            get => _turzxPortName;
            set => Set(ref _turzxPortName, (value ?? "").Trim().ToUpperInvariant());
        }
        public string TurzxDeviceName
        {
            get => _turzxDeviceName;
            set => Set(ref _turzxDeviceName, (value ?? "").Trim());
        }
        public string TurzxOrientation
        {
            get => _turzxOrientation;
            set => Set(ref _turzxOrientation, Kil0bitSystemMonitor.Services.Turzx.TurzxDimensions.FormatOrientation(
                Kil0bitSystemMonitor.Services.Turzx.TurzxDimensions.ParseOrientation(value)));
        }
        public int TurzxBrightness
        {
            get => _turzxBrightness;
            set => Set(ref _turzxBrightness, Math.Clamp(value, 0, 100));
        }
        public string TurzxViewMode
        {
            get => _turzxViewMode;
            set => Set(ref _turzxViewMode, Kil0bitSystemMonitor.Services.Turzx.TurzxDimensions.FormatViewMode(
                Kil0bitSystemMonitor.Services.Turzx.TurzxDimensions.ParseViewMode(value)));
        }

        // ----- AI ---------------------------------------------------------------------------
        // Everything is off by default. No key or token is ever stored here: config.json is the
        // file people attach to bug reports, so secrets live in SecretStore (DPAPI) instead.

        private const string DefaultAiClaudeModel = "claude-haiku-4-5";
        private const string DefaultAiCompatibleBaseUrl = "http://localhost:11434/v1";

        private bool _aiAssistantEnabled;
        private string _aiProvider = Kil0bitSystemMonitor.Services.Ai.AiProviders.Claude;
        private string _aiClaudeModel = DefaultAiClaudeModel;
        private string _aiCompatibleBaseUrl = DefaultAiCompatibleBaseUrl;
        private string _aiCompatibleModel = "";
        private string _aiHotkey = "Ctrl+Alt+A";
        private int _aiDailyLimit = 100;
        private double _padPaneWidth = 360;
        private bool _padMarkdownSplitPreview;
        private double _padMarkdownPreviewRatio = 0.5;
        private double _askWidth = 640;
        private double _askHeight = 720;
        private bool _aiHistoryEnabled;
        private bool _aiNotesInAsk;
        private bool _aiNotesInMcp;
        private string _aiMcpMode = Kil0bitSystemMonitor.Services.Ai.AiMcpModes.Off;
        private int _aiMcpHttpPort = 47831;
        private int _aiContextWindow;
        private int _aiModelContext;
        private int _aiModelOutput;
        private string _aiModelLimitsOf = "";

        /// <summary>The Ask window, the Explain buttons and the AI hotkey.</summary>
        public bool AiAssistantEnabled { get => _aiAssistantEnabled; set { Set(ref _aiAssistantEnabled, value); } }

        /// <summary>
        /// <c>"Claude"</c> or <c>"OpenAiCompatible"</c> (see <c>AiProviders</c>). Anything else, such as a
        /// typo or a newer build's value, falls back to Claude rather than leaving no provider.
        /// </summary>
        public string AiProvider
        {
            get => _aiProvider;
            set
            {
                Set(ref _aiProvider,
                    string.Equals(value, Kil0bitSystemMonitor.Services.Ai.AiProviders.OpenAiCompatible, StringComparison.OrdinalIgnoreCase)
                        ? Kil0bitSystemMonitor.Services.Ai.AiProviders.OpenAiCompatible
                        : Kil0bitSystemMonitor.Services.Ai.AiProviders.Claude);
            }
        }

        /// <summary>The Claude model id; any typed name is accepted, a blank one means claude-haiku-4-5.</summary>
        public string AiClaudeModel
        {
            get => _aiClaudeModel;
            set { Set(ref _aiClaudeModel, string.IsNullOrWhiteSpace(value) ? DefaultAiClaudeModel : value.Trim()); }
        }

        /// <summary>Base URL of the OpenAI-compatible endpoint; blank means Ollama on this PC.</summary>
        public string AiCompatibleBaseUrl
        {
            get => _aiCompatibleBaseUrl;
            set { Set(ref _aiCompatibleBaseUrl, string.IsNullOrWhiteSpace(value) ? DefaultAiCompatibleBaseUrl : value.Trim()); }
        }

        /// <summary>The model name at the compatible endpoint. Empty until the user picks one.</summary>
        public string AiCompatibleModel { get => _aiCompatibleModel; set { Set(ref _aiCompatibleModel, value?.Trim() ?? ""); } }

        /// <summary>Global shortcut that opens Ask MicaStats, in <c>HotkeyParser</c> syntax. Empty turns it off.</summary>
        public string AiHotkey { get => _aiHotkey; set { Set(ref _aiHotkey, value ?? ""); } }

        /// <summary>Questions (Send or Explain) allowed per local day; keeps a runaway loop from spending money.</summary>
        public int AiDailyLimit { get => _aiDailyLimit; set { Set(ref _aiDailyLimit, Math.Clamp(value, 1, 10000)); } }

        /// <summary>Keep 7 days of per-minute history on disk for the assistant and MCP clients.</summary>
        public bool AiHistoryEnabled { get => _aiHistoryEnabled; set { Set(ref _aiHistoryEnabled, value); } }

        /// <summary>Ask MicaStats may search and read MicaPad notes (MicaPad AI spec 2, 1.1). Off by default.</summary>
        public bool AiNotesInAsk { get => _aiNotesInAsk; set { Set(ref _aiNotesInAsk, value); } }

        /// <summary>MCP clients may search and read MicaPad notes. Off by default; only matters while MCP is on.</summary>
        public bool AiNotesInMcp { get => _aiNotesInMcp; set { Set(ref _aiNotesInMcp, value); } }

        /// <summary>
        /// <c>"Off"</c>, <c>"Stdio"</c> or <c>"Http"</c> (see <c>AiMcpModes</c>). Anything else is Off,
        /// so a damaged setting never opens a server.
        /// </summary>
        public string AiMcpMode
        {
            get => _aiMcpMode;
            set
            {
                string mode = Kil0bitSystemMonitor.Services.Ai.AiMcpModes.Off;
                if (string.Equals(value, Kil0bitSystemMonitor.Services.Ai.AiMcpModes.Stdio, StringComparison.OrdinalIgnoreCase))
                    mode = Kil0bitSystemMonitor.Services.Ai.AiMcpModes.Stdio;
                else if (string.Equals(value, Kil0bitSystemMonitor.Services.Ai.AiMcpModes.Http, StringComparison.OrdinalIgnoreCase))
                    mode = Kil0bitSystemMonitor.Services.Ai.AiMcpModes.Http;
                Set(ref _aiMcpMode, mode);
            }
        }

        /// <summary>Loopback port of the local HTTP MCP server; kept out of the privileged range.</summary>
        public int AiMcpHttpPort { get => _aiMcpHttpPort; set { Set(ref _aiMcpHttpPort, Math.Clamp(value, 1024, 65535)); } }

        // ----- The model's limits (spec 2026-10-05) -----
        // The names start with "Ai" on purpose, like every AI setting. Setting the provider, a model or
        // the base URL does not clear the three learned values: whoever reads them ignores them while
        // AiModelLimitsOf differs from ModelCatalog.KeyOf of the current settings.

        private const int MinAiWindow = 1024;
        private const int MinAiOutput = 256;
        private const int MaxAiTokens = 2_000_000;
        private const int MaxAiLimitsOfChars = 600;

        /// <summary>
        /// The context window the user set, in tokens. 0 is Auto (what the provider reported); any
        /// other number is held within 1,024 and 2,000,000, and a negative one is Auto.
        /// </summary>
        public int AiContextWindow
        {
            get => _aiContextWindow;
            set { Set(ref _aiContextWindow, value <= 0 ? 0 : Math.Clamp(value, MinAiWindow, MaxAiTokens)); }
        }

        /// <summary>
        /// The window the provider last reported for the chosen model, in tokens; 0 when it reported
        /// none. Under 1,024 is none, over 2,000,000 is 2,000,000.
        /// </summary>
        public int AiModelContext
        {
            get => _aiModelContext;
            set { Set(ref _aiModelContext, value < MinAiWindow ? 0 : Math.Min(value, MaxAiTokens)); }
        }

        /// <summary>
        /// The largest output the provider last reported for the chosen model, in tokens; 0 when it
        /// reported none. Under 256 is none, over 2,000,000 is 2,000,000.
        /// </summary>
        public int AiModelOutput
        {
            get => _aiModelOutput;
            set { Set(ref _aiModelOutput, value < MinAiOutput ? 0 : Math.Min(value, MaxAiTokens)); }
        }

        /// <summary>
        /// What <see cref="AiModelContext"/> and <see cref="AiModelOutput"/> were learned for:
        /// <c>ModelCatalog.KeyOf</c> at that time (provider, address and model; never a key). Empty
        /// when nothing was learned. Trimmed, and at most 600 characters.
        /// </summary>
        public string AiModelLimitsOf
        {
            get => _aiModelLimitsOf;
            set
            {
                string text = value?.Trim() ?? "";
                if (text.Length > MaxAiLimitsOfChars)
                {
                    // Not through the middle of a surrogate pair: half of one is not text.
                    int keep = char.IsHighSurrogate(text[MaxAiLimitsOfChars - 1]) ? MaxAiLimitsOfChars - 1 : MaxAiLimitsOfChars;
                    text = text[..keep].Trim();
                }
                Set(ref _aiModelLimitsOf, text);
            }
        }

        /// <summary>
        /// The Ask MicaStats window's width, remembered from the last time it closed. Stored within
        /// 420 (the window's minimum) and 10000 (NaN is the default 640); the window fits it to the
        /// screen's work area when it opens.
        /// </summary>
        public double AskWidth
        {
            get => _askWidth;
            set { Set(ref _askWidth, double.IsNaN(value) ? 640 : Math.Clamp(value, 420, 10000)); }
        }

        /// <summary>The Ask MicaStats window's height; stored within 420 and 10000 (NaN is the default 720).</summary>
        public double AskHeight
        {
            get => _askHeight;
            set { Set(ref _askHeight, double.IsNaN(value) ? 720 : Math.Clamp(value, 420, 10000)); }
        }

        private string _askTheme = Kil0bitSystemMonitor.Services.Pad.PadThemes.Dark;

        /// <summary>
        /// The Ask MicaStats window's own theme, "Dark" or "Light"; any other value reads as Dark.
        /// Independent of <see cref="PadTheme"/>: neither follows the other.
        /// </summary>
        public string AskTheme
        {
            get => _askTheme;
            set { Set(ref _askTheme, Kil0bitSystemMonitor.Services.Pad.PadThemes.Normalize(value)); }
        }

        [System.Text.Json.Serialization.JsonIgnore]
        public System.Windows.Media.Color AccentColor { get => HexToColor(AccentColorHex); set => AccentColorHex = ColorToHex(value); }

        [System.Text.Json.Serialization.JsonIgnore]
        public System.Windows.Media.Color LabelColor { get => HexToColor(LabelColorHex); set => LabelColorHex = ColorToHex(value); }

        [System.Text.Json.Serialization.JsonIgnore]
        public System.Windows.Media.Color BackgroundColor { get => HexToColor(BackgroundColorHex); set => BackgroundColorHex = ColorToHex(value); }

        [System.Text.Json.Serialization.JsonIgnore]
        public System.Windows.Media.Color PodColor { get => HexToColor(PodColorHex); set => PodColorHex = ColorToHex(value); }

        private System.Windows.Media.Color HexToColor(string hex)
        {
            try
            {
                hex = hex.TrimStart('#');
                if (hex.Length == 8) // ARGB
                {
                    return System.Windows.Media.Color.FromArgb(
                        byte.Parse(hex.Substring(0, 2), System.Globalization.NumberStyles.HexNumber),
                        byte.Parse(hex.Substring(2, 2), System.Globalization.NumberStyles.HexNumber),
                        byte.Parse(hex.Substring(4, 2), System.Globalization.NumberStyles.HexNumber),
                        byte.Parse(hex.Substring(6, 2), System.Globalization.NumberStyles.HexNumber));
                }
                if (hex.Length == 6) // RGB
                {
                    return System.Windows.Media.Color.FromRgb(
                        byte.Parse(hex.Substring(0, 2), System.Globalization.NumberStyles.HexNumber),
                        byte.Parse(hex.Substring(2, 2), System.Globalization.NumberStyles.HexNumber),
                        byte.Parse(hex.Substring(4, 2), System.Globalization.NumberStyles.HexNumber));
                }
            }
            catch { }
            return Colors.White;
        }

        private string ColorToHex(System.Windows.Media.Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

        /// <summary>
        /// Assigns a backing field and notifies only when the value actually changed.
        /// Every notification triggers a full config file rewrite and an overlay repaint, so an
        /// unguarded setter turns an idempotent assignment into disk I/O plus a re-render.
        /// </summary>
        /// <returns>True if the value changed and a notification was raised.</returns>
        private bool Set<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(name);
            return true;
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
        }
    }
}
