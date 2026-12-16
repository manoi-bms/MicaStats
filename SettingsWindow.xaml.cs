using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Linq;
using System.IO;
using Kil0bitSystemMonitor.ViewModels;
using Kil0bitSystemMonitor.Services;
using Kil0bitSystemMonitor.Services.Localization;
using Kil0bitSystemMonitor.Helpers;
using ModernWpf.Controls;

namespace Kil0bitSystemMonitor
{
    public class DiskSelectionItem : System.ComponentModel.INotifyPropertyChanged
    {
        private string _name = "";
        private bool _isSelected;

        public string Name { get => _name; set { _name = value; OnPropertyChanged(); } }
        public bool IsSelected { get => _isSelected; set { _isSelected = value; OnPropertyChanged(); } }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
        }
    }

    public partial class SettingsWindow : Window
    {
        private MainViewModel _viewModel = null!;
        private ConfigService _config = null!;

        public System.Collections.ObjectModel.ObservableCollection<DiskSelectionItem> DiskItems { get; } = new();
        private System.Collections.Generic.List<string> _diskSelectionOrder = new();
        private bool _isNavigating = false;

        public SettingsWindow(MainViewModel viewModel, ConfigService config)
        {
            _viewModel = viewModel;
            _config = config;
            try 
            {
                this.InitializeComponent();
                InitializeLanguageSettings();
                InitializeMeetingServiceTests();
                
                // Set custom icon
                string iconPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.ico");
                if (!System.IO.File.Exists(iconPath)) iconPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.png");
                Kil0bitSystemMonitor.Helpers.Win32Helper.SetAppIcon(new System.Windows.Interop.WindowInteropHelper(this).Handle, iconPath);

                this.DataContext = _viewModel;
                StackChanPanel.Load(App.StackChan, _config.Config, App.StackChanPresence);
                RemoteDisplayPanel.Load(App.RemoteDisplay, _config.Config);
                TurzxPanel.Load(App.Turzx, _config.Config);
                BackupSettingsPanel.Load(App.Backup, _config.Config);
                Closed += (_, _) =>
                {
                    try { StackChanPanel.Detach(); } catch { }
                    try { RemoteDisplayPanel.Detach(); } catch { }
                    try { TurzxPanel.Detach(); } catch { }
                    try { BackupSettingsPanel.Detach(); } catch { }
                    try { StartupService.SetStartup(_config.Config.LaunchOnStartup); } catch { }
                };
                
                // Load heavy hardware lists in background to keep UI snappy
                LoadHardwareDataAsync();

                LoadCaptureSettings();
                LoadUpdateSettings();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SettingsWindow Init Error: {ex.Message}");
            }
        }

        private async void LoadHardwareDataAsync()
        {
            try
            {
                // Enumerate WMI/PerfCounter hardware in one BelowNormal pass so opening Settings never contends with UI frames
                var (gpus, disks, adapters) = await System.Threading.Tasks.Task.Run(() =>
                {
                    var prev = System.Threading.Thread.CurrentThread.Priority;
                    try
                    {
                        System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.BelowNormal;
                        return (
                            TelemetryService.GetAvailableGpus(),
                            TelemetryService.GetAvailableDisks(),
                            TelemetryService.GetAvailableNetworkAdapters());
                    }
                    finally
                    {
                        try { System.Threading.Thread.CurrentThread.Priority = prev; } catch { }
                    }
                }).ConfigureAwait(false);

                await Dispatcher.InvokeAsync(() =>
                {
                    PopulateGpuList(gpus);
                    PopulateDiskList(disks);
                    PopulateNetworkList(adapters);
                    EnsureValidSelections();
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
            catch { }
        }

        private void PopulateNetworkList(System.Collections.Generic.List<string> adapters)
        {
            try
            {
                NetAdapterCombo.Items.Clear();
                NetAdapterCombo.Items.Add(new ComboBoxItem { Content = UiText.Tr("Default"), Tag = "Default" });
                foreach (var adapter in adapters)
                {
                    NetAdapterCombo.Items.Add(new ComboBoxItem { Content = adapter, Tag = adapter });
                }
            }
            catch { }
        }

        private void PopulateGpuList(System.Collections.Generic.List<string> gpus)
        {
            try
            {
                GpuAdapterCombo.Items.Clear();
                GpuAdapterCombo.Items.Add(new ComboBoxItem { Content = UiText.Tr("Default"), Tag = "Default" });
                foreach (var gpu in gpus)
                {
                    GpuAdapterCombo.Items.Add(new ComboBoxItem { Content = gpu, Tag = gpu });
                }
            }
            catch { }
        }

        private void PopulateDiskList(System.Collections.Generic.List<string> disks)
        {
            try
            {
                DiskItems.Clear();
                var selectedArray = _config.Config.SelectedDisks?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? new string[] { "All" };
                
                _diskSelectionOrder.Clear();
                if (!selectedArray.Contains("All") && !selectedArray.Contains("None"))
                    _diskSelectionOrder.AddRange(selectedArray);

                foreach (var disk in disks)
                {
                    if (disk == "_Total") continue;

                    var item = new DiskSelectionItem { 
                        Name = disk, 
                        IsSelected = selectedArray.Contains(disk) || selectedArray.Contains("All")
                    };
                    item.PropertyChanged += (s, e) => {
                        if (e.PropertyName == nameof(DiskSelectionItem.IsSelected)) UpdateSelectedDisks(item);
                    };
                    DiskItems.Add(item);
                }
            }
            catch { }
        }

        private void UpdateSelectedDisks(DiskSelectionItem item)
        {
            if (item.IsSelected)
            {
                if (!_diskSelectionOrder.Contains(item.Name)) _diskSelectionOrder.Add(item.Name);
            }
            else
            {
                _diskSelectionOrder.Remove(item.Name);
            }

            if (_diskSelectionOrder.Count == 0) _config.Config.SelectedDisks = "None";
            else _config.Config.SelectedDisks = string.Join(";", _diskSelectionOrder);
        }

        private void EnsureValidSelections()
        {
            try
            {
                if (_config.Config.NetworkAdapter == "All") _config.Config.NetworkAdapter = "Default";
                if (_config.Config.GpuAdapter == "All") _config.Config.GpuAdapter = "Default";
                if (_config.Config.SelectedDisks == "Default") _config.Config.SelectedDisks = "All";

                if (NetAdapterCombo.SelectedIndex == -1 && NetAdapterCombo.Items.Count > 0) NetAdapterCombo.SelectedIndex = 0;
                if (GpuAdapterCombo.SelectedIndex == -1 && GpuAdapterCombo.Items.Count > 0) GpuAdapterCombo.SelectedIndex = 0;

            }
            catch { }
        }

        private void SettingsRoot_Loaded(object sender, RoutedEventArgs e)
        {
            try 
            {
                var hWnd = new WindowInteropHelper(this).Handle;
                
                // Set taskbar icon
                string iconPng = Path.Combine(AppContext.BaseDirectory, "icon.png");
                Win32Helper.SetAppIcon(hWnd, iconPng);

                // Force Immersive Dark Mode for the title bar system buttons
                int darkMode = 1;
                Win32Helper.DwmSetWindowAttribute(hWnd, Win32Helper.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
            }
            catch { }
        }



        private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.AddedItems.Count == 0) return;
            var item = e.AddedItems[0] as ComboBoxItem;
            if (item == null) return;

            string themeName = item.Tag?.ToString() ?? "Default";
            
            switch (themeName)
            {
                case "Cyberpunk":
                    _config.Config.AccentColorHex = "#FF00FF";
                    _config.Config.LabelColorHex = "#FFFF00";
                    _config.Config.BackgroundColorHex = "#B4200020";
                    _config.Config.IsTextBold = true;
                    break;
                case "Matrix":
                    _config.Config.AccentColorHex = "#32CD32";
                    _config.Config.LabelColorHex = "#00FF00";
                    _config.Config.BackgroundColorHex = "#B4001000";
                    _config.Config.FontFamily = "Consolas";
                    _config.Config.IsTextBold = true;
                    break;
                case "Stealth":
                    _config.Config.AccentColorHex = "#AAAAAA";
                    _config.Config.LabelColorHex = "#444444";
                    _config.Config.BackgroundColorHex = "#64101010";
                    _config.Config.IsTextBold = false;
                    break;
                case "Synthwave":
                    _config.Config.AccentColorHex = "#BD00FF";
                    _config.Config.LabelColorHex = "#00E0FF";
                    _config.Config.BackgroundColorHex = "#B4100520";
                    _config.Config.IsTextBold = true;
                    break;
                case "Midnight Gold":
                    _config.Config.AccentColorHex = "#D4AF37";
                    _config.Config.LabelColorHex = "#F5F5F5";
                    _config.Config.BackgroundColorHex = "#B4050505";
                    _config.Config.IsTextBold = true;
                    break;
                case "Frost":
                    _config.Config.AccentColorHex = "#E0FFFF";
                    _config.Config.LabelColorHex = "#00BFFF";
                    _config.Config.BackgroundColorHex = "#B41A2533";
                    _config.Config.IsTextBold = true;
                    break;
                case "Inferno":
                    _config.Config.AccentColorHex = "#FF4500";
                    _config.Config.LabelColorHex = "#990000";
                    _config.Config.BackgroundColorHex = "#B4100505";
                    _config.Config.IsTextBold = true;
                    break;
                case "Toxic":
                    _config.Config.AccentColorHex = "#9400D3";
                    _config.Config.LabelColorHex = "#00FF00";
                    _config.Config.BackgroundColorHex = "#B4051000";
                    _config.Config.IsTextBold = true;
                    break;
                case "Nordic":
                    _config.Config.AccentColorHex = "#4682B4";
                    _config.Config.LabelColorHex = "#FFFAFA";
                    _config.Config.BackgroundColorHex = "#B4101A25";
                    _config.Config.IsTextBold = false;
                    _config.Config.FontFamily = "Inter";
                    break;
                case "Default":
                    _config.Config.AccentColorHex = "#FFFFFF";
                    _config.Config.LabelColorHex = "#00CCFF";
                    _config.Config.BackgroundColorHex = "#B4141414";
                    _config.Config.FontFamily = "Segoe UI";
                    _config.Config.IsTextBold = true;
                    break;
            }
        }



        private void ResetToDefaults_Click(object sender, RoutedEventArgs e)
        {
            var c = _config.Config;
            c.DisplayStyle = "Text";
            c.FontFamily = "Segoe UI";
            c.AccentColorHex = "#FFFFFF";
            c.LabelColorHex = "#00CCFF";
            c.BackgroundColorHex = "#B4141414";
            c.PodColorHex = "#0FFFFFFF";
            c.ScaleFactor = 1.0;
            c.ColumnSpacing = 6;
            c.IsTextBold = true;
            c.ShowPods = true;
            c.ShowBackground = false;
            c.ShowGraphs = false;
            c.StackedTaskbar = true;
            c.AppLanguage = "th";
            c.NetLabelColorHex = null; c.CpuRamLabelColorHex = null; c.GpuLabelColorHex = null; c.DiskLabelColorHex = null;
            c.NetAccentColorHex = null; c.CpuRamAccentColorHex = null; c.GpuAccentColorHex = null; c.DiskAccentColorHex = null;
            _config.SaveConfig();
        }

        private async void ResetApp_Click(object sender, RoutedEventArgs e)
        {
            ContentDialog resetDialog = new ContentDialog
            {
                Title = UiText.Tr("Factory Reset"),
                Content = UiText.Tr("Are you sure you want to reset all settings to factory defaults?\n\nThis will revert all monitoring, general, and appearance preferences to their original states. This action cannot be undone."),
                PrimaryButtonText = UiText.Tr("Reset All"),
                CloseButtonText = UiText.Tr("Cancel"),
                DefaultButton = ContentDialogButton.Close
            };

            // Set the dialog theme to dark to match the app
            ModernWpf.ThemeManager.SetRequestedTheme(resetDialog, ModernWpf.ElementTheme.Dark);

            ContentDialogResult result = await resetDialog.ShowAsync();

            if (result != ContentDialogResult.Primary) return;

            var c = _config.Config;
            c.ShowOverlay = true;
            c.LockPosition = false;
            c.LaunchOnStartup = false;
            c.HideOnFullscreen = true;
            c.StickToTaskbar = true;
            c.AlwaysOnTop = true;
            c.ShowPanelOnClick = true;
            c.HoverPanels = true;

            c.ShowCpu = true;
            c.ShowRam = true;
            c.ShowGpu = true;
            c.ShowTemp = true;
            c.ShowDisk = true;
            c.ShowDiskSpeed = true;
            c.ShowNetUp = true;
            c.ShowNetDown = true;
            
            c.NetworkAdapter = "Default";
            c.GpuAdapter = "Default";
            c.SelectedDisks = "All";
            
            c.DisplayStyle = "Text";
            c.FontFamily = "Segoe UI";
            c.AccentColorHex = "#FFFFFF";
            c.LabelColorHex = "#00CCFF";
            c.BackgroundColorHex = "#B4141414";
            c.PodColorHex = "#0FFFFFFF";
            c.ScaleFactor = 1.0;
            c.ColumnSpacing = 6;
            c.IsTextBold = true;
            c.ShowPods = true;
            c.ShowBackground = false;
            c.ShowGraphs = false;
            c.StackedTaskbar = true;
            c.NetLabelColorHex = null; c.CpuRamLabelColorHex = null; c.GpuLabelColorHex = null; c.DiskLabelColorHex = null;
            c.NetAccentColorHex = null; c.CpuRamAccentColorHex = null; c.GpuAccentColorHex = null; c.DiskAccentColorHex = null;

            c.TurzxEnabled = false;
            c.TurzxAutoConnect = true;
            c.TurzxPortName = string.Empty;
            c.TurzxDeviceName = string.Empty;
            c.TurzxOrientation = "Landscape";
            c.TurzxBrightness = 80;
            c.TurzxViewMode = "Dashboard";
            TurzxPanel.Load(App.Turzx, c);
            
            StartupService.SetStartup(false);
            UiText.SetLanguage(c.AppLanguage);
            InitializeLanguageSettings();
            RefreshLocalizedSettingsText();
            _config.SaveConfig();
        }

        private void ColorButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
            {
                using (var dialog = new System.Windows.Forms.ColorDialog())
                {
                    dialog.FullOpen = true;
                    string currentHex = tag switch {
                        "Accent"       => _config.Config.AccentColorHex,
                        "Label"        => _config.Config.LabelColorHex,
                        "Background"   => _config.Config.BackgroundColorHex,
                        "Pod"          => _config.Config.PodColorHex,
                        "NetLabel"     => _config.Config.NetLabelColorHex    ?? _config.Config.LabelColorHex,
                        "CpuRamLabel"  => _config.Config.CpuRamLabelColorHex ?? _config.Config.LabelColorHex,
                        "GpuLabel"     => _config.Config.GpuLabelColorHex    ?? _config.Config.LabelColorHex,
                        "DiskLabel"    => _config.Config.DiskLabelColorHex   ?? _config.Config.LabelColorHex,
                        "NetAccent"    => _config.Config.NetAccentColorHex    ?? _config.Config.AccentColorHex,
                        "CpuRamAccent" => _config.Config.CpuRamAccentColorHex ?? _config.Config.AccentColorHex,
                        "GpuAccent"    => _config.Config.GpuAccentColorHex    ?? _config.Config.AccentColorHex,
                        "DiskAccent"   => _config.Config.DiskAccentColorHex   ?? _config.Config.AccentColorHex,
                        _              => "#FFFFFF"
                    };
                    try { var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(currentHex); dialog.Color = System.Drawing.Color.FromArgb(c.R, c.G, c.B); } catch { }
                    if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    {
                        string alpha = "FF";
                        if (currentHex.Length == 9) alpha = currentHex.Substring(1, 2);
                        else if (tag == "Background") alpha = "B4";
                        string hex = $"#{alpha}{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
                        switch (tag)
                        {
                            case "Accent":       _config.Config.AccentColorHex = hex; break;
                            case "Label":        _config.Config.LabelColorHex = hex; break;
                            case "Background":   _config.Config.BackgroundColorHex = hex; break;
                            case "Pod":          _config.Config.PodColorHex = hex; break;
                            case "NetLabel":     _config.Config.NetLabelColorHex = hex; break;
                            case "CpuRamLabel":  _config.Config.CpuRamLabelColorHex = hex; break;
                            case "GpuLabel":     _config.Config.GpuLabelColorHex = hex; break;
                            case "DiskLabel":    _config.Config.DiskLabelColorHex = hex; break;
                            case "NetAccent":    _config.Config.NetAccentColorHex = hex; break;
                            case "CpuRamAccent": _config.Config.CpuRamAccentColorHex = hex; break;
                            case "GpuAccent":    _config.Config.GpuAccentColorHex = hex; break;
                            case "DiskAccent":   _config.Config.DiskAccentColorHex = hex; break;
                        }
                    }
                }
            }
        }

        private void ClearSectionColor_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
            {
                switch (tag)
                {
                    case "NetLabel":     _config.Config.NetLabelColorHex = null; break;
                    case "CpuRamLabel": _config.Config.CpuRamLabelColorHex = null; break;
                    case "GpuLabel":    _config.Config.GpuLabelColorHex = null; break;
                    case "DiskLabel":   _config.Config.DiskLabelColorHex = null; break;
                    case "NetAccent":    _config.Config.NetAccentColorHex = null; break;
                    case "CpuRamAccent": _config.Config.CpuRamAccentColorHex = null; break;
                    case "GpuAccent":    _config.Config.GpuAccentColorHex = null; break;
                    case "DiskAccent":   _config.Config.DiskAccentColorHex = null; break;
                }
            }
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            StartupService.SetStartup(_config.Config.LaunchOnStartup);
            _config.SaveConfig();
            this.Close();
        }

        private void HomeCard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
            {
                SelectSection(tag);
            }
        }

        private void SettingsNav_SelectionChanged(object sender, ModernWpf.Controls.NavigationViewSelectionChangedEventArgs args)
        {
            if (args.SelectedItem is ModernWpf.Controls.NavigationViewItem item)
            {
                SelectSection(item.Tag?.ToString() ?? string.Empty);
            }
        }

        public void SelectSection(string sectionName)
        {
            if (string.IsNullOrEmpty(sectionName) || _isNavigating) return;

            _isNavigating = true;
            try
            {
                HomeSection.Visibility = Visibility.Collapsed;
                GeneralSection.Visibility = Visibility.Collapsed;
                MonitoringSection.Visibility = Visibility.Collapsed;
                AppearanceSection.Visibility = Visibility.Collapsed;
                AboutSection.Visibility = Visibility.Collapsed;
                CaptureSection.Visibility = Visibility.Collapsed;
                DiagnosticsSection.Visibility = Visibility.Collapsed;
                UpdatesSection.Visibility = Visibility.Collapsed;
                PadSection.Visibility = Visibility.Collapsed;
                MeetingSection.Visibility = Visibility.Collapsed;
                StackChanSection.Visibility = Visibility.Collapsed;
                RemoteDisplaySection.Visibility = Visibility.Collapsed;
                TurzxSection.Visibility = Visibility.Collapsed;
                BackupSection.Visibility = Visibility.Collapsed;
                AiSection.Visibility = Visibility.Collapsed;

                switch (sectionName)
                {
                    case "Home": HomeSection.Visibility = Visibility.Visible; break;
                    case "General": GeneralSection.Visibility = Visibility.Visible; break;
                    case "Monitoring": MonitoringSection.Visibility = Visibility.Visible; break;
                    case "Appearance": AppearanceSection.Visibility = Visibility.Visible; LoadOverlayTheme(); break;
                    case "Capture": CaptureSection.Visibility = Visibility.Visible; break;
                    case "MicaPad": PadSection.Visibility = Visibility.Visible; LoadPadSettings(); break;
                    case "Meeting": MeetingSection.Visibility = Visibility.Visible; LoadMeetingSettings(); break;
                    case "StackChan": StackChanSection.Visibility = Visibility.Visible; break;
                    case "RemoteDisplay": RemoteDisplaySection.Visibility = Visibility.Visible; RemoteDisplayPanel.Refresh(); break;
                    case "Turzx": TurzxSection.Visibility = Visibility.Visible; break;
                    case "Backup": BackupSection.Visibility = Visibility.Visible; BackupSettingsPanel.Refresh(); break;
                    case "AI": AiSection.Visibility = Visibility.Visible; LoadAiSettings(); break;
                    case "Diagnostics": DiagnosticsSection.Visibility = Visibility.Visible; LoadDiagnosticsSettings(); break;
                    case "Updates": UpdatesSection.Visibility = Visibility.Visible; break;
                    case "About": AboutSection.Visibility = Visibility.Visible; break;
                }

                // Sync Nav selection safely
                foreach (var item in SettingsNav.MenuItems.OfType<ModernWpf.Controls.NavigationViewItem>())
                {
                    if (item.Tag?.ToString() == sectionName)
                    {
                        if (SettingsNav.SelectedItem != item)
                            SettingsNav.SelectedItem = item;
                        break;
                    }
                }
            }
            finally
            {
                _isNavigating = false;
            }
        }

        private void QuitButton_Click(object sender, RoutedEventArgs e)
        {
            App.Quit();
        }

        // ----- Screen capture -------------------------------------------------------------

        /// <summary>
        /// Guards the capture handlers while the controls are being populated: assigning
        /// IsOn / SelectedIndex raises the same events the user does, which would write the
        /// defaults straight back over the saved configuration.
        /// </summary>
        private bool _loadingCapture;

        private void LoadCaptureSettings()
        {
            _loadingCapture = true;
            try
            {
                var cfg = _config.Config;
                CaptureOpenEditorToggle.IsOn = cfg.CaptureOpenEditor;
                CaptureClipboardToggle.IsOn = cfg.CaptureCopyToClipboard;
                CaptureAutoSaveToggle.IsOn = cfg.CaptureAutoSave;
                CaptureCursorToggle.IsOn = cfg.CaptureIncludeCursor;
                CaptureHotkeysToggle.IsOn = cfg.CaptureHotkeysEnabled;

                CaptureDelayBox.SelectedIndex = cfg.CaptureDelaySeconds switch
                {
                    3 => 1,
                    5 => 2,
                    10 => 3,
                    _ => 0,
                };
                CaptureFormatBox.SelectedIndex =
                    string.Equals(cfg.CaptureFormat, "Jpeg", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                CaptureRedactBox.SelectedIndex = cfg.CaptureRedactStyle switch
                {
                    "Blur" => 1,
                    "Solid" => 2,
                    _ => 0,
                };
                CaptureFolderBox.Text = string.IsNullOrWhiteSpace(cfg.CaptureFolder)
                    ? Kil0bitSystemMonitor.Services.Capture.CaptureFileNamer.DefaultFolder
                    : cfg.CaptureFolder;

                var ocrOptions = Kil0bitSystemMonitor.Services.Capture.ScreenOcrService.GetLanguageOptions();
                CaptureOcrLanguageBox.ItemsSource = ocrOptions;
                string preferredOcr = cfg.CaptureOcrLanguage ?? string.Empty;
                CaptureOcrLanguageBox.SelectedItem = ocrOptions.FirstOrDefault(o =>
                    string.Equals(o.Tag, preferredOcr, StringComparison.OrdinalIgnoreCase)) ?? ocrOptions[0];

                CaptureOcrApiModeBox.SelectedIndex = cfg.CaptureOcrApiMode switch
                {
                    Kil0bitSystemMonitor.Services.Capture.CustomOcrApiModes.MultipartForm => 1,
                    Kil0bitSystemMonitor.Services.Capture.CustomOcrApiModes.JsonBase64 => 2,
                    _ => 0,
                };
                CaptureOcrApiUrlBox.Text = cfg.CaptureOcrApiUrl ?? string.Empty;
                CaptureOcrApiModelBox.Text = cfg.CaptureOcrApiModel ?? string.Empty;
                CaptureOcrApiFieldBox.Text = string.IsNullOrWhiteSpace(cfg.CaptureOcrApiFieldName) ? "file" : cfg.CaptureOcrApiFieldName;
                UpdateCaptureOcrApiModeHints(cfg.CaptureOcrApiMode);
                RefreshCaptureOcrKeyState();
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("capture", "Could not load capture settings", ex);
            }
            finally { _loadingCapture = false; }
        }

        // ---- MicaPad ----------------------------------------------------------------------

        private static string PadHotkeyHelp => UiText.Tr("Shows MicaPad from anywhere. Leave empty to turn it off.");
        private static string PadKrokiHelp => UiText.Tr("The Kroki server, like https://kroki.io or http://localhost:8000.");
        private static readonly int[] PadHistoryChoices = { 30, 90, 180, 365 };
        private static readonly int[] PadFontSizes = { 10, 11, 12, 13, 14, 15, 16, 18, 20, 24 };

        /// <summary>Suppresses change handlers while the section is being filled from the config.</summary>
        private bool _loadingPad;

        private void LoadPadSettings()
        {
            _loadingPad = true;
            try
            {
                var cfg = _config.Config;
                PadHotkeyBox.Text = cfg.PadHotkey;
                PadHotkeyHint.Text = PadHotkeyHelp;
                PadReopenToggle.IsOn = cfg.PadReopenAtLogin;
                PadWrapToggle.IsOn = cfg.PadWordWrap;
                PadLineNumbersToggle.IsOn = cfg.PadShowLineNumbers;
                PadMarkdownToggle.IsOn = cfg.PadMarkdown;
                PadReadingFontToggle.IsOn = cfg.PadReadingFont;
                PadAutoCloseToggle.IsOn = cfg.PadAutoClose;
                PadDiagramsToggle.IsOn = cfg.PadDiagrams;
                PadKrokiToggle.IsOn = cfg.PadKroki;
                PadWebImagesToggle.IsOn = cfg.PadWebImages;
                PadAiToggle.IsOn = cfg.PadAiEnabled;
                PadAiPrivacyText.Text = Kil0bitSystemMonitor.Services.Pad.Ai.PadAiPrivacy.Describe(cfg.AiProvider, cfg.AiCompatibleBaseUrl);
                AiNotesInAskToggle.IsOn = cfg.AiNotesInAsk;
                AiNotesInMcpToggle.IsOn = cfg.AiNotesInMcp;
                AiNotesInAskText.Text = Kil0bitSystemMonitor.Services.Pad.Ai.PadAiPrivacy.NotesInAsk(cfg.AiProvider, cfg.AiCompatibleBaseUrl);
                AiNotesInMcpText.Text = Kil0bitSystemMonitor.Services.Pad.Ai.PadAiPrivacy.NotesInMcp;
                PadKrokiServerBox.Text = cfg.PadKrokiServer;
                PadKrokiHint.Text = PadKrokiHelp;
                PadThemeBox.SelectedIndex = cfg.PadTheme == Kil0bitSystemMonitor.Services.Pad.PadThemes.Light ? 1 : 0;
                PadFontBox.Text = cfg.PadFontFamily;
                PadFontSizeBox.ItemsSource = PadFontSizes;
                PadFontSizeBox.SelectedItem = PadFontSizes.OrderBy(s => Math.Abs(s - cfg.PadFontSize)).First();
                int days = PadHistoryChoices.OrderBy(d => Math.Abs(d - cfg.PadHistoryDays)).First();
                PadHistoryBox.SelectedIndex = Array.IndexOf(PadHistoryChoices, days);
                RefreshPadVault();
                SubscribePadVault();
                PadSearchPanel.Load(new Kil0bitSystemMonitor.Pad.SearchSettingsHost
                {
                    Config = _config.Config,
                    Save = _config.SaveConfig,
                    Secrets = App.AiSecrets,
                    Service = () => App.PadSearch,
                });
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Could not load MicaPad settings", ex);
            }
            finally
            {
                _loadingPad = false;
            }
        }

        private bool _padVaultSubscribed;

        /// <summary>Follows the vault while this window is open; the handler is removed in OnClosed.</summary>
        private void SubscribePadVault()
        {
            if (_padVaultSubscribed) return;
            _padVaultSubscribed = true;
            App.PadVault.Changed += OnPadVaultChanged;
        }

        private void OnPadVaultChanged(object? sender, EventArgs e)
        {
            if (Dispatcher.CheckAccess()) RefreshPadVault();
            else Dispatcher.BeginInvoke(new Action(RefreshPadVault));
        }

        protected override void OnClosed(EventArgs e)
        {
            StackChanPanel.Detach();
            RemoteDisplayPanel.Detach();
            TurzxPanel.Detach();
            BackupSettingsPanel.Detach();
            foreach (var test in _meetingServiceTests) test.Dispose();
            if (_padVaultSubscribed)
            {
                _padVaultSubscribed = false;
                App.PadVault.Changed -= OnPadVaultChanged;
            }
            base.OnClosed(e);
        }

        private void RefreshPadVault()
        {
            try
            {
                var vault = App.PadVault;
                bool loaded = vault.EnsureLoaded();
                bool exists = loaded && vault.Exists;
                bool unlocked = exists && vault.IsUnlocked;
                PadVaultStatus.Text = Kil0bitSystemMonitor.Services.Pad.VaultStatusText.Describe(loaded, exists, exists ? vault.Credentials.Count : 0, unlocked);
                var buttons = Kil0bitSystemMonitor.Services.Pad.VaultStatusText.Buttons(loaded, exists, unlocked);
                PadVaultChangePin.IsEnabled = buttons.ChangePin;   // no vault: nothing to change; the status says how to make one
                PadVaultLock.IsEnabled = buttons.LockNow;
                PadVaultReset.IsEnabled = buttons.Reset;
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Could not read the credential vault state", ex);
            }
        }

        private void OnPadVaultChangePin(object sender, RoutedEventArgs e) => App.OpenPadVault();

        private void OnPadVaultLock(object sender, RoutedEventArgs e)
        {
            try { App.PadVault.Lock(); }
            catch (Exception ex) { Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Locking the credential vault failed", ex); }
            RefreshPadVault();
        }

        private async void OnPadVaultReset(object sender, RoutedEventArgs e)
        {
            var dialog = new ContentDialog
            {
                Title = UiText.Tr("Reset the credential vault?"),
                Content = UiText.Tr("Deletes every stored credential. References in your notes will show as missing. This cannot be undone."),
                PrimaryButtonText = UiText.Tr("Reset vault"),
                CloseButtonText = UiText.Tr("Cancel"),
                DefaultButton = ContentDialogButton.Close
            };
            ModernWpf.ThemeManager.SetRequestedTheme(dialog, ModernWpf.ElementTheme.Dark);

            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            try { App.PadVault.Reset(); }
            catch (Exception ex) { Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Resetting the credential vault failed", ex); }
            RefreshPadVault();
        }

        private void OnPadToggled(object sender, RoutedEventArgs e)
        {
            if (_loadingPad) return;
            var cfg = _config.Config;
            cfg.PadReopenAtLogin = PadReopenToggle.IsOn;
            cfg.PadWordWrap = PadWrapToggle.IsOn;
            cfg.PadShowLineNumbers = PadLineNumbersToggle.IsOn;
            cfg.PadMarkdown = PadMarkdownToggle.IsOn;
            cfg.PadReadingFont = PadReadingFontToggle.IsOn;
            cfg.PadAutoClose = PadAutoCloseToggle.IsOn;
            cfg.PadDiagrams = PadDiagramsToggle.IsOn;
            CommitPadKrokiServer();   // a server typed just before the click is the one Kroki starts with
            cfg.PadKroki = PadKrokiToggle.IsOn;
            cfg.PadWebImages = PadWebImagesToggle.IsOn;
            cfg.PadAiEnabled = PadAiToggle.IsOn;
            cfg.AiNotesInAsk = AiNotesInAskToggle.IsOn;
            cfg.AiNotesInMcp = AiNotesInMcpToggle.IsOn;
            _config.SaveConfig();
        }

        private void OnPadAiProviderSettings(object sender, RoutedEventArgs e) => SelectSection("AI");

        private void OnPadHotkeyChanged(object sender, RoutedEventArgs e)
        {
            if (_loadingPad) return;
            string text = PadHotkeyBox.Text.Trim();

            if (text.Length == 0)
            {
                _config.Config.PadHotkey = "";
                PadHotkeyHint.Text = UiText.Tr("Shortcut off. MicaPad is still in the overlay's right-click menu.");
                _config.SaveConfig();
                return;
            }

            if (Kil0bitSystemMonitor.Services.Capture.HotkeyParser.TryParse(text, out var mods, out uint vk))
            {
                string normal = Kil0bitSystemMonitor.Services.Capture.HotkeyParser.Describe(mods, vk);
                PadHotkeyBox.Text = normal;
                PadHotkeyHint.Text = PadHotkeyHelp;
                _config.Config.PadHotkey = normal;
                _config.SaveConfig();
            }
            else
            {
                PadHotkeyHint.Text = UiText.Tr("Not a valid shortcut. Use one or more of Ctrl, Alt, Shift, Win and one key, like Ctrl+Alt+N.");
            }
        }

        /// <summary>The Kroki server box lost focus.</summary>
        private void OnPadKrokiServerChanged(object sender, RoutedEventArgs e)
        {
            if (_loadingPad) return;
            if (CommitPadKrokiServer()) _config.SaveConfig();
        }

        /// <summary>
        /// Takes the Kroki server box into the config (not saved): an http or https address is kept
        /// (without its trailing slash); anything else is refused and the box shows the server in use
        /// again, so it always names the server MicaPad sends to. True when the server changed.
        /// </summary>
        private bool CommitPadKrokiServer()
        {
            string current = _config.Config.PadKrokiServer;
            if (PadKrokiServerBox.Text == current) return false;   // nothing new typed: a refusal hint stays up
            var entry = Kil0bitSystemMonitor.Services.Pad.KrokiClient.ResolveEntry(PadKrokiServerBox.Text, current);
            PadKrokiServerBox.Text = entry.BoxText;
            PadKrokiHint.Text = entry.Refused
                ? UiText.Format("Not a server address, so MicaPad still uses {0}. Use http:// or https:// and a host name, like https://kroki.io.", current)
                : PadKrokiHelp;
            if (entry.Save == null) return false;
            _config.Config.PadKrokiServer = entry.Save;
            return true;
        }

        private void OnPadFontChanged(object sender, RoutedEventArgs e)
        {
            if (_loadingPad) return;
            _config.Config.PadFontFamily = PadFontBox.Text;
            PadFontBox.Text = _config.Config.PadFontFamily;
            _config.SaveConfig();
        }

        private void OnPadFontSizeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingPad || PadFontSizeBox.SelectedItem is not int size) return;
            _config.Config.PadFontSize = size;
            _config.SaveConfig();
        }

        private void OnPadHistoryChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingPad || PadHistoryBox.SelectedIndex < 0) return;
            _config.Config.PadHistoryDays = PadHistoryChoices[PadHistoryBox.SelectedIndex];
            _config.SaveConfig();
        }

        private void OnPadThemeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingPad || PadThemeBox.SelectedIndex < 0) return;
            _config.Config.PadTheme = PadThemeBox.SelectedIndex == 1
                ? Kil0bitSystemMonitor.Services.Pad.PadThemes.Light
                : Kil0bitSystemMonitor.Services.Pad.PadThemes.Dark;
            _config.SaveConfig();
        }

        private void OnOpenPad(object sender, RoutedEventArgs e) => App.OpenPad(null);

        private void OnOpenPadFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                string root = Kil0bitSystemMonitor.Services.Pad.NoteStore.DefaultRoot;
                System.IO.Directory.CreateDirectory(root);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + root + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("pad", "Could not open the notes folder", ex);
            }
        }

        // ---- AI -------------------------------------------------------------------------------

        /// <summary>
        /// Hands the AI panel the live config and stores. The panel holds every rule, so this is
        /// the only AI code in the settings window.
        /// </summary>
        private void LoadAiSettings()
        {
            try
            {
                AiPanel.Load(new Kil0bitSystemMonitor.Ai.AiSettingsHost
                {
                    Config = _config.Config,
                    Save = _config.SaveConfig,
                    Secrets = App.AiSecrets,
                    History = App.History,
                    Usage = () => App.AiUsage,
                    McpHttpProblem = () => App.AiMcpHttpProblem,
                    // Off the UI thread: the key store is read and the provider asked. The user is
                    // setting AI up here, so the list is asked for whatever the two switches say.
                    ListModels = (config, secrets, cancel) => System.Threading.Tasks.Task.Run(() =>
                        Kil0bitSystemMonitor.Services.Ai.ModelCatalog.ListAsync(config, secrets,
                            Kil0bitSystemMonitor.Services.Ai.ModelListReason.Settings, null,
                            line => Kil0bitSystemMonitor.Services.DiagnosticsLog.Warn("ai", line), cancel)),
                });
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("ai", "Could not load AI settings", ex);
            }
        }

        private void OnCaptureSettingToggled(object sender, RoutedEventArgs e)
        {
            if (_loadingCapture) return;
            var cfg = _config.Config;
            cfg.CaptureOpenEditor = CaptureOpenEditorToggle.IsOn;
            cfg.CaptureCopyToClipboard = CaptureClipboardToggle.IsOn;
            cfg.CaptureAutoSave = CaptureAutoSaveToggle.IsOn;
            cfg.CaptureIncludeCursor = CaptureCursorToggle.IsOn;
            cfg.CaptureHotkeysEnabled = CaptureHotkeysToggle.IsOn;
            _config.SaveConfig();
        }

        private void OnCaptureDelayChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingCapture) return;
            _config.Config.CaptureDelaySeconds = CaptureDelayBox.SelectedIndex switch
            {
                1 => 3,
                2 => 5,
                3 => 10,
                _ => 0,
            };
            _config.SaveConfig();
        }

        private void OnCaptureFormatChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingCapture) return;
            _config.Config.CaptureFormat = CaptureFormatBox.SelectedIndex == 1 ? "Jpeg" : "Png";
            _config.SaveConfig();
        }

        private void OnCaptureRedactChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingCapture) return;
            _config.Config.CaptureRedactStyle = CaptureRedactBox.SelectedIndex switch
            {
                1 => "Blur",
                2 => "Solid",
                _ => "Pixelate",
            };
            _config.SaveConfig();
        }

        private void OnCaptureFolderChanged(object sender, RoutedEventArgs e)
        {
            if (_loadingCapture) return;
            _config.Config.CaptureFolder = CaptureFolderBox.Text?.Trim() ?? string.Empty;
            _config.SaveConfig();
        }

        private void OnCaptureOcrLanguageChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingCapture) return;
            if (CaptureOcrLanguageBox.SelectedItem is Kil0bitSystemMonitor.Services.Capture.OcrLanguageOption opt)
            {
                _config.Config.CaptureOcrLanguage = opt.Tag;
                _config.SaveConfig();
            }
        }

        private void UpdateCaptureOcrApiModeHints(string? mode)
        {
            bool isMultipart = string.Equals(mode, Kil0bitSystemMonitor.Services.Capture.CustomOcrApiModes.MultipartForm, StringComparison.OrdinalIgnoreCase);
            bool isJson = string.Equals(mode, Kil0bitSystemMonitor.Services.Capture.CustomOcrApiModes.JsonBase64, StringComparison.OrdinalIgnoreCase);
            CaptureOcrFieldNamePanel.Visibility = isMultipart ? Visibility.Visible : Visibility.Collapsed;
            ModernWpf.Controls.Primitives.ControlHelper.SetPlaceholderText(
                CaptureOcrApiUrlBox,
                isMultipart ? "http://localhost:8000/ocr"
                : isJson ? "https://api.mistral.ai/v1/ocr"
                : "http://localhost:8000/v1");
        }

        private void RefreshCaptureOcrKeyState()
        {
            var store = new Kil0bitSystemMonitor.Services.Ai.SecretStore(Kil0bitSystemMonitor.Services.Ai.SecretStore.DefaultPath);
            bool saved = store.Has(Kil0bitSystemMonitor.Services.Ai.SecretNames.CaptureOcrKey);
            CaptureOcrKeyStateText.Text = saved
                ? UiText.Tr("API key saved")
                : UiText.Tr("No key saved (optional for local servers)");
            RemoveCaptureOcrKeyButton.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnCaptureOcrApiModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingCapture) return;
            string mode = (CaptureOcrApiModeBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag as string
                ?? Kil0bitSystemMonitor.Services.Capture.CustomOcrApiModes.OpenAiVision;
            _config.Config.CaptureOcrApiMode = mode;
            UpdateCaptureOcrApiModeHints(mode);
            _config.SaveConfig();
        }

        private void CommitCaptureOcrApiFields()
        {
            var cfg = _config.Config;
            string prevUrl = cfg.CaptureOcrApiUrl;
            string nextUrl = CaptureOcrApiUrlBox.Text?.Trim() ?? string.Empty;
            cfg.CaptureOcrApiUrl = nextUrl;
            cfg.CaptureOcrApiModel = CaptureOcrApiModelBox.Text?.Trim() ?? string.Empty;
            cfg.CaptureOcrApiFieldName = string.IsNullOrWhiteSpace(CaptureOcrApiFieldBox.Text)
                ? "file"
                : CaptureOcrApiFieldBox.Text.Trim();

            // Automatically switch the default OCR engine to Custom OCR API when the user first enters a Custom OCR API URL.
            if (string.IsNullOrWhiteSpace(prevUrl) && !string.IsNullOrWhiteSpace(nextUrl) &&
                string.IsNullOrWhiteSpace(cfg.CaptureOcrLanguage))
            {
                cfg.CaptureOcrLanguage = Kil0bitSystemMonitor.Services.Capture.OcrLanguageOption.CustomApiTag;
                if (CaptureOcrLanguageBox.ItemsSource is System.Collections.Generic.IEnumerable<Kil0bitSystemMonitor.Services.Capture.OcrLanguageOption> opts)
                {
                    _loadingCapture = true;
                    try
                    {
                        CaptureOcrLanguageBox.SelectedItem = opts.FirstOrDefault(o =>
                            string.Equals(o.Tag, Kil0bitSystemMonitor.Services.Capture.OcrLanguageOption.CustomApiTag, StringComparison.OrdinalIgnoreCase));
                    }
                    finally { _loadingCapture = false; }
                }
            }

            _config.SaveConfig();
        }

        private void OnCaptureOcrApiFieldLostFocus(object sender, RoutedEventArgs e)
        {
            if (_loadingCapture) return;
            CommitCaptureOcrApiFields();
        }

        private void OnSaveCaptureOcrKey(object sender, RoutedEventArgs e)
        {
            string typed = CaptureOcrApiKeyBox.Password?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(typed)) return;
            var store = new Kil0bitSystemMonitor.Services.Ai.SecretStore(Kil0bitSystemMonitor.Services.Ai.SecretStore.DefaultPath);
            store.Set(Kil0bitSystemMonitor.Services.Ai.SecretNames.CaptureOcrKey, typed);
            CaptureOcrApiKeyBox.Password = string.Empty;
            RefreshCaptureOcrKeyState();
        }

        private void OnRemoveCaptureOcrKey(object sender, RoutedEventArgs e)
        {
            var store = new Kil0bitSystemMonitor.Services.Ai.SecretStore(Kil0bitSystemMonitor.Services.Ai.SecretStore.DefaultPath);
            store.Remove(Kil0bitSystemMonitor.Services.Ai.SecretNames.CaptureOcrKey);
            CaptureOcrApiKeyBox.Password = string.Empty;
            RefreshCaptureOcrKeyState();
        }

        private async void OnTestCaptureOcrApi(object sender, RoutedEventArgs e)
        {
            CommitCaptureOcrApiFields();
            if (!string.IsNullOrWhiteSpace(CaptureOcrApiKeyBox.Password))
                OnSaveCaptureOcrKey(sender, e);

            TestCaptureOcrApiButton.IsEnabled = false;
            CaptureOcrApiStatusText.Text = UiText.Tr("Testing Custom OCR API…");
            try
            {
                var (ok, message) = await Kil0bitSystemMonitor.Services.Capture.ScreenOcrService.TestCustomApiAsync(_config.Config);
                CaptureOcrApiStatusText.Text = message;
                CaptureOcrApiStatusText.Foreground = ok
                    ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3F, 0xD2, 0xE4))
                    : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x8A, 0x80));
            }
            catch (Exception ex)
            {
                CaptureOcrApiStatusText.Text = ex.Message;
            }
            finally
            {
                TestCaptureOcrApiButton.IsEnabled = true;
            }
        }

        private void OnBrowseCaptureFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                using var dialog = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = UiText.Tr("Where should MicaStats save captures?"),
                    UseDescriptionForTitle = true,
                    SelectedPath = CaptureFolderBox.Text,
                };
                if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

                CaptureFolderBox.Text = dialog.SelectedPath;
                _config.Config.CaptureFolder = dialog.SelectedPath;
                _config.SaveConfig();
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("capture", "Folder picker failed", ex);
            }
        }

        /// <summary>
        /// Starts a capture from the settings window. The window is minimised first and restored
        /// afterwards: otherwise the settings window itself covers whatever the user wanted to
        /// photograph, and would sit in the middle of the frozen frame.
        /// </summary>
        private void StartCapture(Kil0bitSystemMonitor.Services.Capture.CaptureMode mode)
        {
            var config = _config.Config;
            WindowState = WindowState.Minimized;

            Dispatcher.BeginInvoke(new Action(async () =>
            {
                // Let the minimise animation finish before freezing the screen.
                await System.Threading.Tasks.Task.Delay(320);
                Kil0bitSystemMonitor.Services.Capture.CaptureService.Run(mode, config);
                WindowState = WindowState.Normal;
                Activate();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void OnCaptureRegion(object sender, RoutedEventArgs e) =>
            StartCapture(Kil0bitSystemMonitor.Services.Capture.CaptureMode.Region);

        private void OnCaptureWindow(object sender, RoutedEventArgs e) =>
            StartCapture(Kil0bitSystemMonitor.Services.Capture.CaptureMode.ActiveWindow);

        private void OnCaptureScrolling(object sender, RoutedEventArgs e) =>
            StartCapture(Kil0bitSystemMonitor.Services.Capture.CaptureMode.Scrolling);

        private void OnCaptureOcr(object sender, RoutedEventArgs e) =>
            StartCapture(Kil0bitSystemMonitor.Services.Capture.CaptureMode.Ocr);

        private void OnOpenCaptureFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                string folder = string.IsNullOrWhiteSpace(_config.Config.CaptureFolder)
                    ? Kil0bitSystemMonitor.Services.Capture.CaptureFileNamer.DefaultFolder
                    : _config.Config.CaptureFolder;
                System.IO.Directory.CreateDirectory(folder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("capture", "Could not open the captures folder", ex);
            }
        }


        // ----- Updates --------------------------------------------------------------------

        private Kil0bitSystemMonitor.Services.Update.ReleaseInfo? _pendingRelease;
        private string? _downloadedInstaller;
        private bool _loadingUpdates;

        private void LoadUpdateSettings()
        {
            _loadingUpdates = true;
            try
            {
                AutoUpdateToggle.IsOn = _config.Config.AutoCheckUpdates;
                UpdateHeadline.Text = UiText.Format("MicaStats {0}", Kil0bitSystemMonitor.Services.Update.UpdateService.CurrentVersionText);

                // A background check may already have found something before this page opened.
                var pending = Kil0bitSystemMonitor.Services.Update.UpdateNotifier.Pending;
                if (pending != null) ShowAvailable(pending);
                else UpdateStatusText.Text = UiText.Tr("You are up to date as far as the last check could tell.");
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("update", "Could not load update settings", ex);
            }
            finally { _loadingUpdates = false; }
        }

        private void OnAutoUpdateToggled(object sender, RoutedEventArgs e)
        {
            if (_loadingUpdates) return;
            _config.Config.AutoCheckUpdates = AutoUpdateToggle.IsOn;
            _config.SaveConfig();
        }

        private void ShowAvailable(Kil0bitSystemMonitor.Services.Update.ReleaseInfo release)
        {
            _pendingRelease = release;
            UpdateHeadline.Text = UiText.Format("MicaStats {0} is available", release.TagName);
            UpdateStatusText.Text = UiText.Format("You have {0}.", Kil0bitSystemMonitor.Services.Update.UpdateService.CurrentVersionText);
            UpdateActionPanel.Visibility = Visibility.Visible;
            SkipUpdateButton.Visibility = Visibility.Visible;
        }

        private async void OnCheckUpdates(object sender, RoutedEventArgs e)
        {
            CheckUpdatesButton.IsEnabled = false;
            UpdateStatusText.Text = UiText.Tr("Checking GitHub\u2026");
            try
            {
                var result = await Kil0bitSystemMonitor.Services.Update.UpdateNotifier
                    .RunCheckAsync(_config.Config, Dispatcher, announce: false);

                if (result.Error != null)
                {
                    UpdateStatusText.Text = LocalizeUpdateStatus(result.Error);
                }
                else if (result.UpdateAvailable && result.Release != null)
                {
                    ShowAvailable(result.Release);
                }
                else
                {
                    UpdateHeadline.Text = UiText.Format("MicaStats {0}", Kil0bitSystemMonitor.Services.Update.UpdateService.CurrentVersionText);
                    UpdateStatusText.Text = UiText.Tr("This is the latest version.");
                    UpdateActionPanel.Visibility = Visibility.Collapsed;
                }
            }
            finally { CheckUpdatesButton.IsEnabled = true; }
        }

        /// <summary>
        /// Downloads, verifies and launches the installer. The download is only executed when
        /// its SHA-256 matches the checksum published with the release; UpdateService refuses
        /// otherwise and reports why here.
        /// </summary>
        private async void OnInstallUpdate(object sender, RoutedEventArgs e)
        {
            if (_pendingRelease == null) return;

            InstallUpdateButton.IsEnabled = false;
            UpdateProgress.Visibility = Visibility.Visible;
            UpdateProgress.Value = 0;

            try
            {
                var progress = new Progress<double>(p => UpdateProgress.Value = p);
                _downloadedInstaller = await Kil0bitSystemMonitor.Services.Update.UpdateService.DownloadAsync(
                    _pendingRelease, progress, msg => UpdateStatusText.Text = LocalizeUpdateStatus(msg));

                if (_downloadedInstaller == null)
                {
                    UpdateProgress.Visibility = Visibility.Collapsed;
                    InstallUpdateButton.IsEnabled = true;
                    return;
                }

                UpdateStatusText.Text = UiText.Tr("Starting the installer\u2026 approve the Windows prompt to continue.");
                if (Kil0bitSystemMonitor.Services.Update.UpdateService.LaunchInstaller(_downloadedInstaller))
                {
                    Kil0bitSystemMonitor.Services.Update.UpdateNotifier.Clear();
                }
                else
                {
                    UpdateStatusText.Text = UiText.Tr("The installer did not start. It is saved in your temp folder.");
                    InstallUpdateButton.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                Kil0bitSystemMonitor.Services.DiagnosticsLog.Error("update", "Install failed", ex);
                UpdateStatusText.Text = UiText.Tr("Update failed \u2014 see the diagnostics log.");
                InstallUpdateButton.IsEnabled = true;
            }
        }

        private void OnSkipUpdate(object sender, RoutedEventArgs e)
        {
            if (_pendingRelease == null) return;
            Kil0bitSystemMonitor.Services.Update.UpdateNotifier.Skip(_config.Config, _pendingRelease.TagName);
            _config.SaveConfig();
            UpdateActionPanel.Visibility = Visibility.Collapsed;
            UpdateStatusText.Text = UiText.Format("Skipped {0}. It will not be announced again.", _pendingRelease.TagName);
        }

        private static string LocalizeUpdateStatus(string message)
        {
            const string downloading = "Downloading ";
            if (message.StartsWith(downloading, StringComparison.Ordinal) && message.EndsWith("\u2026", StringComparison.Ordinal))
                return UiText.Format("Downloading {0}\u2026", message[downloading.Length..^1]);

            const string returned = "GitHub returned ";
            if (message.StartsWith(returned, StringComparison.Ordinal))
                return UiText.Format("GitHub returned {0}", message[returned.Length..]);

            return UiText.Tr(message);
        }

        private void OnOpenReleases(object sender, RoutedEventArgs e)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Kil0bitSystemMonitor.Services.Update.UpdateService.ReleasesPage) { UseShellExecute = true });
            }
            catch { }
        }


        // ---- Diagnostics ---------------------------------------------------------------

        /// <summary>
        /// Guards the toggle handlers while the page is being populated. Assigning IsOn raises
        /// Toggled, which would otherwise write the value straight back and save the config on
        /// every page visit.
        /// </summary>
        private bool _loadingDiagnostics;

        private void LoadDiagnosticsSettings()
        {
            var config = _config?.Config;
            if (config == null) return;

            _loadingDiagnostics = true;
            try
            {
                SlowdownRecordingToggle.IsOn = config.SlowdownRecording;
                SlowdownAutoCaptureToggle.IsOn = config.SlowdownAutoCapture;
                AlertsToggle.IsOn = config.AlertsEnabled;
                ShowBatteryToggle.IsOn = config.ShowBattery;
                WatchOrphansToggle.IsOn = config.WatchOrphanedSearches;
                WatchHandleLeaksToggle.IsOn = config.WatchHandleLeaks;
                SlowdownWindowSlider.Value = config.SlowdownWindowSeconds;
                UpdateSlowdownWindowText(config.SlowdownWindowSeconds);
                UpdateAlertRulesText(config);
                UpdateBatteryModuleText();
            }
            finally { _loadingDiagnostics = false; }
        }

        private void UpdateSlowdownWindowText(int seconds)
        {
            SlowdownWindowText.Text = seconds < 120
                ? UiText.Format("{0} seconds", seconds)
                : UiText.Format("{0} minutes", seconds / 60);
        }

        private void UpdateAlertRulesText(Kil0bitSystemMonitor.Models.AppConfig config)
        {
            var rules = Kil0bitSystemMonitor.Services.Diagnostics.AlertRuleSettings.Parse(config.AlertRules);
            var on = new System.Collections.Generic.List<string>();
            foreach (var rule in rules)
            {
                if (!rule.Enabled) continue;
                on.Add(UiText.Format("{0} {1} {2} for {3} s",
                    UiText.Tr(rule.Label),
                    UiText.Tr(rule.Above ? "above" : "below"),
                    rule.ThresholdText,
                    rule.SustainSeconds));
            }

            AlertRulesText.Text = on.Count == 0
                ? UiText.Tr("No rules are switched on. Choose which readings matter in the Diagnostics window.")
                : UiText.Format("Watching: {0}. Edit these in the Diagnostics window.", string.Join("; ", on));
        }

        private void UpdateBatteryModuleText()
        {
            BatteryModuleText.Text = Kil0bitSystemMonitor.Services.Diagnostics.BatteryMonitor.HasBattery()
                ? UiText.Tr("Shows charge beside the other modules, with the label reading CHG while it fills.")
                : UiText.Tr("This machine has no battery, so the module stays hidden whatever this is set to.");
        }

        private void OnDiagnosticsToggle(object sender, RoutedEventArgs e)
        {
            if (_loadingDiagnostics) return;
            var config = _config?.Config;
            if (config == null) return;

            config.SlowdownRecording = SlowdownRecordingToggle.IsOn;
            config.SlowdownAutoCapture = SlowdownAutoCaptureToggle.IsOn;
            config.AlertsEnabled = AlertsToggle.IsOn;
            config.ShowBattery = ShowBatteryToggle.IsOn;
            config.WatchOrphanedSearches = WatchOrphansToggle.IsOn;
            config.WatchHandleLeaks = WatchHandleLeaksToggle.IsOn;
            _config?.SaveConfig();
            App.ApplyDiagnosticsSettings();
        }

        private void OnSlowdownWindowChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loadingDiagnostics) return;
            var config = _config?.Config;
            if (config == null) return;

            config.SlowdownWindowSeconds = (int)e.NewValue;
            UpdateSlowdownWindowText(config.SlowdownWindowSeconds);
            _config?.SaveConfig();
            App.ApplyDiagnosticsSettings();
        }

        private void OnOpenDiagnosticsWindow(object sender, RoutedEventArgs e) =>
            DiagnosticsWindow.ShowDiagnostics();

        private void OnOpenDiagnosticsFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Kil0bitSystemMonitor.Services.DiagnosticsLog.DataDir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Kil0bitSystemMonitor.Services.DiagnosticsLog.DataDir) { UseShellExecute = true });
            }
            catch { }
        }


        // ---- Taskbar colours -------------------------------------------------------------

        private bool _loadingOverlayTheme;

        private void LoadOverlayTheme()
        {
            var config = _config?.Config;
            if (config == null) return;

            _loadingOverlayTheme = true;
            try
            {
                string want = config.OverlayTheme ?? "Auto";
                foreach (var item in OverlayThemeCombo.Items)
                {
                    if (item is System.Windows.Controls.ComboBoxItem ci &&
                        string.Equals(ci.Tag as string, want, StringComparison.OrdinalIgnoreCase))
                    {
                        OverlayThemeCombo.SelectedItem = ci;
                        break;
                    }
                }
                if (OverlayThemeCombo.SelectedItem == null) OverlayThemeCombo.SelectedIndex = 0;
                UpdateOverlayThemeHint();
            }
            finally { _loadingOverlayTheme = false; }
        }

        private void UpdateOverlayThemeHint()
        {
            bool light = Kil0bitSystemMonitor.Helpers.TaskbarTheme.Read()
                         == Kil0bitSystemMonitor.Helpers.TaskbarAppearance.Light;

            OverlayThemeHint.Text = UiText.Format(
                "The overlay draws straight onto the taskbar, so it needs ink that shows against it. Windows is currently using a {0} taskbar. Colours you have customised yourself are never overridden.",
                UiText.Tr(light ? "light" : "dark"));
        }

        /// <summary>Refreshes generated labels after a live language change without touching draft fields.</summary>
        internal void RefreshLocalizedSettingsText()
        {
            RefreshPadVault();
            RemoteDisplayPanel.Refresh();
            BackupSettingsPanel.Refresh();
            LoadCaptureSettings();
            if (_config?.Config is not { } config) return;

            UpdateSlowdownWindowText(config.SlowdownWindowSeconds);
            UpdateAlertRulesText(config);
            UpdateBatteryModuleText();
            UpdateOverlayThemeHint();
            if (SaveMeetingServicesButton.IsEnabled)
                MeetingServicesStatus.Text = DescribeMeetingReadinessForDisplay(config);
        }

        private void OnOverlayThemeChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_loadingOverlayTheme) return;
            var config = _config?.Config;
            if (config == null) return;

            if (OverlayThemeCombo.SelectedItem is System.Windows.Controls.ComboBoxItem ci &&
                ci.Tag is string tag)
            {
                config.OverlayTheme = tag;
                _config?.SaveConfig();
                UpdateOverlayThemeHint();
            }
        }

    }
}
