using System;
using System.Windows;
using System.Runtime.InteropServices;

namespace Kil0bitSystemMonitor
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : System.Windows.Application
    {
        public App()
        {
            this.InitializeComponent();
            
            // Set a unique identity for the taskbar icon to bypass caching
            Kil0bitSystemMonitor.Helpers.Win32Helper.SetCurrentProcessExplicitAppUserModelID("Kil0bit.SystemMonitor.Main.v3");
        }

        private Window? m_dummyWindow;
        private OverlayWindow? m_overlay;
        internal static OverlayWindow? Overlay => (Current as App)?.m_overlay;
        private Kil0bitSystemMonitor.Services.TelemetryService? m_telemetry;
        private Kil0bitSystemMonitor.Services.ConfigService? m_config;
        private Kil0bitSystemMonitor.Services.MetricsHistory? m_history;
        private static System.Threading.Mutex? s_mutex;
        private Kil0bitSystemMonitor.Services.Capture.CaptureHotkeys? m_captureHotkeys;
        public static SettingsWindow? SettingsWindow { get; private set; }
        private Kil0bitSystemMonitor.ViewModels.MainViewModel? m_viewModel;
        private System.Windows.Threading.DispatcherTimer? m_padMaintenanceTimer;
        private static Kil0bitSystemMonitor.Services.Pad.NoteStore? s_padStore;

        /// <summary>MicaPad's workspace and search, once something asked for them; see <see cref="PadHost"/>.</summary>
        private static Kil0bitSystemMonitor.Pad.PadRuntime? s_padRuntime;
        private static Kil0bitSystemMonitor.Services.Pad.CredentialVault? s_padVault;
        private static Kil0bitSystemMonitor.Pad.VaultSession? s_vaultSession;

        /// <summary>
        /// Draws the diagrams of every MicaPad window and of AI answers (one hidden WebView2); made by
        /// <see cref="DiagramRendererOnFirstUse"/>, disposed at exit.
        /// </summary>
        private static Kil0bitSystemMonitor.Services.Pad.DiagramRenderer? s_diagrams;

        /// <summary>Set at exit: from then on no renderer is made, so a late answer cannot start one that nothing would dispose.</summary>
        private static bool s_diagramsClosed;
        private static Kil0bitSystemMonitor.Services.Pad.ImageSources? s_images;

        /// <summary>The config the search follows and its handler, removed at exit.</summary>
        private static Kil0bitSystemMonitor.Models.AppConfig? s_padSearchConfig;
        private static System.ComponentModel.PropertyChangedEventHandler? s_padSearchConfigChanged;
        private Kil0bitSystemMonitor.Models.AppConfig? m_uiLanguageConfig;
        private System.ComponentModel.PropertyChangedEventHandler? m_uiLanguageChanged;

        /// <summary>MicaPad's search; null until MicaPad first opens or a note tool first reads the notes.</summary>
        internal static Kil0bitSystemMonitor.Services.Pad.Search.NoteSearchService? PadSearch => s_padRuntime?.Search;

        // ---- diagnostics ----------------------------------------------------------------

        /// <summary>
        /// The one process sampler for the whole application, leased with Retain/Release.
        ///
        /// <para>
        /// Shared rather than owned per consumer because a sample is a single kernel snapshot
        /// carrying CPU, working set and disk I/O for every process at once. The stats panel
        /// and the slowdown recorder both want it, and a second instance would pay for the
        /// same syscall twice.
        /// </para>
        /// </summary>
        public static Kil0bitSystemMonitor.Services.ProcessSampler SharedProcessSampler { get; } = new();

        /// <summary>The runaway-search watchdog, or null before diagnostics have started.</summary>
        public static Kil0bitSystemMonitor.Services.Watchdog.OrphanWatchdog? Watchdog { get; private set; }

        /// <summary>The Windows handle leak watchdog, or null before diagnostics have started.</summary>
        public static Kil0bitSystemMonitor.Services.Watchdog.HandleLeakWatchdog? HandleWatchdog { get; private set; }

        /// <summary>The config service, for windows that are not handed one.</summary>
        public static Kil0bitSystemMonitor.Services.ConfigService? ConfigService { get; private set; }

        /// <summary>The rolling activity recorder, or null before startup completes.</summary>
        public static Kil0bitSystemMonitor.Services.Diagnostics.SlowdownRecorder? Recorder { get; private set; }

        /// <summary>Battery wear and live draw, or null on a machine without one.</summary>
        public static Kil0bitSystemMonitor.Services.Diagnostics.BatteryMonitor? Battery { get; private set; }

        private static Kil0bitSystemMonitor.Services.Diagnostics.AlertMonitor? s_alerts;

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        /// <summary>The id of the process that owns a window; 0 when the window is gone.</summary>
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        /// <summary>Lets another process take the foreground, which this one may do while it holds the right.</summary>
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AllowSetForegroundWindow(uint dwProcessId);

        private const uint WM_SHOW_SETTINGS = 0x0501; // Must match OverlayWindow.WM_SHOW_SETTINGS

        /// <summary>
        /// The image name for a pid, for the critical-process guard in the elevated path.
        ///
        /// <para>
        /// The guard is applied again here rather than trusted to have been applied by the
        /// caller: this instance received two integers from a command line and must not assume
        /// anything about who wrote them. An unreadable process yields an empty name, which
        /// cannot match the guard's list and so is never mistaken for a safe one.
        /// </para>
        ///
        /// <para>
        /// Using <see cref="System.Diagnostics.Process"/> here is fine and is not the
        /// per-row query the process list forbids: one process, once, in a short-lived
        /// instance with no UI to keep responsive.
        /// </para>
        /// </summary>
        private static string ResolveNameFor(int pid)
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                return p.ProcessName + ".exe";
            }
            catch
            {
                return "";
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            // The elevated one-shot, deliberately the very first thing that happens.
            //
            // This runs with administrator rights, so it does exactly one thing and leaves:
            // parse, verify identity, terminate, exit. No config, no update check, no window,
            // no tray icon — an elevated instance that initialises the application is an
            // elevated instance doing far more than the user consented to.
            //
            // It must also precede the single-instance mutex below: MicaStats is by definition
            // already running when it asks for this, so the mutex would exit before the kill.
            if (Kil0bitSystemMonitor.Services.KillArguments.TryParse(e.Args, out int killPid, out long killCreated))
            {
                var killResult = Kil0bitSystemMonitor.Services.ProcessControl.TryEndTask(
                    killPid, killCreated, ResolveNameFor(killPid), out _);

                // The exit code is how the unelevated parent learns what happened.
                System.Environment.Exit(
                    killResult == Kil0bitSystemMonitor.Services.EndTaskResult.Terminated ? 0 : 1);
                return;
            }

            // MicaStats.exe --mcp: Claude Desktop or Claude Code started the MCP stdio bridge.
            //
            // Like --kill it runs before base.OnStartup and the single-instance mutex: the bridge
            // is a second process by design (it reaches the running MicaStats over the tool pipe),
            // so it must not take the mutex, open a window, or start any monitoring. RunStdio
            // blocks until the client closes stdin, and nothing but MCP ever reaches stdout.
            if (Kil0bitSystemMonitor.Services.Ai.Mcp.McpArguments.TryParse(e.Args))
            {
                System.Environment.Exit(Kil0bitSystemMonitor.Services.Ai.Mcp.McpBridge.RunStdio());
                return;
            }

            // MicaStats.exe --baremetal-helper: elevated one-shot Windows block-level system image runner.
            // Runs before base.OnStartup and the single-instance mutex so the elevated helper initializes
            // no windows, tray icon, config, or network listeners — it invokes System32\wbadmin.exe and exits.
            if (Kil0bitSystemMonitor.Services.Backup.BareMetalHelperArguments.TryParse(e.Args, out var bareMetalReq) && bareMetalReq != null)
            {
                System.Environment.Exit(Kil0bitSystemMonitor.Services.Backup.BareMetalBackupService.RunElevatedHelper(bareMetalReq));
                return;
            }

            base.OnStartup(e);

            // Keep the single UI Dispatcher thread responsive to clicks, hovers, and repaints
            // even when all CPU cores are saturated by Normal-priority workloads. Background
            // workers (telemetry, search indexing, backups) remain at Normal or BelowNormal.
            try { System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.AboveNormal; }
            catch { }

            // Legacy code pages (cp874 on Thai Windows) for MicaPad, before anything reads a file.
            Kil0bitSystemMonitor.Services.Pad.TextFileCodec.EnsureCodePages();

            bool padRequested = Kil0bitSystemMonitor.Services.Pad.PadArguments.TryParse(e.Args, out string? padPath);
            if (padPath != null)
            {
                // Resolved against the launching process's current working directory, which is not the running instance's.
                try { padPath = System.IO.Path.GetFullPath(padPath); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.PathTooLongException) { padPath = null; }
            }

            // Robust single-instance check using Mutex
            bool createdNew;
            s_mutex = new System.Threading.Mutex(true, "Local\\MicaStats_SingleInstance_Mutex", out createdNew);
            
            if (!createdNew)
            {
                // Find the running instance's window to hand this launch to. It may still be starting
                // (it takes the mutex before its window exists), so wait for it for up to five seconds.
                IntPtr existingWnd = Kil0bitSystemMonitor.Services.Pad.PadIpc.FindWithRetry(
                    () => FindWindow("Kil0bitOverlayWndClass_Main", null), attempts: 20, interval: TimeSpan.FromMilliseconds(250));
                if (existingWnd != IntPtr.Zero)
                {
                    // This launch came from the user (Start menu, taskbar, Explorer), so Windows let it
                    // take the foreground; the running instance has no such right, and without this its
                    // Activate() would leave MicaPad or Settings behind the current window.
                    GetWindowThreadProcessId(existingWnd, out uint existingPid);
                    if (existingPid != 0) AllowSetForegroundWindow(existingPid);

                    // --pad (Start menu, Open with, a pinned MicaPad button) goes to the running instance's MicaPad.
                    if (padRequested)
                    {
                        if (!Kil0bitSystemMonitor.Services.Pad.PadIpc.SendOpen(existingWnd, padPath))
                            Kil0bitSystemMonitor.Services.DiagnosticsLog.Warn("pad",
                                "The running MicaStats did not take the request to open MicaPad" +
                                (padPath != null ? " with " + padPath : "") + "; it was lost");
                    }
                    else
                    {
                        SendMessage(existingWnd, WM_SHOW_SETTINGS, IntPtr.Zero, IntPtr.Zero);
                    }
                }
                else if (padRequested)
                {
                    Kil0bitSystemMonitor.Services.DiagnosticsLog.Warn("pad",
                        "MicaStats is running but its window did not appear within five seconds; the request to open MicaPad" +
                        (padPath != null ? " with " + padPath : "") + " was lost");
                }
                s_mutex.Dispose();
                System.Environment.Exit(0);
                return;
            }

            if (m_overlay != null) return;

            
            var config = new Kil0bitSystemMonitor.Services.ConfigService();
            m_config = config;
            ConfigService = config;

            // Apply the persisted UI language before constructing any window. The observable
            // provider also refreshes localized bindings in windows that are already open.
            Kil0bitSystemMonitor.Services.Localization.UiText.SetLanguage(config.Config.AppLanguage);
            m_uiLanguageConfig = config.Config;
            m_uiLanguageChanged = (_, changed) =>
            {
                if (changed.PropertyName == nameof(Kil0bitSystemMonitor.Models.AppConfig.AppLanguage))
                    Kil0bitSystemMonitor.Services.Localization.UiText.SetLanguage(config.Config.AppLanguage);
            };
            m_uiLanguageConfig.PropertyChanged += m_uiLanguageChanged;

            // Diagnostics file at %APPDATA%\MicaStats\logs — the investigation trail requested
            // alongside the hardware inspector. Startup identity plus any dispatcher crash.
            Kil0bitSystemMonitor.Services.DiagnosticsLog.Log("app",
                "MicaStats " + (typeof(App).Assembly.GetName().Version?.ToString(3) ?? "?") +
                " starting — " + Environment.OSVersion.VersionString);
            DispatcherUnhandledException += (s, ex) =>
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("app", "Unhandled dispatcher exception", ex.Exception);

            // Software drawing for every WPF window, before the first one exists. WPF's Direct3D 9
            // path was caught rebuilding a swap chain on every frame; each rebuild enumerates the
            // display devices under Windows' display lock, and at 60 frames a second that froze
            // Explorer and the taskbar. MicaStats' windows are light enough to draw on the CPU.
            if (!config.Config.UseGpuRendering)
                System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            Kil0bitSystemMonitor.Services.DiagnosticsLog.Log("app",
                "Drawing windows " + (config.Config.UseGpuRendering ? "with the GPU" : "in software"));

            m_dummyWindow = new Window();
            m_dummyWindow.Title = "MicaStats Host";
            m_dummyWindow.Width = 0;
            m_dummyWindow.Height = 0;
            m_dummyWindow.WindowStyle = WindowStyle.None;
            m_dummyWindow.ShowInTaskbar = false;
            m_dummyWindow.Opacity = 0;
            
            m_dummyWindow.Show();
            m_dummyWindow.Hide();

            IntPtr dummyHWnd = new System.Windows.Interop.WindowInteropHelper(m_dummyWindow).Handle;

            m_telemetry = new Kil0bitSystemMonitor.Services.TelemetryService(config);

            // Sits between telemetry and every renderer: it owns the single hop from the telemetry
            // timer thread to the UI thread, so nothing downstream needs synchronisation.
            m_history = new Kil0bitSystemMonitor.Services.MetricsHistory(m_telemetry, Dispatcher);

            var viewModel = new Kil0bitSystemMonitor.ViewModels.MainViewModel();
            viewModel.Config = config.Config;
            m_viewModel = viewModel;

            // WMI is slow enough that the settings window already backgrounds the equivalent query,
            // so resolve the panel's header details now rather than on the panel-open path.
            Kil0bitSystemMonitor.Services.SystemInfoProvider.BeginResolve();

            string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "icon.ico");
            if (!System.IO.File.Exists(iconPath)) iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "icon.png");
            
            Kil0bitSystemMonitor.Helpers.Win32Helper.SetAppIcon(dummyHWnd, iconPath);
            
            m_overlay = new OverlayWindow(viewModel, config, m_telemetry, m_history);

            // System-wide capture shortcuts. Re-applied whenever the user edits them, so a new
            // combination takes effect without a restart.
            m_captureHotkeys = new Kil0bitSystemMonitor.Services.Capture.CaptureHotkeys(
                Dispatcher, () => m_config?.Config, () => OpenPad(null), () => OpenAsk(null));
            m_captureHotkeys.Apply();
            config.Config.PropertyChanged += (s, e) =>
            {
                // The Ask MicaStats key registers only while the assistant is on, so the switch
                // re-applies too: turning the assistant off frees the combination.
                if (e.PropertyName != null &&
                    (e.PropertyName.StartsWith("CaptureHotkey", StringComparison.Ordinal) ||
                     e.PropertyName == nameof(Kil0bitSystemMonitor.Models.AppConfig.PadHotkey) ||
                     e.PropertyName == nameof(Kil0bitSystemMonitor.Models.AppConfig.AiHotkey) ||
                     e.PropertyName == nameof(Kil0bitSystemMonitor.Models.AppConfig.AiAssistantEnabled)))
                    Dispatcher.BeginInvoke(new Action(() => m_captureHotkeys?.Apply()));
            };

            // Automatic update check: throttled to once a day and delayed past startup, so it
            // never competes with launch. Nothing downloads or installs without the user asking.
            Kil0bitSystemMonitor.Services.Update.UpdateNotifier.UpdateFound += release =>
            {
                UpdateToastWindow.ShowFor(release,
                    onInstall: () =>
                    {
                        OpenSettings(viewModel, config);
                        SettingsWindow?.SelectSection("Updates");
                    },
                    onSkip: () =>
                    {
                        Kil0bitSystemMonitor.Services.Update.UpdateNotifier.Skip(config.Config, release.TagName);
                        config.SaveConfig();
                    });
            };
            Kil0bitSystemMonitor.Services.Update.UpdateNotifier.ScheduleStartupCheck(config.Config, Dispatcher);

            StartDiagnostics(config);
            StartStackChan(config);
            StartRemoteDisplay(config);
            StartTurzx(config);
            StartBackup(config);

            // The 7-day history now, and the assistant and the MCP servers as they are added (App.Ai.cs).
            StartAi(config, m_telemetry, m_history, Dispatcher);

            // Windows is shutting down or signing out: every MicaPad note reaches disk now, and
            // nothing is asked. Cancel is never set.
            SessionEnding += (s, ending) => FlushPad();

            string[] args = System.Environment.GetCommandLineArgs();
            bool isStartup = System.Linq.Enumerable.Contains(args, "--startup");
            if (padRequested)
            {
                OpenPad(padPath);
            }
            else if (!isStartup)
            {
                OpenSettings(viewModel, config);
            }

            // Once startup has settled: bring MicaPad back if it was open at shutdown, and start
            // the daily history maintenance.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                ReopenPadIfItWasOpen(config);
                SchedulePadMaintenance();
            }));
        }

        /// <summary>
        /// Brings up the diagnostics services: the rolling recorder, battery wear, and the
        /// threshold alerts. All three are cheap when switched off and none blocks startup.
        /// </summary>
        private void StartDiagnostics(Kil0bitSystemMonitor.Services.ConfigService config)
        {
            try
            {
                Battery = new Kil0bitSystemMonitor.Services.Diagnostics.BatteryMonitor();

                Recorder = new Kil0bitSystemMonitor.Services.Diagnostics.SlowdownRecorder(
                    SharedProcessSampler, () => m_history?.Latest);

                Recorder.Captured += (path, headline) =>
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        // A recording that nobody is told about helps nobody, but this must not
                        // interrupt: the same quiet corner card the updater uses.
                        var rule = new Kil0bitSystemMonitor.Services.Diagnostics.AlertRule(
                            "slowdown", "The machine just struggled",
                            Kil0bitSystemMonitor.Services.Diagnostics.AlertMetric.CpuUsage,
                            0, true, 0, true);
                        AlertToastWindow.ShowFor(
                            new Kil0bitSystemMonitor.Services.Diagnostics.AlertEvent(rule, 0, headline, DateTime.Now),
                            () => DiagnosticsWindow.ShowDiagnostics(0),
                            Kil0bitSystemMonitor.Ai.ExplainActions.ForSlowdownReport(path, DateTime.Now));
                    }));

                s_alerts = new Kil0bitSystemMonitor.Services.Diagnostics.AlertMonitor(m_history!, Battery);
                s_alerts.Raised += alert =>
                {
                    Action onOpen = alert.Rule.Metric == Kil0bitSystemMonitor.Services.Diagnostics.AlertMetric.HandleCount
                        ? () => TaskManagerWindow.ShowOrActivate(SharedProcessSampler, ViewModels.ProcessSortColumn.Handles)
                        : () => DiagnosticsWindow.ShowDiagnostics(3);
                    AlertToastWindow.ShowFor(alert, onOpen,
                        Kil0bitSystemMonitor.Ai.ExplainActions.ForAlert(alert));
                };

                // The watchdog reports; it never ends anything by itself. The click that does
                // is on the card. Found is raised on a timer thread, so the card is built on
                // the dispatcher — and only once ShowFor has returned are the findings marked
                // shown. If building the card throws, they stay unmarked and the next scan
                // offers them again rather than the user never hearing of them.
                Watchdog = new Kil0bitSystemMonitor.Services.Watchdog.OrphanWatchdog();
                Watchdog.Found += findings =>
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            ShowOrphanCard(findings);
                            Watchdog?.MarkShown(findings);
                        }
                        catch (Exception ex)
                        {
                            Kil0bitSystemMonitor.Services.DiagnosticsLog.Error(
                                "watchdog", "Showing the runaway search card failed", ex);
                        }
                    }));

                HandleWatchdog = new Kil0bitSystemMonitor.Services.Watchdog.HandleLeakWatchdog();
                HandleWatchdog.Detected += findings =>
                    Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() =>
                        {
                            try
                            {
                                var now = DateTime.Now;
                                foreach (var finding in findings)
                                {
                                    var rule = new Kil0bitSystemMonitor.Services.Diagnostics.AlertRule(
                                        "handle-leak",
                                        Kil0bitSystemMonitor.Services.Localization.UiText.Tr("Windows handle leak detected"),
                                        Kil0bitSystemMonitor.Services.Diagnostics.AlertMetric.HandleCount,
                                        finding.CriticalLimit,
                                        Above: true,
                                        SustainSeconds: 0,
                                        Enabled: true);
                                    var alert = new Kil0bitSystemMonitor.Services.Diagnostics.AlertEvent(
                                        rule,
                                        finding.Handles,
                                        finding.FormatSummary(),
                                        now);
                                    if (s_alerts != null) s_alerts.RaiseExternal(alert);
                                    else AlertToastWindow.ShowFor(
                                        alert,
                                        () => TaskManagerWindow.ShowOrActivate(SharedProcessSampler, ViewModels.ProcessSortColumn.Handles),
                                        Kil0bitSystemMonitor.Ai.ExplainActions.ForAlert(alert));
                                }
                            }
                            catch (Exception ex)
                            {
                                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error(
                                    "handle-leak", "Showing handle leak warning failed", ex);
                            }
                        }));

                ApplyDiagnosticsSettings();

                // Battery wear needs a powercfg spawn, so it is resolved in the background
                // rather than on the startup path. Nothing waits on it.
                if (Kil0bitSystemMonitor.Services.Diagnostics.BatteryMonitor.HasBattery())
                    _ = Battery.GetHealthAsync();

                config.Config.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == null) return;
                    if (e.PropertyName.StartsWith("Slowdown", StringComparison.Ordinal) ||
                        e.PropertyName.StartsWith("Alert", StringComparison.Ordinal) ||
                        e.PropertyName.StartsWith("Orphan", StringComparison.Ordinal) ||
                        e.PropertyName.StartsWith("HandleLeak", StringComparison.Ordinal) ||
                        e.PropertyName == nameof(Kil0bitSystemMonitor.Models.AppConfig.WatchOrphanedSearches) ||
                        e.PropertyName == nameof(Kil0bitSystemMonitor.Models.AppConfig.WatchHandleLeaks))
                    {
                        Dispatcher.BeginInvoke(new Action(ApplyDiagnosticsSettings));
                    }
                };
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("diagnostics", "Startup failed", ex);
            }
        }

        /// <summary>
        /// Puts up the runaway search card, wiring its End them button to the watchdog. Must be
        /// called on the dispatcher; throws if the card cannot be built, which the caller relies
        /// on to leave the findings unmarked.
        /// </summary>
        private void ShowOrphanCard(
            System.Collections.Generic.IReadOnlyList<Kil0bitSystemMonitor.Services.Watchdog.OrphanFinding> findings)
        {
            OrphanToastWindow.ShowFor(findings, toEnd =>
            {
                // Ending sleeps and re-reads the process list twice per finding, up to about
                // nine seconds each. On the dispatcher that would freeze the window while the
                // user waits to hear whether their click worked, so it runs off it. The outcome
                // goes to the log; the card has already closed itself by then.
                var watchdog = Watchdog;
                if (watchdog == null) return;

                System.Threading.Tasks.Task.Run(() =>
                {
                    // The whole body, not just EndAll's own per-finding try/catch: IsUnkillable
                    // runs before that guard starts and the log call runs after it ends, and this
                    // task is never awaited, so anything escaping here becomes an unobserved
                    // exception — silent on .NET 8, and the user who clicked would get no log
                    // line and no explanation at all.
                    try
                    {
                        string outcome = watchdog.EndAll(toEnd);
                        Kil0bitSystemMonitor.Services.DiagnosticsLog.Log("watchdog", outcome);
                    }
                    catch (Exception ex)
                    {
                        Kil0bitSystemMonitor.Services.DiagnosticsLog.Error(
                            "watchdog", "Ending the flagged processes failed", ex);
                    }
                });
            });
        }

        /// <summary>
        /// Pushes the current settings into the recorder and the alert monitor. Safe to call
        /// repeatedly; every start and stop is idempotent.
        /// </summary>
        public static void ApplyDiagnosticsSettings()
        {
            var config = ConfigService?.Config;
            if (config == null) return;

            try
            {
                if (Recorder != null)
                {
                    Recorder.WindowSeconds = config.SlowdownWindowSeconds;
                    Recorder.AutoCapture = config.SlowdownAutoCapture;
                    Recorder.SetThresholds(new Kil0bitSystemMonitor.Services.Diagnostics.SlowdownThresholds(
                        CpuPercent: config.SlowdownCpuPercent,
                        DiskBytesPerSec: (long)config.SlowdownDiskMbPerSec * 1024 * 1024,
                        MemoryPercent: config.SlowdownMemoryPercent,
                        SustainSeconds: config.SlowdownSustainSeconds));

                    if (config.SlowdownRecording) Recorder.Start();
                    else Recorder.Stop();
                }

                if (s_alerts != null)
                {
                    s_alerts.SetRules(
                        Kil0bitSystemMonitor.Services.Diagnostics.AlertRuleSettings.Parse(config.AlertRules));

                    if (config.AlertsEnabled) s_alerts.Start();
                    else { s_alerts.Stop(); AlertToastWindow.CloseAll(); }
                }

                if (Watchdog != null)
                {
                    Watchdog.Options =
                        Kil0bitSystemMonitor.Services.Watchdog.OrphanScanOptions.FromConfig(config);

                    Watchdog.Enabled = config.WatchOrphanedSearches;
                    if (!config.WatchOrphanedSearches) OrphanToastWindow.CloseAll();
                }

                if (HandleWatchdog != null)
                {
                    HandleWatchdog.Options =
                        Kil0bitSystemMonitor.Services.Watchdog.HandleLeakOptions.FromConfig(config);

                    HandleWatchdog.Enabled = config.WatchHandleLeaks;
                }
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("diagnostics", "Applying settings failed", ex);
            }
        }

        /// <summary>
        /// Saves the rolling window right now — the overlay's "Record Slowdown Now" entry.
        /// Reached the moment after a stall, while the window still holds what happened.
        /// </summary>
        public static void RecordSlowdownNow()
        {
            var recorder = Recorder;
            if (recorder == null || !recorder.IsRunning)
            {
                DiagnosticsWindow.ShowDiagnostics(0);
                return;
            }

            string? path = recorder.Capture(
                Kil0bitSystemMonitor.Services.Diagnostics.SlowdownCause.Manual);

            // Either way the user sees the outcome: the report, or the reason there is none.
            DiagnosticsWindow.ShowDiagnostics(0);
            if (path == null)
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Warn("slowdown", "Nothing sampled yet to record");
        }

        /// <summary>The open detail panel, or null when it is closed.</summary>
        public static StatsPanelWindow? StatsPanel { get; private set; }

        /// <summary>
        /// How long after a dismissal a re-open request is ignored. Clicking the overlay activates
        /// it, which deactivates the panel and closes it; without this guard the same click would
        /// immediately reopen the panel and tapping to close would appear to do nothing.
        /// </summary>
        private static readonly TimeSpan ReopenGuard = TimeSpan.FromMilliseconds(250);

        /// <summary>Opens the detail panel, or closes it if already open.</summary>
        public static void TogglePanel(Kil0bitSystemMonitor.ViewModels.MainViewModel viewModel,
                                       Kil0bitSystemMonitor.Services.ConfigService config,
                                       OverlayWindow overlay)
        {
            if (StatsPanel != null)
            {
                // A hover dropdown is promoted to the full pinned panel rather than dismissed:
                // the click means the user reached for more, not less.
                if (StatsPanel.IsHoverMode) StatsPanel.PromoteToPinned();
                else StatsPanel.DismissNow();
                return;
            }

            if (DateTime.UtcNow - StatsPanelWindow.LastClosedUtc < ReopenGuard) return;

            var history = (Current as App)?.m_history;
            if (history == null) return;

            var panel = new StatsPanelWindow(history, config.Config, overlay.Handle, overlay.GetScreenRect);
            StatsPanel = panel;
            panel.Closed += (s, e) => { if (ReferenceEquals(StatsPanel, panel)) StatsPanel = null; };
            panel.Show();
            panel.Activate();
        }

        /// <summary>Closes the detail panel if it is open. Safe to call from any overlay state change.</summary>
        public static void ClosePanelIfOpen() => StatsPanel?.DismissNow();

        // ---- per-module hover dropdowns -------------------------------------------------

        private static Kil0bitSystemMonitor.Helpers.Win32Helper.RECT _hoverAnchor;
        private static System.Windows.Threading.DispatcherTimer? _hoverCloseTimer;
        private static bool _pointerInsidePanel;

        /// <summary>
        /// Opens (or retargets) the hover dropdown for one taskbar module. Never steals
        /// focus; a click inside pins it. A pinned or click-opened panel always wins.
        /// </summary>
        public static void ShowHoverPanel(Kil0bitSystemMonitor.Models.PanelSection section,
                                          Kil0bitSystemMonitor.Helpers.Win32Helper.RECT anchor,
                                          Kil0bitSystemMonitor.Services.ConfigService config,
                                          OverlayWindow overlay)
        {
            _hoverCloseTimer?.Stop();
            _hoverAnchor = anchor;

            if (StatsPanel != null)
            {
                if (!StatsPanel.IsHoverMode) return;
                StatsPanel.SetFilter(section);
                StatsPanel.RefreshPosition();
                return;
            }

            var history = (Current as App)?.m_history;
            if (history == null) return;

            var panel = new StatsPanelWindow(history, config.Config, overlay.Handle,
                                             () => _hoverAnchor, hoverMode: true);
            panel.SetFilter(section);
            StatsPanel = panel;
            panel.Closed += (s, e) => { if (ReferenceEquals(StatsPanel, panel)) StatsPanel = null; };
            panel.MouseEnter += (s, e) => { _pointerInsidePanel = true; _hoverCloseTimer?.Stop(); };
            panel.MouseLeave += (s, e) => { _pointerInsidePanel = false; if (panel.IsHoverMode) StartHoverClose(); };
            panel.Show();
        }

        /// <summary>The pointer left the overlay; close the hover dropdown unless it moved into the panel.</summary>
        public static void OverlayHoverLost()
        {
            if (StatsPanel is { IsHoverMode: true }) StartHoverClose();
        }

        private static void StartHoverClose()
        {
            if (_hoverCloseTimer == null)
            {
                _hoverCloseTimer = new System.Windows.Threading.DispatcherTimer
                {
                    // Long enough to cross the anchor gap into the panel, short enough that a
                    // dropdown never lingers after the pointer has moved on.
                    Interval = TimeSpan.FromMilliseconds(420)
                };
                _hoverCloseTimer.Tick += (s, e) =>
                {
                    _hoverCloseTimer!.Stop();
                    if (StatsPanel is { IsHoverMode: true } && !_pointerInsidePanel) StatsPanel.DismissNow();
                };
            }
            _hoverCloseTimer.Stop();
            _hoverCloseTimer.Start();
        }

        // ---- MicaPad ----------------------------------------------------------------------

        /// <summary>
        /// MicaPad's credential vault (<c>vault.bin</c> beside the notes), one for the process: every
        /// MicaPad window and Settings share it and its unlock. Created on first use; loaded by
        /// whoever needs it (<see cref="Kil0bitSystemMonitor.Services.Pad.CredentialVault.EnsureLoaded"/>).
        /// </summary>
        internal static Kil0bitSystemMonitor.Services.Pad.CredentialVault PadVault
        {
            get
            {
                if (s_padVault != null) return s_padVault;
                s_padVault = new Kil0bitSystemMonitor.Services.Pad.CredentialVault(
                    System.IO.Path.Combine(Kil0bitSystemMonitor.Services.Pad.NoteStore.DefaultRoot, Kil0bitSystemMonitor.Services.Pad.CredentialVault.FileName),
                    () => DateTime.UtcNow);
                var dispatcher = Current.Dispatcher;
                s_vaultSession = new Kil0bitSystemMonitor.Pad.VaultSession(s_padVault, () => DateTime.UtcNow, action => dispatcher.BeginInvoke(action));
                s_vaultSession.Start();
                return s_padVault;
            }
        }

        /// <summary>The MicaPad store, created on first use so a user who never opens MicaPad gets no folder.</summary>
        private static Kil0bitSystemMonitor.Services.Pad.NoteStore PadStore =>
            s_padStore ??= new Kil0bitSystemMonitor.Services.Pad.NoteStore(Kil0bitSystemMonitor.Services.Pad.NoteStore.DefaultRoot);

        /// <summary>
        /// MicaPad's workspace and its search: one for the app, built by whichever needs them
        /// first, the first MicaPad window (<see cref="OpenPad"/>) or the first note tool call
        /// (App.Ai.cs), which needs no window. This is the only place a workspace is made, so both
        /// get the same one with the same options. Making the host builds nothing and touches no
        /// disk. UI thread.
        /// </summary>
        internal static Kil0bitSystemMonitor.Pad.PadRuntime PadHost
        {
            get
            {
                if (s_padRuntime != null) return s_padRuntime;
                var dispatcher = Current.Dispatcher;
                s_padRuntime = new Kil0bitSystemMonitor.Pad.PadRuntime(
                    Kil0bitSystemMonitor.Services.Pad.NoteStore.DefaultRoot,
                    () => PadStore,
                    store => new Kil0bitSystemMonitor.Services.Pad.PadWorkspace(store,
                        new Kil0bitSystemMonitor.Services.Pad.PadWorkspaceOptions
                        {
                            Post = action => dispatcher.BeginInvoke(action),
                            Vault = PadVault,
                        }),
                    store => new Kil0bitSystemMonitor.Services.Pad.Search.NoteSearchService(store,
                        () => Kil0bitSystemMonitor.Services.Pad.Search.PadSearchSettings.From(ConfigService!.Config, AiSecrets.Get)),
                    OnPadSearchStarted,
                    message => Kil0bitSystemMonitor.Services.DiagnosticsLog.Warn("search", message));
                return s_padRuntime;
            }
        }

        /// <summary>The host if anything asked for it yet; for readers on other threads, which must not make it.</summary>
        internal static Kil0bitSystemMonitor.Pad.PadRuntime? PadHostIfStarted => s_padRuntime;

        /// <summary>
        /// The diagram renderer, made the first time something needs it: a MicaPad window
        /// (<see cref="OpenPad"/>) or a Mermaid block in an AI answer
        /// (<see cref="Kil0bitSystemMonitor.Ai.ChatDiagrams"/>), so Ask MicaStats can draw before
        /// MicaPad was ever opened. This is the only place it is made, so both get the same one.
        /// Making it starts nothing: its hidden browser page is created by the first draw. Null
        /// before the config exists. Once exit began none is made: this gives the disposed one,
        /// which draws nothing, or null. UI thread.
        /// </summary>
        internal static Kil0bitSystemMonitor.Services.Pad.DiagramRenderer? DiagramRendererOnFirstUse()
        {
            if (s_diagrams != null || s_diagramsClosed) return s_diagrams;
            var config = ConfigService?.Config;
            if (config == null) return null;

            s_diagrams = new Kil0bitSystemMonitor.Services.Pad.DiagramRenderer(
                () => Kil0bitSystemMonitor.Pad.DiagramPage.CreateAsync(
                    Kil0bitSystemMonitor.Pad.DiagramPage.DefaultUserDataFolder,
                    Kil0bitSystemMonitor.Pad.DiagramPage.ScriptsFolder),
                warn: message => Kil0bitSystemMonitor.Services.DiagnosticsLog.Warn("pad", message),
                kroki: new Kil0bitSystemMonitor.Services.Pad.KrokiClient(),
                krokiServerNow: () => config.PadKroki ? config.PadKrokiServer : null);   // what the windows send (MicaPadWindow.ConfigureDiagrams)
            Kil0bitSystemMonitor.Pad.MicaPadWindow.DiagramRenderer = s_diagrams;
            return s_diagrams;
        }

        /// <summary>
        /// Shows MicaPad, creating its workspace on first use, and opens <paramref name="path"/> in a
        /// tab when given. From the overlay menu, the hotkey, <c>--pad</c> and the settings page.
        /// A file already open in a MicaPad window brings that window forward; anything else goes to
        /// the most recently active window.
        /// </summary>
        public static void OpenPad(string? path)
        {
            var config = ConfigService?.Config;
            if (config == null) return;

            try
            {
                // The workspace (restored) and the search: the same ones a note tool may have started already.
                var workspace = PadHost.EnsureStarted();

                // The same renderer an AI answer may have made already.
                DiagramRendererOnFirstUse();

                if (s_images == null)
                {
                    s_images = new Kil0bitSystemMonitor.Services.Pad.ImageSources();
                    Kil0bitSystemMonitor.Pad.MicaPadWindow.ImageLoader = s_images;   // image previews (MicaPadWindow.ConfigureDiagrams)
                }

                Kil0bitSystemMonitor.Pad.MicaPadWindow.Open(workspace, config, () => ShowSettingsSection("MicaPad"), path);
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Opening MicaPad failed", ex);
            }
        }

        /// <summary>Opens MicaPad and populates a new scratch note tab with <paramref name="text"/>.</summary>
        public static void OpenPadWithText(string text)
        {
            OpenPad(null);
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { Kil0bitSystemMonitor.Pad.MicaPadWindow.Current?.NewTabWithText(text); }
                catch (Exception ex) { Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Populating new MicaPad tab failed", ex); }
            }
        }

        /// <summary>
        /// MicaPad's search (search spec 3.5) has started with the workspace
        /// (<see cref="Kil0bitSystemMonitor.Pad.PadRuntime"/> builds the service and its feeder, and
        /// logs a failure by its type; the next start tries again). What the app hangs on it: the
        /// config handler that passes Settings → Search changes on, and the two the windows use.
        /// </summary>
        private static void OnPadSearchStarted(Kil0bitSystemMonitor.Services.Pad.Search.NoteSearchService service,
                                               Kil0bitSystemMonitor.Pad.SearchFeeder feeder)
        {
            var config = ConfigService!.Config;
            var indexer = service.Indexer;
            System.ComponentModel.PropertyChangedEventHandler changed = (_, e) =>
            {
                if (Kil0bitSystemMonitor.Services.Pad.Search.PadSearchSettings.IsSearchProperty(e.PropertyName))
                    indexer.SettingsChanged();
            };
            config.PropertyChanged += changed;

            s_padSearchConfig = config;
            s_padSearchConfigChanged = changed;
            Kil0bitSystemMonitor.Pad.MicaPadWindow.SearchService = service;   // the Search notes pane (Ctrl+Shift+F)
            Kil0bitSystemMonitor.Pad.MicaPadWindow.SearchFeeder = feeder;     // reconciled each time the pane opens
        }

        /// <summary>Opens MicaPad and shows its Change PIN card (Settings, Credentials).</summary>
        internal static void OpenPadVault()
        {
            try
            {
                OpenPad(null);
                Kil0bitSystemMonitor.Pad.MicaPadWindow.Current?.ShowChangePin();
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Opening the Change PIN card failed", ex);
            }
        }

        /// <summary>Opens Settings on one section.</summary>
        public static void ShowSettingsSection(string section)
        {
            if (Current is not App app || app.m_viewModel == null || app.m_config == null) return;
            OpenSettings(app.m_viewModel, app.m_config);
            SettingsWindow?.SelectSection(section);
        }

        /// <summary>
        /// Everything MicaPad holds goes to disk, then the stored credentials a closed window could
        /// not yet scrub from older versions are scrubbed (best effort; ids only in the log). Never
        /// shows UI and never cancels anything.
        /// </summary>
        private static void FlushPad()
        {
            try
            {
                Kil0bitSystemMonitor.Pad.MicaPadWindow.PrepareAllForExit();
                var workspace = s_padRuntime?.Workspace;
                workspace?.FlushAll(TimeSpan.FromSeconds(2));
                workspace?.RunPendingScrubs();
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Flushing MicaPad failed", ex);
            }
        }

        private static void ReopenPadIfItWasOpen(Kil0bitSystemMonitor.Services.ConfigService config)
        {
            try
            {
                if (!config.Config.PadReopenAtLogin || Kil0bitSystemMonitor.Pad.MicaPadWindow.Current != null) return;

                string session = System.IO.Path.Combine(Kil0bitSystemMonitor.Services.Pad.NoteStore.DefaultRoot, "session.json");
                if (!System.IO.File.Exists(session)) return;
                if (Kil0bitSystemMonitor.Services.Pad.SessionWindows.AnyOpen(PadStore.LoadSession())) OpenPad(null);
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Reopening MicaPad failed", ex);
            }
        }

        private void SchedulePadMaintenance()
        {
            RunPadMaintenance();
            m_padMaintenanceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(24) };
            m_padMaintenanceTimer.Tick += (s, e) => RunPadMaintenance();
            m_padMaintenanceTimer.Start();
        }

        /// <summary>Encrypts files an earlier version left plain, prunes history and purges long-closed notes, off the UI thread.</summary>
        private static void RunPadMaintenance()
        {
            // The whole body is guarded: the NoteStore constructor creates a folder, and an exception
            // escaping an idle callback or timer tick would crash the app at every launch.
            try
            {
                if (!System.IO.Directory.Exists(Kil0bitSystemMonitor.Services.Pad.NoteStore.DefaultRoot)) return;

                int days = ConfigService?.Config.PadHistoryDays ?? 90;
                var store = PadStore;
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        int encrypted = store.EncryptPlainFiles();
                        if (encrypted > 0)
                            Kil0bitSystemMonitor.Services.DiagnosticsLog.Log("pad", "Encrypted " + encrypted + " MicaPad files written by an earlier version");
                        store.PruneAll(DateTime.UtcNow, days, Kil0bitSystemMonitor.Services.Pad.RecycleBin.Instance);
                    }
                    catch (Exception ex)
                    {
                        Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "MicaPad maintenance failed", ex);
                    }
                });
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "MicaPad maintenance failed", ex);
            }
        }

        public static void OpenSettings(Kil0bitSystemMonitor.ViewModels.MainViewModel viewModel, Kil0bitSystemMonitor.Services.ConfigService config)
        {
            if (SettingsWindow != null)
            {
                SettingsWindow.Activate();
                if (SettingsWindow.WindowState == WindowState.Minimized)
                    SettingsWindow.WindowState = WindowState.Normal;
                return;
            }

            SettingsWindow = new SettingsWindow(viewModel, config);
            SettingsWindow.Closed += (s, e) => { SettingsWindow = null; };
            SettingsWindow.Show();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            StopMeetingBeforeExit();
            try
            {
                // First of all: no note tool starts or reads anything from here on, and the two ways
                // in from outside (the tool pipe and local HTTP) stop before the feeder, the search
                // and the workspace they read are disposed below.
                BeginPadExit();
                StopMcpServers();
                // WPF has already closed MicaPad by now, so the window-state recording relies on Quit or
                // SessionEnding having called PrepareForExit first. This flush is the writer-thread drain.
                FlushPad();
                s_diagramsClosed = true;
                s_diagrams?.Dispose();
                s_images?.Dispose();
                s_vaultSession?.Dispose();
                s_padVault?.Lock();
                Kil0bitSystemMonitor.Pad.SecretClipboard.ClearIfStillOurs();
                m_padMaintenanceTimer?.Stop();
                if (s_padSearchConfig != null && s_padSearchConfigChanged != null)
                    s_padSearchConfig.PropertyChanged -= s_padSearchConfigChanged;
                if (m_uiLanguageConfig != null && m_uiLanguageChanged != null)
                    m_uiLanguageConfig.PropertyChanged -= m_uiLanguageChanged;
                s_padRuntime?.Dispose();   // the feeder, the search, then the workspace
                m_captureHotkeys?.Dispose();
                // Before anything the AI tools read, and before the shared sampler: the history
                // recorder may hold a sampler lease for its once-a-minute top process.
                StopAi();
                StopStackChan();
                StopRemoteDisplay();
                StopTurzx();
                StopBackup();
                // The watchdog owns nothing else here — its scans are a static kernel snapshot,
                // not a lease on m_history or SharedProcessSampler — so stopping it first just
                // silences its timer earliest; it does not have to precede anything below it.
                Watchdog?.Dispose();
                HandleWatchdog?.Dispose();
                // Before the history: the alert monitor is subscribed to it, and the recorder
                // holds a lease on the shared sampler.
                s_alerts?.Dispose();
                Recorder?.Dispose();
                Battery?.Dispose();
                SharedProcessSampler.Dispose();
                m_overlay?.Dispose();
                m_history?.Dispose();
                m_telemetry?.Dispose();
                // Flushes any config change still inside the save debounce window.
                m_config?.Dispose();
                m_dummyWindow?.Close();
                s_mutex?.ReleaseMutex();
                s_mutex?.Dispose();
            }
            catch { }
            base.OnExit(e);
        }

        /// <summary>Records whether MicaPad is showing before shutdown closes it, then shuts the application down.</summary>
        public static void Quit()
        {
            _ = CompleteQuitAsync();

            static async System.Threading.Tasks.Task CompleteQuitAsync()
            {
                if (s_meetingWindow is { } meeting && !await meeting.SaveBeforeExitAsync()) return;
                // A failed meeting save keeps the app usable; only commit the exit after it succeeds.
                BeginPadExit();
                try { await StopMeetingAsync(); }
                catch { /* An audio teardown failure must not prevent application exit. */ }
                // Record whether MicaPad is showing before shutdown closes it, so it reopens at next login.
                try { Kil0bitSystemMonitor.Pad.MicaPadWindow.PrepareAllForExit(); }
                finally { Current.Shutdown(); }
            }
        }

        /// <summary>
        /// From here on no note tool starts or reads MicaPad's notes
        /// (<see cref="Kil0bitSystemMonitor.Pad.PadRuntime.BeginExit"/>). The host is made if nothing
        /// asked for it yet, which builds nothing, so that there is one to say no. Never throws:
        /// it is the first step of exit, and the rest of the teardown must still run.
        /// </summary>
        private static void BeginPadExit()
        {
            try
            {
                PadHost.BeginExit();
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Closing MicaPad's notes to the note tools failed", ex);
            }
        }
    }
}
