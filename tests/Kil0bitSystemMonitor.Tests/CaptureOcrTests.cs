using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Ai;
using Kil0bitSystemMonitor.Services.Capture;
using Xunit;

using Color = System.Drawing.Color;
using Font = System.Drawing.Font;
using FontStyle = System.Drawing.FontStyle;

namespace Kil0bitSystemMonitor.Tests;

public sealed class CaptureOcrTests
{
    private static BitmapSource RenderTextBitmap(int width, int height, params (string Text, float X, float Y, float PtSize)[] lines)
    {
        using var bmp = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            foreach (var (text, x, y, pt) in lines)
            {
                using var font = new Font("Segoe UI", pt, FontStyle.Regular);
                g.DrawString(text, font, Brushes.Black, x, y);
            }
        }

        return ScreenCaptureEngine.ToBitmapSource(bmp);
    }

    [Fact]
    public async Task windows_ocr_recognizes_rendered_capture_and_maps_upscaled_bounds_to_native_pixels()
    {
        if (ScreenOcrService.GetInstalledWindowsLanguageTags().Count == 0)
            return;

        // 560x180 is below UpscaleThresholdPx (900), so ScreenOcrService upscales 2x internally and maps bounds back.
        Assert.Equal(2.0, ScreenOcrService.ChoosePreScale(560, 180));

        BitmapSource capture = RenderTextBitmap(
            560, 180,
            ("MicaStats Telemetry 2026", 24f, 26f, 20f),
            ("Backup Progress 98%", 24f, 96f, 20f));

        ScreenOcrResult result = await ScreenOcrService.RecognizeAsync(capture, "en-US");

        Assert.False(result.UsedAiVision);
        Assert.Contains("MicaStats", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2026", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Backup", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.True(result.Lines.Count >= 2);

        foreach (var line in result.Lines)
        {
            Assert.InRange(line.Bounds.X, 0, 560);
            Assert.InRange(line.Bounds.Y, 0, 180);
            Assert.InRange(line.Bounds.Right, 1, 560);
            Assert.InRange(line.Bounds.Bottom, 1, 180);
            Assert.Equal(line.Text, result.Text.Substring(line.CharOffset, line.CharLength));
        }
    }

    [Fact]
    public void plan_bands_and_merge_band_lines_handle_tall_scrolling_captures_without_seam_duplicates()
    {
        var bands = ScreenOcrService.PlanBands(width: 1200, height: 8000, maxBandHeight: 3600, overlap: 160);
        Assert.Equal(3, bands.Count);
        Assert.Equal(new PixelRect(0, 0, 1200, 3600), bands[0]);
        Assert.Equal(new PixelRect(0, 3440, 1200, 3600), bands[1]);
        Assert.Equal(new PixelRect(0, 6880, 1200, 1120), bands[2]);

        var wordsDummy = Array.Empty<OcrDetectedWord>();
        var seamLineBand0 = new OcrDetectedLine("Shared seam heading", new PixelRect(40, 3500, 320, 28), wordsDummy);
        var seamLineBand1 = new OcrDetectedLine("Shared seam heading", new PixelRect(42, 3501, 318, 28), wordsDummy);
        var rightColumnBand1 = new OcrDetectedLine("Right column value", new PixelRect(620, 3501, 240, 28), wordsDummy);
        var bodyLineBand1 = new OcrDetectedLine("Body paragraph in band 2", new PixelRect(40, 4200, 410, 28), wordsDummy);

        var merged = ScreenOcrService.MergeBandLines(
            new (int, PixelRect, List<OcrDetectedLine>)[]
            {
                (0, bands[0], new List<OcrDetectedLine> { seamLineBand0 }),
                (1, bands[1], new List<OcrDetectedLine> { seamLineBand1, rightColumnBand1, bodyLineBand1 }),
            },
            overlapPx: 160);

        // seamLineBand1 duplicates seamLineBand0, while rightColumnBand1 (non-overlapping X) and bodyLineBand1 remain!
        Assert.Equal(3, merged.Count);

        var (formatted, indexed) = ScreenOcrService.FormatRecognizedLines(merged);
        Assert.Equal(3, indexed.Count);
        Assert.Contains("Shared seam heading    Right column value", formatted, StringComparison.Ordinal);
        Assert.Contains("Body paragraph in band 2", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void join_words_smart_removes_spurious_spaces_between_thai_tokens_while_keeping_latin_spaces()
    {
        string joined = ScreenOcrService.JoinWordsSmart(new[] { "สำรอง", "ข้อมูล", "Time", "Machine", "100%", "สำเร็จ", "แล้ว" });
        Assert.Equal("สำรองข้อมูล Time Machine 100% สำเร็จแล้ว", joined);
    }

    [Fact]
    public async Task ai_vision_ocr_sends_png_image_and_extracts_multilingual_text()
    {
        string? capturedBody = null;
        var handler = new FakeJsonHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync().ConfigureAwait(false);
            const string replyJson = """
            {
              "id": "chatcmpl-ocr-test",
              "object": "chat.completion",
              "created": 1700000000,
              "model": "qwen2.5-vl",
              "choices": [
                {
                  "index": 0,
                  "message": {
                    "role": "assistant",
                    "content": "```text\nสวัสดี MicaStats OCR\nCPU: 37%\n```"
                  },
                  "finish_reason": "stop"
                }
              ]
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(replyJson, Encoding.UTF8, "application/json"),
            };
        });

        var config = new AppConfig
        {
            AiProvider = AiProviders.OpenAiCompatible,
            AiCompatibleBaseUrl = "http://127.0.0.1:11434/v1",
            AiCompatibleModel = "qwen2.5-vl",
        };
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MicaOcrSecretTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var secrets = new SecretStore(tempDir);
            BitmapSource capture = RenderTextBitmap(320, 100, ("Hello", 20f, 20f, 18f));

            ScreenOcrResult res = await ScreenOcrService.RecognizeAsync(
                capture,
                OcrLanguageOption.AiVisionTag,
                config,
                secrets,
                handler);

            Assert.True(res.UsedAiVision);
            Assert.Equal("สวัสดี MicaStats OCR\nCPU: 37%", res.Text);
            Assert.NotNull(capturedBody);
            Assert.Contains("image/png", capturedBody, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task custom_ocr_api_supports_openai_vision_multipart_and_json_base64_protocols()
    {
        string tempSecretsFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MicaCustomOcrKey-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            var secrets = new SecretStore(tempSecretsFile);
            secrets.Set(SecretNames.CaptureOcrKey, "secret-ocr-token-99");
            BitmapSource capture = RenderTextBitmap(320, 90, ("Custom OCR", 18f, 18f, 18f));

            // 1. OpenAiVision mode (separate from Ask MicaStats): appends /chat/completions and sends Bearer + X-API-Key.
            Uri? openAiCalledUri = null;
            string? openAiAuth = null;
            var openAiHandler = new FakeJsonHandler(req =>
            {
                openAiCalledUri = req.RequestUri;
                openAiAuth = req.Headers.Authorization?.ToString();
                const string body = """{"choices":[{"message":{"content":"Typhoon OCR ภาษาไทย 100%"}}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                });
            });

            var openAiCfg = new AppConfig
            {
                CaptureOcrApiMode = CustomOcrApiModes.OpenAiVision,
                CaptureOcrApiUrl = "http://localhost:8080/v1",
                CaptureOcrApiModel = "typhoon-ocr-7b",
            };
            var res1 = await ScreenOcrService.RecognizeAsync(capture, OcrLanguageOption.CustomApiTag, openAiCfg, secrets, openAiHandler);
            Assert.Equal("http://localhost:8080/v1/chat/completions", openAiCalledUri?.ToString());
            Assert.Equal("Bearer secret-ocr-token-99", openAiAuth);
            Assert.Equal("Typhoon OCR ภาษาไทย 100%", res1.Text);

            // 2. MultipartForm mode (e.g. Surya / FastAPI UploadFile): sends multipart/form-data with custom field name.
            string? multipartContentType = null;
            string? multipartRawBody = null;
            var multipartHandler = new FakeJsonHandler(async req =>
            {
                multipartContentType = req.Content?.Headers.ContentType?.MediaType;
                multipartRawBody = await req.Content!.ReadAsStringAsync().ConfigureAwait(false);
                const string suryaReply = """{"text_lines":[{"text":"Line 1 Surya"},{"text":"บรรทัดที่ 2"}]}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(suryaReply, Encoding.UTF8, "application/json"),
                };
            });

            var multipartCfg = new AppConfig
            {
                CaptureOcrApiMode = CustomOcrApiModes.MultipartForm,
                CaptureOcrApiUrl = "http://localhost:9000/ocr",
                CaptureOcrApiFieldName = "image_file",
            };
            var res2 = await ScreenOcrService.RecognizeAsync(capture, OcrLanguageOption.CustomApiTag, multipartCfg, secrets, multipartHandler);
            Assert.Equal("multipart/form-data", multipartContentType);
            Assert.Contains("image_file", multipartRawBody, StringComparison.Ordinal);
            Assert.Equal("Line 1 Surya\nบรรทัดที่ 2", res2.Text);

            // 3. JsonBase64 mode + TestCustomApiAsync end-to-end (e.g. Mistral /v1/ocr pages[].markdown).
            var jsonHandler = new FakeJsonHandler(_ =>
            {
                const string mistralReply = """{"pages":[{"markdown":"MicaStats OCR 2026"}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(mistralReply, Encoding.UTF8, "application/json"),
                });
            });

            var jsonCfg = new AppConfig
            {
                CaptureOcrApiMode = CustomOcrApiModes.JsonBase64,
                CaptureOcrApiUrl = "https://api.mistral.ai/v1/ocr",
                CaptureOcrApiModel = "mistral-ocr-latest",
            };
            var (ok, testMsg) = await ScreenOcrService.TestCustomApiAsync(jsonCfg, secrets, jsonHandler);
            Assert.True(ok);
            Assert.Contains("MicaStats OCR 2026", testMsg, StringComparison.Ordinal);
        }
        finally
        {
            try { System.IO.File.Delete(tempSecretsFile); } catch { }
        }
    }

    private sealed class FakeJsonHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }
}
