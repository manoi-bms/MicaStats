using System;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Kil0bitSystemMonitor.Capture;
using Kil0bitSystemMonitor.Models;

namespace Kil0bitSystemMonitor.Services.Capture
{
    /// <summary>
    /// Runs a capture end to end: optional delay, grab the pixels, then hand off to the editor
    /// or complete silently (copy / auto-save) according to settings.
    ///
    /// <para>
    /// One capture at a time. Two selector overlays fighting over the screen would be
    /// unrecoverable for the user, and a hotkey held down would otherwise start a new capture
    /// on every auto-repeat.
    /// </para>
    /// </summary>
    public static class CaptureService
    {
        private static bool _busy;

        /// <summary>Raised after a capture completes, with the saved path (null when not saved).</summary>
        public static event Action<string?>? Completed;

        public static bool IsBusy => _busy;

        /// <summary>Starts a capture on the UI thread. Safe to call from a hotkey handler.</summary>
        /// <summary>
        /// Queues a capture on the UI thread.
        /// </summary>
        /// <param name="fromMenu">
        /// True when the user picked this from a popup menu. The menu is logically closed by
        /// now but its pixels are still fading off the screen, so the grab has to wait for it
        /// or the picture contains the menu that asked for it.
        /// </param>
        public static void Start(CaptureMode mode, AppConfig? config, Dispatcher dispatcher,
                                 bool fromMenu = false)
        {
            if (dispatcher == null) return;
            dispatcher.BeginInvoke(new Action(() => Run(mode, config, fromMenu)));
        }

        /// <summary>Runs a capture. Must be called on the UI thread.</summary>
        public static void Run(CaptureMode mode, AppConfig? config, bool fromMenu = false)
        {
            if (_busy) return;
            _busy = true;
            try
            {
                var settings = CaptureSettings.From(config);

                // Before anything else: a menu that was just dismissed is still on screen.
                if (fromMenu) CaptureSettle.WaitForMenusToClose();

                if (settings.DelaySeconds > 0) WaitPumping(settings.DelaySeconds);

                var (image, note) = Grab(mode, settings);
                if (image == null)
                {
                    // Cancelling the selector is a normal outcome, not a failure.
                    return;
                }

                DiagnosticsLog.Log("capture", $"{mode} capture {image.PixelWidth}x{image.PixelHeight}");

                if (mode == CaptureMode.Ocr)
                {
                    if (settings.OpenEditor)
                    {
                        var editor = new CaptureEditorWindow(image, settings, note, autoStartOcr: true);
                        editor.Show();
                        editor.Activate();
                    }
                    else
                    {
                        _ = FinishOcrHeadlessAsync(image, settings, config, Dispatcher.CurrentDispatcher);
                    }
                    return;
                }

                if (settings.OpenEditor)
                {
                    var editor = new CaptureEditorWindow(image, settings, note);
                    editor.Show();
                    editor.Activate();
                }
                else
                {
                    Finish(image, settings);
                }
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Error("capture", $"{mode} capture failed", ex);
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>
        /// Waits without freezing the UI. A plain Sleep would stop the message pump, so the
        /// menu the user is trying to photograph would never finish painting.
        /// </summary>
        private static void WaitPumping(int seconds)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(TimeSpan.FromSeconds(seconds), DispatcherPriority.Background,
                (s, e) =>
                {
                    if (s is DispatcherTimer t) t.Stop();
                    frame.Continue = false;
                }, Dispatcher.CurrentDispatcher);
            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        private static (BitmapSource? Image, string? Note) Grab(CaptureMode mode, CaptureSettings settings)
        {
            switch (mode)
            {
                case CaptureMode.Region:
                {
                    var picked = RegionSelectorWindow.Pick(settings.IncludeCursor);
                    if (picked == null) return (null, null);

                    // Crop the frozen frame rather than re-reading the screen: the result is then
                    // exactly the pixels the user saw while selecting.
                    var r = picked.Region;
                    var b = picked.DesktopBounds;
                    var crop = new System.Windows.Int32Rect(r.X - b.X, r.Y - b.Y, r.Width, r.Height);
                    var cropped = new CroppedBitmap(picked.FrozenDesktop, crop);
                    cropped.Freeze();
                    return (cropped, $"{r.Width}x{r.Height}");
                }

                case CaptureMode.ActiveWindow:
                {
                    var hwnd = ScreenCaptureEngine.ForegroundWindow();
                    var rect = ScreenCaptureEngine.GetWindowBounds(hwnd);
                    if (rect.IsEmpty) return (null, null);
                    // Keep it on screen: a maximised window reports bounds slightly outside.
                    rect = rect.Intersect(ScreenCaptureEngine.VirtualBounds());
                    return (ScreenCaptureEngine.CaptureRectSource(rect, settings.IncludeCursor), "window");
                }

                case CaptureMode.Screen:
                {
                    var monitors = ScreenCaptureEngine.GetMonitors();
                    var pos = GetCursorScreenPos();
                    var monitor = CaptureGeometry.MonitorAt(monitors, pos.X, pos.Y);
                    var rect = monitor?.Bounds ?? ScreenCaptureEngine.VirtualBounds();
                    return (ScreenCaptureEngine.CaptureRectSource(rect, settings.IncludeCursor), "screen");
                }

                case CaptureMode.Scrolling:
                    return GrabScrolling();

                case CaptureMode.Ocr:
                {
                    var picked = RegionSelectorWindow.Pick(includeCursor: false, hint: OcrHint);
                    if (picked == null) return (null, null);

                    var r = picked.Region;
                    var b = picked.DesktopBounds;
                    var crop = new System.Windows.Int32Rect(r.X - b.X, r.Y - b.Y, r.Width, r.Height);
                    var cropped = new CroppedBitmap(picked.FrozenDesktop, crop);
                    cropped.Freeze();
                    return (cropped, $"OCR {r.Width}x{r.Height}");
                }

                default:
                    return (ScreenCaptureEngine.CaptureRectSource(
                        ScreenCaptureEngine.VirtualBounds(), settings.IncludeCursor), "all screens");
            }
        }

        /// <summary>
        /// The picker's hint. A drag is the better pick: a click takes the whole window, title bar
        /// and panels included, and only side panels that stay put are left out of the join.
        /// </summary>
        internal const string ScrollingHint = "Drag around the part that scrolls (a click takes the whole window)   ·   Esc cancel";

        /// <summary>The picker's hint when extracting text with OCR.</summary>
        internal const string OcrHint = "Drag around text to extract   ·   Click a window or screen   ·   Enter accept   ·   Esc cancel";

        /// <summary>Areas narrower or shorter than this cannot be joined reliably (scrolling capture spec 2).</summary>
        private const int MinScrollingSide = 50;

        /// <summary>Shown beside an area refused for being too small (scrolling capture spec 2).</summary>
        internal static string TooSmallNotice => string.Create(CultureInfo.InvariantCulture,
            $"Pick a larger area: at least {MinScrollingSide} {(char)0x00D7} {MinScrollingSide} px");

        /// <summary>How long the too-small notice stays up.</summary>
        private const int NoticeMs = 2000;

        /// <summary>
        /// Time for the picker's pixels to leave the screen and the status card to paint before
        /// the first grab.
        /// </summary>
        private const int PickerClearMs = 150;

        /// <summary>
        /// Scrolling capture (scrolling capture spec 2-5): pick an area, then scroll it from the
        /// top to the bottom with the wheel and join the frames. The pointer is put back and the
        /// temporary Esc hotkey released however the run ends.
        /// </summary>
        private static (BitmapSource? Image, string? Note) GrabScrolling()
        {
            // Never the cursor: the frozen frame only guides the pick, and a pointer drawn into
            // the frames would repeat down the joined image.
            var picked = RegionSelectorWindow.Pick(false, hint: ScrollingHint);
            if (picked == null) return (null, null);

            var area = picked.Region;
            if (area.Width < MinScrollingSide || area.Height < MinScrollingSide)
            {
                DiagnosticsLog.Log("capture", string.Create(CultureInfo.InvariantCulture,
                    $"Scrolling capture refused: {area.Width}x{area.Height} is under {MinScrollingSide}x{MinScrollingSide}"));
                ScrollStatusWindow.Notice(area, TooSmallNotice, NoticeMs);
                return (null, null);
            }

            // Scrollbars grow with the monitor's scale; the joiner leaves a strip that wide out.
            var monitor = CaptureGeometry.MonitorAt(ScreenCaptureEngine.GetMonitors(),
                area.X + area.Width / 2, area.Y + area.Height / 2);
            var options = new ScrollCaptureOptions(Scale: monitor?.Scale ?? 1.0);

            bool cancelled = false;
            ScrollCaptureResult result;
            ScrollStatusWindow? card = null;
            try
            {
                card = ScrollStatusWindow.Open(area);
                if (!card.HoldEsc(() => cancelled = true))
                    DiagnosticsLog.Warn("capture",
                        "Esc is taken by another application; the scrolling capture stops only at the end of the page or a limit");

                CaptureSettle.Pump(PickerClearMs);

                using var target = new ScreenScrollTarget(area, CaptureSettle.Pump);
                result = new ScrollCaptureRun(target, CaptureSettle.Pump, () => cancelled, card.ShowProgress, options).Run();

                // Windows drops wheel input to an app running as administrator without a word.
                if (result.Stop == ScrollStop.Unscrollable && target.WindowMayBeElevated())
                    DiagnosticsLog.Warn("capture",
                        "Scrolling capture: nothing scrolled, and the window seems to belong to an app running as administrator; Windows does not deliver wheel input to it from MicaStats unless MicaStats runs as administrator too");
            }
            finally
            {
                if (card != null)
                {
                    card.ReleaseEsc();
                    card.Close();
                }
            }

            DiagnosticsLog.Log("capture", string.Create(CultureInfo.InvariantCulture,
                $"Scrolling capture: {result.Frames} frames, {result.Image?.Height ?? 0} px tall, stopped by {result.Stop}"));

            if (result.Image == null) return (null, null);
            return (ScreenCaptureEngine.ToBitmapSource(result.Image), ScrollNote(result.Stop, options));
        }

        /// <summary>
        /// The editor title's note for how a scrolling capture ended, with the limits of
        /// <paramref name="options"/> (the defaults when null); null when it reached the end or Esc stopped it.
        /// </summary>
        internal static string? ScrollNote(ScrollStop stop, ScrollCaptureOptions? options = null)
        {
            var o = options ?? new ScrollCaptureOptions();
            return stop switch
            {
                ScrollStop.Unscrollable => "Nothing scrolled in that area",
                ScrollStop.NoMatch or ScrollStop.SizeChanged => "Stopped: the view changed in a way MicaStats could not follow",
                ScrollStop.InputLost => "MicaStats could not send scrolling to that window",
                ScrollStop.MaxHeight => string.Create(CultureInfo.InvariantCulture, $"Stopped at the {o.MaxHeight:N0} px limit"),
                ScrollStop.MaxSteps => string.Create(CultureInfo.InvariantCulture, $"Stopped at the {o.MaxSteps:N0}-step limit"),
                _ => null,
            };
        }

        /// <summary>Copy and/or save without opening the editor.</summary>
        private static void Finish(BitmapSource image, CaptureSettings settings)
        {
            if (settings.CopyToClipboard) ScreenCaptureEngine.CopyToClipboard(image);

            string? saved = null;
            if (settings.AutoSave)
            {
                try
                {
                    Directory.CreateDirectory(settings.Folder);
                    string name = CaptureFileNamer.Format(settings.NameTemplate, DateTime.Now,
                        "capture", image.PixelWidth, image.PixelHeight);
                    saved = CaptureFileNamer.UniquePath(settings.Folder, name, settings.Format, File.Exists);
                    ScreenCaptureEngine.Save(image, saved, settings.Format, settings.JpegQuality);
                    DiagnosticsLog.Log("capture", "Saved to " + saved);
                }
                catch (Exception ex)
                {
                    saved = null;
                    DiagnosticsLog.Error("capture", "Auto-save failed", ex);
                }
            }

            Completed?.Invoke(saved);
        }

        private static async System.Threading.Tasks.Task FinishOcrHeadlessAsync(
            BitmapSource image, CaptureSettings settings, AppConfig? config, Dispatcher dispatcher)
        {
            try
            {
                var ocr = await ScreenOcrService.RecognizeAsync(image, settings.OcrLanguage, config).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(ocr.Text))
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        ScreenCaptureEngine.CopyTextToClipboard(ocr.Text);
                    });
                    DiagnosticsLog.Log("capture", $"Headless OCR copied {ocr.CharacterCount} chars ({ocr.LineCount} lines)");
                }
                else
                {
                    DiagnosticsLog.Log("capture", "Headless OCR found no visible text");
                }
                Completed?.Invoke(null);
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Error("capture", "Headless OCR failed", ex);
            }
        }

        private static (int X, int Y) GetCursorScreenPos()
        {
            try
            {
                if (Helpers.Win32Helper.GetCursorPos(out var p)) return (p.X, p.Y);
            }
            catch { }
            return (0, 0);
        }
    }
}
