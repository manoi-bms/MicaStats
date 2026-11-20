using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Kil0bitSystemMonitor.Capture;
using Kil0bitSystemMonitor.Controls;
using Kil0bitSystemMonitor.Helpers;
using Kil0bitSystemMonitor.Services;
using Kil0bitSystemMonitor.Services.Capture;
using Kil0bitSystemMonitor.Services.Localization;

using BitmapScalingMode = System.Windows.Media.BitmapScalingMode;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Windows.Point;
using RenderOptions = System.Windows.Media.RenderOptions;
using VisualTreeHelper = System.Windows.Media.VisualTreeHelper;

namespace Kil0bitSystemMonitor
{
    /// <summary>
    /// The annotation editor shown after a capture: mark up, redact, crop, then copy, save or
    /// pin.
    ///
    /// <para>
    /// The window owns no image state of its own — everything lives in the canvas's
    /// <see cref="AnnotationDocument"/>, and every action here is a thin call onto it. That keeps
    /// undo/redo correct by construction: there is exactly one place where state changes.
    /// </para>
    /// </summary>
    public partial class CaptureEditorWindow : Window
    {
        private readonly CaptureSettings _settings;
        private readonly bool _autoStartOcr;
        private ImgPoint _textAt;
        private string? _lastSavedPath;
        private CancellationTokenSource? _ocrCts;
        private bool _suppressOcrLanguageChange;
        private ScreenOcrResult? _lastOcrResult;

        internal ScreenOcrResult? CurrentOcrResult => _lastOcrResult;

        public CaptureEditorWindow(BitmapSource image, CaptureSettings settings, string? sourceNote = null, bool autoStartOcr = false)
        {
            InitializeComponent();
            _settings = settings ?? CaptureSettings.Defaults;
            _autoStartOcr = autoStartOcr;

            Canvas.Load(image);
            Canvas.DocumentChanged += UpdateStatus;
            Canvas.SelectionChanged += UpdateStatus;
            Canvas.TextRequested += BeginTextEntry;
            Canvas.OcrLineActivated += OnCanvasOcrLineActivated;
            Canvas.RedactStyle = _settings.RedactStyle;

            PopulateOcrLanguageCombo();
            Closed += (_, _) => { _ocrCts?.Cancel(); _ocrCts?.Dispose(); _ocrCts = null; };

            SourceInitialized += (s, e) =>
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                try
                {
                    int dark = 1;
                    Win32Helper.DwmSetWindowAttribute(hwnd, Win32Helper.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                }
                catch { }
            };

            // Fit on first layout, once the viewport actually has a size.
            ContentRendered += async (s, e) =>
            {
                ZoomOnOpen();
                UpdateStatus();
                if (_autoStartOcr)
                {
                    await OpenOcrDrawerAndScanAsync(autoCopyIfConfigured: _settings.CopyToClipboard);
                }
            };

            DpiChanged += (s, e) => OnDpiScaleChanged(e.OldDpi.DpiScaleX, e.NewDpi.DpiScaleX);
            ShowZoom(DpiScale);

            PreviewKeyDown += OnWindowKey;
            if (!string.IsNullOrEmpty(sourceNote)) Title = UiText.Format("MicaStats Capture — {0}", sourceNote);
        }

        /// <summary>The finished image, as it would be saved.</summary>
        public BitmapSource? Result => Canvas.Export();

        private void UpdateStatus()
        {
            var doc = Canvas.Document;
            if (doc == null) return;

            UndoButton.IsEnabled = doc.CanUndo;
            RedoButton.IsEnabled = doc.CanRedo;
            ApplyCropButton.IsEnabled = !Canvas.PendingCrop.IsEmpty;

            string size = $"{doc.Crop.Width} x {doc.Crop.Height}";
        string marks = UiText.Format(doc.Items.Count == 1 ? "{0} mark" : "{0} marks", doc.Items.Count);

            string hint = Canvas.Selected != null
            ? UiText.Tr("  ·  drag to move, handles to resize, Del to remove")
                : doc.Items.Count > 0 && Canvas.Tool == CaptureTool.Select
                ? UiText.Tr("  ·  click a mark to select it")
                    : "";

            StatusText.Text = _lastSavedPath != null
                ? $"{size}  ·  {marks}  ·  {UiText.Format("saved to {0}", _lastSavedPath)}"
                : $"{size}  ·  {marks}{hint}";
        }

        // ----- Toolbar -----------------------------------------------------------------------

        private void OnToolChecked(object sender, RoutedEventArgs e)
        {
            if (Canvas == null) return;
            Canvas.Tool =
                ReferenceEquals(sender, ToolRect) ? CaptureTool.Rectangle :
                ReferenceEquals(sender, ToolEllipse) ? CaptureTool.Ellipse :
                ReferenceEquals(sender, ToolLine) ? CaptureTool.Line :
                ReferenceEquals(sender, ToolPen) ? CaptureTool.Pen :
                ReferenceEquals(sender, ToolHighlight) ? CaptureTool.Highlighter :
                ReferenceEquals(sender, ToolText) ? CaptureTool.Text :
                ReferenceEquals(sender, ToolStep) ? CaptureTool.Step :
                ReferenceEquals(sender, ToolRedact) ? CaptureTool.Redact :
                ReferenceEquals(sender, ToolCrop) ? CaptureTool.Crop :
                ReferenceEquals(sender, ToolSelect) ? CaptureTool.Select :
                CaptureTool.Arrow;
        }

        private void OnColourChecked(object sender, RoutedEventArgs e)
        {
            if (Canvas != null && (sender as FrameworkElement)?.Tag is string hex)
            {
                Canvas.ColorHex = hex;
                Canvas.ApplyStyleToSelected(colorHex: hex);
            }
        }

        private void OnThicknessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (Canvas != null)
            {
                Canvas.Thickness = e.NewValue;
                Canvas.ApplyStyleToSelected(thickness: e.NewValue);
            }
        }

        private void OnRedactStyleChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Canvas == null) return;
            Canvas.RedactStyle = RedactStyleBox.SelectedIndex switch
            {
                1 => RedactStyle.Blur,
                2 => RedactStyle.Solid,
                _ => RedactStyle.Pixelate,
            };
            Canvas.ApplyStyleToSelected(redactStyle: Canvas.RedactStyle);
        }

        // ----- Text entry --------------------------------------------------------------------

        private void BeginTextEntry(ImgPoint at, Point dip)
        {
            _textAt = at;
            var origin = Canvas.TranslatePoint(dip, TextLayer);
            System.Windows.Controls.Canvas.SetLeft(TextEntry, origin.X);
            System.Windows.Controls.Canvas.SetTop(TextEntry, origin.Y);
            TextEntry.Text = "";
            TextEntry.Visibility = Visibility.Visible;
            TextEntry.Focus();
        }

        private void OnTextEntryKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitTextEntry();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                TextEntry.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
        }

        private void OnTextEntryLostFocus(object sender, RoutedEventArgs e) => CommitTextEntry();

        private void CommitTextEntry()
        {
            if (TextEntry.Visibility != Visibility.Visible) return;
            TextEntry.Visibility = Visibility.Collapsed;
            Canvas.CommitText(_textAt, TextEntry.Text);
        }

        // ----- Actions -----------------------------------------------------------------------

        private void OnUndo(object sender, RoutedEventArgs e) => Canvas.Undo();
        private void OnRedo(object sender, RoutedEventArgs e) => Canvas.Redo();
        private void OnClear(object sender, RoutedEventArgs e) => Canvas.ClearAll();
        private void OnApplyCrop(object sender, RoutedEventArgs e) => Canvas.ApplyPendingCrop();
        private void OnResetCrop(object sender, RoutedEventArgs e) => Canvas.ResetCrop();

        private void OnCopy(object sender, RoutedEventArgs e)
        {
            var img = Canvas.Export();
            if (img == null) return;
            StatusText.Text = ScreenCaptureEngine.CopyToClipboard(img)
            ? UiText.Tr("Copied to clipboard")
            : UiText.Tr("Clipboard is busy — try again");
        }

        private void OnSave(object sender, RoutedEventArgs e)
        {
            var img = Canvas.Export();
            if (img == null) return;
            try
            {
                string dir = _settings.Folder;
                Directory.CreateDirectory(dir);
                string name = CaptureFileNamer.Format(_settings.NameTemplate, DateTime.Now,
                    "capture", img.PixelWidth, img.PixelHeight);
                string path = CaptureFileNamer.UniquePath(dir, name, _settings.Format, File.Exists);

                ScreenCaptureEngine.Save(img, path, _settings.Format, _settings.JpegQuality);
                _lastSavedPath = path;
                DiagnosticsLog.Log("capture", $"Saved {img.PixelWidth}x{img.PixelHeight} to {path}");
                UpdateStatus();
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Error("capture", "Save failed", ex);
            StatusText.Text = UiText.Tr("Could not save — see the diagnostics log");
            }
        }

        private void OnSaveAs(object sender, RoutedEventArgs e)
        {
            var img = Canvas.Export();
            if (img == null) return;

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "PNG image (*.png)|*.png|JPEG image (*.jpg)|*.jpg",
                FilterIndex = _settings.Format == CaptureFormat.Jpeg ? 2 : 1,
                InitialDirectory = Directory.Exists(_settings.Folder) ? _settings.Folder : "",
                FileName = CaptureFileNamer.Format(_settings.NameTemplate, DateTime.Now,
                    "capture", img.PixelWidth, img.PixelHeight),
            };
            if (dialog.ShowDialog(this) != true) return;

            try
            {
                var format = dialog.FilterIndex == 2 ? CaptureFormat.Jpeg : CaptureFormat.Png;
                ScreenCaptureEngine.Save(img, dialog.FileName, format, _settings.JpegQuality);
                _lastSavedPath = dialog.FileName;
                UpdateStatus();
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Error("capture", "Save-as failed", ex);
            StatusText.Text = UiText.Tr("Could not save — see the diagnostics log");
            }
        }

        private void OnPin(object sender, RoutedEventArgs e)
        {
            var img = Canvas.Export();
            if (img == null) return;
            PinnedCaptureWindow.Pin(img);
        }

        private void OnOpenFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(_settings.Folder);
                if (_lastSavedPath != null && File.Exists(_lastSavedPath))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastSavedPath}\"") { UseShellExecute = true });
                else
                    Process.Start(new ProcessStartInfo(_settings.Folder) { UseShellExecute = true });
            }
            catch { }
        }

        // ----- Zoom --------------------------------------------------------------------------

        // The arithmetic is EditorZoom's and the scrolling is CanvasZoom's; this only says which
        // gesture means what.

        /// <summary>
        /// Stands in for the display's scaling in tests: an unshown window is on no display, and
        /// a test must not depend on the one the machine happens to have.
        /// </summary>
        internal double? DpiScaleOverride { get; set; }

        /// <summary>
        /// Screen pixels per device-independent unit where the canvas is shown. A capture is made
        /// of screen pixels, so this turns the canvas's zoom into the percent on the zoom bar:
        /// 100% is one image pixel per screen pixel.
        /// </summary>
        private double DpiScale => DpiScaleOverride ?? VisualTreeHelper.GetDpi(Canvas).DpiScaleX;

        /// <summary>
        /// Brings what depends on the zoom in line with it: the percent on the zoom bar, and how
        /// the image is drawn. Magnified far enough to look at single pixels they are drawn as
        /// sharp squares; below that WPF's default smoothing is kept, which is cheap (the app
        /// draws in software, and a 20,000 px capture must stay fast). Only the screen is
        /// affected: the export draws the image at its own size, where no scaling happens.
        /// </summary>
        private void ShowZoom(double dpiScale)
        {
            ZoomText.Text = EditorZoom.Percent(Canvas.Zoom, dpiScale).ToString(CultureInfo.InvariantCulture) + "%";
            RenderOptions.SetBitmapScalingMode(Canvas, EditorZoom.Pixelated(Canvas.Zoom, dpiScale)
                ? BitmapScalingMode.NearestNeighbor
                : BitmapScalingMode.Unspecified);
        }

        private void ZoomTo(double zoom, Point anchorInScroller)
        {
            CanvasZoom.ZoomAt(Scroller, Canvas, zoom, anchorInScroller);
            ShowZoom(DpiScale);
        }

        /// <summary>Steps in (positive) or out (negative) around the middle of the view.</summary>
        private void ZoomStep(int steps)
            => ZoomTo(EditorZoom.Stepped(Canvas.Zoom, steps, DpiScale), CanvasZoom.ViewportCentre(Scroller));

        private void ZoomActualSize()
            => ZoomTo(EditorZoom.ActualSize(DpiScale), CanvasZoom.ViewportCentre(Scroller));

        /// <summary>Fits the whole crop in the view with a little room around it, never past actual size.</summary>
        private void ZoomFit()
        {
            var crop = Canvas.Document?.Crop ?? default;
            double fit = EditorZoom.Fit(Canvas.Zoom, crop.Width, crop.Height,
                Scroller.ViewportWidth - 40, Scroller.ViewportHeight - 40, DpiScale);
            ZoomTo(fit, CanvasZoom.ViewportCentre(Scroller));
        }

        /// <summary>
        /// The zoom a capture opens at: the whole image, unless it is a tall strip that would be
        /// too small to read, which opens fitted to its width and is read from the top. The view
        /// is left at the top, not anchored on its middle like the other zooms.
        /// </summary>
        internal void ZoomOnOpen()
        {
            var crop = Canvas.Document?.Crop ?? default;
            Canvas.SetZoom(EditorZoom.Open(Canvas.Zoom, crop.Width, crop.Height,
                Scroller.ViewportWidth - 40, Scroller.ViewportHeight - 40, DpiScale));
            Scroller.ScrollToHome();
            ShowZoom(DpiScale);
        }

        /// <summary>
        /// The window moved to a display with another scaling. The zoom is rescaled so the percent
        /// stays what it was: 100% is still one image pixel per screen pixel, and still sharp.
        /// The scales come from the event, because while it is raised the canvas has not been
        /// given the new one yet.
        /// </summary>
        internal void OnDpiScaleChanged(double oldScale, double newScale)
        {
            // A text annotation being typed sits in a box placed once, over the canvas as it was.
            // Rescaling moves the image under it, so the text is committed where it was started.
            CommitTextEntry();

            CanvasZoom.ZoomAt(Scroller, Canvas, EditorZoom.Rescaled(Canvas.Zoom, oldScale, newScale),
                CanvasZoom.ViewportCentre(Scroller));
            ShowZoom(newScale);
        }

        /// <summary>
        /// Ctrl+wheel zooms around the pointer. Returns whether the wheel was taken; without Ctrl
        /// it is not, and scrolls as usual.
        /// </summary>
        internal bool WheelZoom(ModifierKeys modifiers, int delta, Point atInScroller)
        {
            if ((modifiers & ModifierKeys.Control) == 0) return false;

            // While a text annotation is being typed its box sits at a fixed place over the
            // canvas, so the image must not move under it. The wheel is taken and nothing is
            // done: left to the scroller, Ctrl+wheel would scroll the image like a plain wheel.
            if (TextEntry.Visibility == Visibility.Visible) return true;

            ZoomTo(EditorZoom.Wheel(Canvas.Zoom, delta, DpiScale), atInScroller);
            return true;
        }

        private void OnScrollerWheel(object sender, MouseWheelEventArgs e)
        {
            if (WheelZoom(Keyboard.Modifiers, e.Delta, e.GetPosition(Scroller))) e.Handled = true;
        }

        /// <summary>
        /// The zoom shortcuts, around the middle of the view: Ctrl with "+" or "=" and the numpad
        /// "+" steps in, Ctrl with "-" steps out, Ctrl+0 shows actual size. Shift is not looked
        /// at, so Ctrl and "+" (Shift and "=" on a US layout) zooms in like Ctrl and "=" does.
        /// With Alt held it is not a zoom shortcut: AltGr reports as Ctrl+Alt, and AltGr with
        /// "=" or "-" types a character on some layouts. Returns whether the key was one of them.
        /// </summary>
        internal bool KeyZoom(ModifierKeys modifiers, Key key)
        {
            if ((modifiers & ModifierKeys.Control) == 0 || (modifiers & ModifierKeys.Alt) != 0) return false;

            switch (key)
            {
                case Key.OemPlus:
                case Key.Add: ZoomStep(+1); return true;
                case Key.OemMinus:
                case Key.Subtract: ZoomStep(-1); return true;
                case Key.D0:
                case Key.NumPad0: ZoomActualSize(); return true;
                default: return false;
            }
        }

        private void OnZoomOut(object sender, RoutedEventArgs e) => ZoomStep(-1);
        private void OnZoomIn(object sender, RoutedEventArgs e) => ZoomStep(+1);
        private void OnZoomActual(object sender, RoutedEventArgs e) => ZoomActualSize();
        private void OnZoomFit(object sender, RoutedEventArgs e) => ZoomFit();

        // ----- OCR Drawer --------------------------------------------------------------------

        private void PopulateOcrLanguageCombo()
        {
            _suppressOcrLanguageChange = true;
            try
            {
                var options = ScreenOcrService.GetLanguageOptions();
                OcrLanguageCombo.ItemsSource = options;
                string preferred = _settings.OcrLanguage ?? string.Empty;
                var match = options.FirstOrDefault(o => string.Equals(o.Tag, preferred, StringComparison.OrdinalIgnoreCase))
                    ?? options[0];
                OcrLanguageCombo.SelectedItem = match;
            }
            finally
            {
                _suppressOcrLanguageChange = false;
            }
        }

        private string SelectedOcrLanguageTag =>
            (OcrLanguageCombo.SelectedItem as OcrLanguageOption)?.Tag ?? _settings.OcrLanguage ?? string.Empty;

        internal void ShowOcrDrawer()
        {
            if (OcrDrawer.Visibility == Visibility.Visible) return;
            OcrDrawerColumn.Width = new GridLength(340);
            OcrDrawerColumn.MinWidth = 240;
            OcrDrawerColumn.MaxWidth = 560;
            OcrSplitter.Visibility = Visibility.Visible;
            OcrDrawer.Visibility = Visibility.Visible;
            Canvas.ShowOcrBoxes = OcrHighlightBoxesCheck.IsChecked == true;
        }

        internal void CloseOcrDrawer()
        {
            _ocrCts?.Cancel();
            OcrDrawer.Visibility = Visibility.Collapsed;
            OcrSplitter.Visibility = Visibility.Collapsed;
            OcrDrawerColumn.MinWidth = 0;
            OcrDrawerColumn.MaxWidth = double.PositiveInfinity;
            OcrDrawerColumn.Width = new GridLength(0);
            Canvas.SetOcrOverlay(null, default);
            Canvas.Focus();
        }

        internal async Task<ScreenOcrResult?> OpenOcrDrawerAndScanAsync(bool autoCopyIfConfigured = false)
        {
            ShowOcrDrawer();
            ToolSelect.IsChecked = true;
            return await RunOcrAsync(autoCopyIfConfigured);
        }

        internal async Task<ScreenOcrResult?> RunOcrAsync(bool autoCopyToClipboard = false)
        {
            var exported = Canvas.Export();
            var cropOrigin = Canvas.Document?.Crop ?? default;
            if (exported == null) return null;

            _ocrCts?.Cancel();
            _ocrCts?.Dispose();
            var cts = new CancellationTokenSource();
            _ocrCts = cts;

            OcrBusyBar.Visibility = Visibility.Visible;
            OcrRescanButton.IsEnabled = false;
            OcrStatsBadge.Text = UiText.Tr("Scanning…");

            try
            {
                string tag = SelectedOcrLanguageTag;
                var result = await ScreenOcrService.RecognizeAsync(
                    exported,
                    tag,
                    App.ConfigService?.Config,
                    cancellationToken: cts.Token);

                if (cts.IsCancellationRequested) return null;

                _lastOcrResult = result;
                OcrResultTextBox.Text = result.Text;
                Canvas.SetOcrOverlay(result.Lines, cropOrigin);
                Canvas.ShowOcrBoxes = OcrHighlightBoxesCheck.IsChecked == true;
                UpdateOcrStatsAndNotices(result);

                if (autoCopyToClipboard && !string.IsNullOrWhiteSpace(result.Text))
                {
                    bool copied = ScreenCaptureEngine.CopyTextToClipboard(result.Text);
                    StatusText.Text = copied
                        ? UiText.Format("Extracted {0} lines ({1} chars) — copied to clipboard", result.LineCount, result.CharacterCount)
                        : UiText.Format("Extracted {0} lines ({1} chars)", result.LineCount, result.CharacterCount);
                }
                else if (!string.IsNullOrWhiteSpace(result.Text))
                {
                    StatusText.Text = UiText.Format("Extracted {0} lines ({1} chars) · {2}", result.LineCount, result.CharacterCount, result.EngineLabel);
                }
                else
                {
                    StatusText.Text = UiText.Tr("No visible text detected in capture");
                }

                return result;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Error("capture", "OCR extraction failed", ex);
                OcrStatsBadge.Text = UiText.Tr("Failed");
                OcrNoticeText.Text = ex.Message;
                OcrNoticeBanner.Visibility = Visibility.Visible;
                return null;
            }
            finally
            {
                if (ReferenceEquals(_ocrCts, cts))
                {
                    OcrBusyBar.Visibility = Visibility.Collapsed;
                    OcrRescanButton.IsEnabled = true;
                }
            }
        }

        private void UpdateOcrStatsAndNotices(ScreenOcrResult result)
        {
            UpdateOcrTextBadge();

            OcrLanguageSettingsButton.Visibility = Visibility.Collapsed;
            OcrOpenCaptureSettingsButton.Visibility = Visibility.Collapsed;
            OcrOpenAiSettingsButton.Visibility = Visibility.Collapsed;

            bool isCustomApi = string.Equals(result.LanguageTag, OcrLanguageOption.CustomApiTag, StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(result.Warning))
            {
                OcrNoticeText.Text = result.Warning;
                OcrOpenAiSettingsButton.Visibility = result.UsedAiVision ? Visibility.Visible : Visibility.Collapsed;
                OcrOpenCaptureSettingsButton.Visibility = isCustomApi ? Visibility.Visible : Visibility.Collapsed;
                OcrLanguageSettingsButton.Visibility = (!result.UsedAiVision && !isCustomApi) ? Visibility.Visible : Visibility.Collapsed;
                OcrNoticeBanner.Visibility = Visibility.Visible;
                return;
            }

            // Helpful proactive tip when using Windows OCR on a machine without the Thai Windows OCR pack installed while UI language is Thai.
            if (!result.UsedAiVision &&
                !isCustomApi &&
                string.Equals(UiText.Language, "th", StringComparison.OrdinalIgnoreCase) &&
                !ScreenOcrService.GetInstalledWindowsLanguageTags().Any(t => t.StartsWith("th", StringComparison.OrdinalIgnoreCase)))
            {
                OcrNoticeText.Text = UiText.Tr("Windows Thai OCR pack is not installed. Add Thai in Windows Language Settings, or choose Custom OCR API / AI Vision above.");
                OcrLanguageSettingsButton.Visibility = Visibility.Visible;
                OcrOpenCaptureSettingsButton.Visibility = Visibility.Visible;
                OcrNoticeBanner.Visibility = Visibility.Visible;
                return;
            }

            OcrNoticeBanner.Visibility = Visibility.Collapsed;
        }

        private void UpdateOcrTextBadge()
        {
            string current = OcrResultTextBox.Text ?? string.Empty;
            OcrEmptyText.Visibility = string.IsNullOrWhiteSpace(current) && OcrBusyBar.Visibility != Visibility.Visible
                ? Visibility.Visible
                : Visibility.Collapsed;

            OcrCopyTextButton.IsEnabled = current.Length > 0;
            OcrOpenInPadButton.IsEnabled = current.Length > 0;

            if (current.Length == 0)
            {
                OcrStatsBadge.Text = UiText.Tr("0 chars");
                return;
            }

            int lines = 1;
            for (int i = 0; i < current.Length; i++)
            {
                if (current[i] == '\n') lines++;
            }
            OcrStatsBadge.Text = UiText.Format("{0} lines · {1} chars", lines, current.Length);
        }

        private void OnCanvasOcrLineActivated(int lineIndex)
        {
            if (_lastOcrResult == null || lineIndex < 0 || lineIndex >= _lastOcrResult.Lines.Count)
                return;

            var line = _lastOcrResult.Lines[lineIndex];
            string boxText = OcrResultTextBox.Text ?? string.Empty;

            if (line.CharOffset >= 0 && line.CharOffset + line.CharLength <= boxText.Length &&
                string.Equals(boxText.Substring(line.CharOffset, line.CharLength), line.Text, StringComparison.Ordinal))
            {
                OcrResultTextBox.Focus();
                OcrResultTextBox.Select(line.CharOffset, line.CharLength);
                int lineNumber = OcrResultTextBox.GetLineIndexFromCharacterIndex(line.CharOffset);
                if (lineNumber >= 0) OcrResultTextBox.ScrollToLine(lineNumber);
            }
            else
            {
                int found = boxText.IndexOf(line.Text, StringComparison.Ordinal);
                if (found >= 0)
                {
                    OcrResultTextBox.Focus();
                    OcrResultTextBox.Select(found, line.Text.Length);
                }
            }
        }

        private async void OnToggleOcr(object sender, RoutedEventArgs e)
        {
            if (OcrDrawer.Visibility == Visibility.Visible)
            {
                CloseOcrDrawer();
                return;
            }

            await OpenOcrDrawerAndScanAsync(autoCopyIfConfigured: false);
        }

        private void OnCloseOcrDrawer(object sender, RoutedEventArgs e) => CloseOcrDrawer();

        private async void OnRescanOcr(object sender, RoutedEventArgs e) => await RunOcrAsync(autoCopyToClipboard: false);

        private async void OnOcrLanguageChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressOcrLanguageChange || OcrDrawer.Visibility != Visibility.Visible) return;
            await RunOcrAsync(autoCopyToClipboard: false);
        }

        private void OnOcrHighlightToggled(object sender, RoutedEventArgs e)
        {
            if (Canvas != null)
                Canvas.ShowOcrBoxes = OcrHighlightBoxesCheck.IsChecked == true;
        }

        private void OnOcrResultTextChanged(object sender, TextChangedEventArgs e) => UpdateOcrTextBadge();

        private void OnCopyOcrText(object sender, RoutedEventArgs e)
        {
            string selected = OcrResultTextBox.SelectedText;
            string toCopy = !string.IsNullOrEmpty(selected) ? selected : OcrResultTextBox.Text;
            if (string.IsNullOrEmpty(toCopy)) return;

            StatusText.Text = ScreenCaptureEngine.CopyTextToClipboard(toCopy)
                ? UiText.Tr("Copied extracted text to clipboard")
                : UiText.Tr("Clipboard is busy — try again");
        }

        private void OnOpenOcrInPad(object sender, RoutedEventArgs e)
        {
            string text = OcrResultTextBox.Text;
            if (string.IsNullOrWhiteSpace(text)) return;
            App.OpenPadWithText(text);
            StatusText.Text = UiText.Tr("Opened extracted text in MicaPad");
        }

        private void OnOpenWindowsLanguageSettings(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true });
            }
            catch { }
        }

        private void OnOpenAiSettings(object sender, RoutedEventArgs e) => App.ShowSettingsSection("AI");

        private void OnOpenCaptureSettings(object sender, RoutedEventArgs e) => App.ShowSettingsSection("Capture");

        // ----- Keyboard ----------------------------------------------------------------------

        private void OnWindowKey(object sender, KeyEventArgs e)
        {
            // Never steal keys while the user is typing a text annotation or editing inside the OCR drawer.
            if (TextEntry.Visibility == Visibility.Visible) return;
            if (OcrResultTextBox.IsKeyboardFocusWithin || OcrLanguageCombo.IsKeyboardFocusWithin)
            {
                if (e.Key == Key.Escape)
                {
                    Canvas.Focus();
                    e.Handled = true;
                }
                return;
            }

            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            if (ctrl)
            {
                switch (e.Key)
                {
                    case Key.Z: Canvas.Undo(); e.Handled = true; return;
                    case Key.Y: Canvas.Redo(); e.Handled = true; return;
                    case Key.C: OnCopy(sender, e); e.Handled = true; return;
                    case Key.S: OnSave(sender, e); e.Handled = true; return;
                }
                if (KeyZoom(Keyboard.Modifiers, e.Key)) e.Handled = true;
                return;
            }

            // Editing the selected mark takes priority over tool shortcuts.
            if (e.Key == Key.Delete || e.Key == Key.Back)
            {
                if (Canvas.DeleteSelected()) e.Handled = true;
                return;
            }

            if (Canvas.Selected != null &&
                e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
                double dx = e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0;
                double dy = e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0;
                if (Canvas.NudgeSelected(dx, dy)) e.Handled = true;
                return;
            }

            switch (e.Key)
            {
                case Key.V: ToolSelect.IsChecked = true; break;
                case Key.A: ToolArrow.IsChecked = true; break;
                case Key.R: ToolRect.IsChecked = true; break;
                case Key.E: ToolEllipse.IsChecked = true; break;
                case Key.L: ToolLine.IsChecked = true; break;
                case Key.P: ToolPen.IsChecked = true; break;
                case Key.H: ToolHighlight.IsChecked = true; break;
                case Key.T: ToolText.IsChecked = true; break;
                case Key.N: ToolStep.IsChecked = true; break;
                case Key.B: ToolRedact.IsChecked = true; break;
                case Key.C: ToolCrop.IsChecked = true; break;
                case Key.O: OnToggleOcr(sender, e); break;
                case Key.Enter: Canvas.ApplyPendingCrop(); break;

                // Escape steps back one level: drop the selection first, close the OCR drawer if opened manually, or close the window.
                case Key.Escape:
                    if (Canvas.Selected != null) Canvas.ClearSelection();
                    else if (OcrDrawer.Visibility == Visibility.Visible && !_autoStartOcr) CloseOcrDrawer();
                    else Close();
                    break;
                default: return;
            }
            e.Handled = true;
        }
    }
}
