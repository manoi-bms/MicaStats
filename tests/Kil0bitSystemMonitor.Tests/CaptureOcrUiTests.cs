using System;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Capture;
using Xunit;

using Color = System.Drawing.Color;
using Font = System.Drawing.Font;
using FontStyle = System.Drawing.FontStyle;

namespace Kil0bitSystemMonitor.Tests;

public sealed class CaptureOcrUiTests
{
    private static BitmapSource RenderTwoLineCapture()
    {
        using var bmp = new Bitmap(620, 220, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Segoe UI", 22f, FontStyle.Regular);
            g.DrawString("Public Header 2026", font, Brushes.Black, 28f, 28f);
            g.DrawString("SecretToken9999", font, Brushes.Black, 28f, 125f);
        }

        return ScreenCaptureEngine.ToBitmapSource(bmp);
    }

    [Fact]
    public void ocr_hotkey_defaults_to_ctrl_shift_5_and_joins_capture_hotkey_plan()
    {
        var cfg = new AppConfig { CaptureHotkeysEnabled = true, PadHotkey = "", AiAssistantEnabled = false };
        Assert.Equal("Ctrl+Shift+5", cfg.CaptureHotkeyOcr);
        Assert.True(HotkeyParser.TryParse(cfg.CaptureHotkeyOcr, out var mods, out uint vk));
        Assert.Equal(HotkeyModifiers.Control | HotkeyModifiers.Shift, mods);
        Assert.Equal((uint)'5', vk);

        var plan = CaptureHotkeys.Plan(cfg);
        var ocrEntry = Assert.Single(plan, p => p.Target == HotkeyTarget.CaptureOcr);
        Assert.Equal("Ctrl+Shift+5", ocrEntry.Spec);
        Assert.Equal("Ocr", ocrEntry.Label);

        cfg.CaptureHotkeysEnabled = false;
        Assert.DoesNotContain(CaptureHotkeys.Plan(cfg), p => p.Target == HotkeyTarget.CaptureOcr);
    }

    [Fact]
    public Task capture_editor_ocr_drawer_extracts_text_honours_redactions_and_selects_clicked_line() =>
        UiThread.RunAsync(async () =>
        {
            if (ScreenOcrService.GetInstalledWindowsLanguageTags().Count == 0)
                return;

            var image = RenderTwoLineCapture();
            var settings = new CaptureSettings { OcrLanguage = "en-US", CopyToClipboard = false };
            var editor = new CaptureEditorWindow(image, settings, "OCR test");
            try
            {
                Assert.Equal(Visibility.Collapsed, editor.OcrDrawer.Visibility);

                var initial = await editor.OpenOcrDrawerAndScanAsync(autoCopyIfConfigured: false);
                Assert.NotNull(initial);
                Assert.Equal(Visibility.Visible, editor.OcrDrawer.Visibility);
                Assert.Contains("Public", editor.OcrResultTextBox.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("SecretToken9999", editor.OcrResultTextBox.Text, StringComparison.OrdinalIgnoreCase);
                Assert.NotNull(editor.Canvas.OcrLines);
                Assert.True(editor.Canvas.OcrLines!.Count >= 2);

                // Clicking/activating line 0 selects its exact text span in OcrResultTextBox.
                var firstLine = initial!.Lines[0];
                var method = typeof(CaptureEditorWindow).GetMethod(
                    "OnCanvasOcrLineActivated",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(method);
                method!.Invoke(editor, new object[] { 0 });
                Assert.Equal(firstLine.Text, editor.OcrResultTextBox.SelectedText);

                // Solid-redact the second line ("SecretToken9999") and re-scan: redacted pixels must not leak into OCR!
                editor.Canvas.Document!.Add(new RedactAnnotation(
                    new ImgPoint(10, 110),
                    new ImgPoint(580, 205),
                    RedactStyle.Solid)
                {
                    ColorHex = "#000000",
                    Thickness = 4,
                });

                var redactedScan = await editor.RunOcrAsync(autoCopyToClipboard: false);
                Assert.NotNull(redactedScan);
                Assert.Contains("Public", editor.OcrResultTextBox.Text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("SecretToken", editor.OcrResultTextBox.Text, StringComparison.OrdinalIgnoreCase);

                editor.CloseOcrDrawer();
                Assert.Equal(Visibility.Collapsed, editor.OcrDrawer.Visibility);
                Assert.Null(editor.Canvas.OcrLines);
            }
            finally
            {
                editor.Close();
            }
        });
}
