using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Kil0bitSystemMonitor.ViewModels;
using Kil0bitSystemMonitor.Services;
using Kil0bitSystemMonitor.Helpers;
using Kil0bitSystemMonitor.Services.Localization;

namespace Kil0bitSystemMonitor
{
    public partial class ContextMenuWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private readonly ConfigService _config;

        public ContextMenuWindow(MainViewModel viewModel, ConfigService config)
        {
            InitializeComponent();
            _viewModel = viewModel;
            _config = config;
            
            this.Loaded += (s, e) => 
            {
                var hWnd = new WindowInteropHelper(this).Handle;
                int exStyle = Win32Helper.GetWindowLong(hWnd, Win32Helper.GWL_EXSTYLE);
                Win32Helper.SetWindowLongPtr(hWnd, Win32Helper.GWL_EXSTYLE, (IntPtr)(exStyle | 0x00000080)); // WS_EX_TOOLWINDOW
            };
        }

        private static TextBlock MenuGlyph(string glyph) => new DecorativeIcon
        {
            Text = glyph,
            FontFamily = new System.Windows.Media.FontFamily(UiGlyphs.FontStack),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
        };

        private static MenuItem CreateItem(string header, string glyph, Action onClick, string? gesture = null)
        {
            var item = new MenuItem
            {
                Header = header,
                Icon = MenuGlyph(glyph),
            };
            if (!string.IsNullOrEmpty(gesture)) item.InputGestureText = gesture;
            item.Click += (_, _) => onClick();
            return item;
        }

        public void ShowContextMenu(int screenX, int screenY)
        {
            this.Left = screenX;
            this.Top = screenY;
            this.Show();

            var menu = new ContextMenu();
            ModernWpf.ThemeManager.SetRequestedTheme(menu, ModernWpf.ElementTheme.Dark);

            var statsItem = CreateItem(UiText.Tr("Show Stats Panel"), UiGlyphs.Activity, () =>
            {
                if (App.Overlay is { } overlay) App.TogglePanel(_viewModel, _config, overlay);
                else DiagnosticsWindow.ShowDiagnostics();
                this.Close();
            });

            var hardwareItem = CreateItem(UiText.Tr("Hardware…"), UiGlyphs.Cpu, () =>
            {
                HardwareInfoWindow.ShowHardware();
                this.Close();
            });

            var diagnosticsItem = CreateItem(UiText.Tr("Diagnostics…"), UiGlyphs.Stopwatch, () =>
            {
                DiagnosticsWindow.ShowDiagnostics();
                this.Close();
            });

            var timeMachineItem = CreateItem(UiText.Tr("Time Machine…"), "\uE81C", () =>
            {
                App.OpenBackupTimeline();
                this.Close();
            });

            var settingsItem = CreateItem(UiText.Tr("Settings"), UiGlyphs.System, () =>
            {
                App.OpenSettings(_viewModel, _config);
                this.Close();
            });

            var processesItem = CreateItem(UiText.Tr("Processes"), UiGlyphs.Processes, () =>
            {
                TaskManagerWindow.ShowOrActivate(App.SharedProcessSampler);
                this.Close();
            });

            string? padGesture = Services.Capture.HotkeyParser.TryParse(_config.Config.PadHotkey, out var padMods, out uint padVk)
                ? Services.Capture.HotkeyParser.Describe(padMods, padVk)
                : null;
            var padItem = CreateItem("MicaPad", "\uE70B", () =>
            {
                App.OpenPad(null);
                this.Close();
            }, padGesture);

            var meetingItem = CreateItem(UiText.Tr("Meeting Assistant…"), "\uE720", () =>
            {
                App.OpenMeeting();
                this.Close();
            });

            var captureRegionItem = CreateItem(UiText.Tr("Capture Region"), "\uE722", () =>
            {
                this.Close();
                Services.Capture.CaptureService.Start(Services.Capture.CaptureMode.Region, _config.Config, Dispatcher, fromMenu: true);
            }, "Ctrl+Shift+1");

            var extractOcrItem = CreateItem(UiText.Tr("Extract Text (OCR)"), "\uE8D2", () =>
            {
                this.Close();
                Services.Capture.CaptureService.Start(Services.Capture.CaptureMode.Ocr, _config.Config, Dispatcher, fromMenu: true);
            }, "Ctrl+Shift+5");

            var taskMgrItem = CreateItem(UiText.Tr("Task Manager"), UiGlyphs.Machine, () =>
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("taskmgr") { UseShellExecute = true });
                this.Close();
            });

            var aboutItem = CreateItem(UiText.Tr("About"), UiGlyphs.Info, () =>
            {
                App.ShowSettingsSection("About");
                this.Close();
            });

            var exitItem = CreateItem(UiText.Tr("Exit"), UiGlyphs.Boot, App.Quit);

            menu.Items.Add(statsItem);
            menu.Items.Add(hardwareItem);
            menu.Items.Add(diagnosticsItem);
            menu.Items.Add(timeMachineItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(settingsItem);
            menu.Items.Add(processesItem);
            menu.Items.Add(padItem);
            if (_config.Config.AiAssistantEnabled)
            {
                string? aiGesture = Services.Capture.HotkeyParser.TryParse(_config.Config.AiHotkey, out var aiMods, out uint aiVk)
                    ? Services.Capture.HotkeyParser.Describe(aiMods, aiVk)
                    : null;
                menu.Items.Add(CreateItem(UiText.Tr("Ask MicaStats…"), "\uE8BD", () =>
                {
                    App.OpenAsk(null);
                    this.Close();
                }, aiGesture));
            }
            menu.Items.Add(meetingItem);
            menu.Items.Add(captureRegionItem);
            menu.Items.Add(extractOcrItem);
            menu.Items.Add(taskMgrItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(aboutItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(exitItem);

            menu.Closed += (s, e) => this.Close();

            // Open the context menu
            this.ContextMenu = menu;
            menu.IsOpen = true;
        }
    }
}
