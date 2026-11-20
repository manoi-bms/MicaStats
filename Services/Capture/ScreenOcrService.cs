using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Ai;
using Kil0bitSystemMonitor.Services.Localization;
using Microsoft.Extensions.AI;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;

using Color = System.Drawing.Color;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace Kil0bitSystemMonitor.Services.Capture;

/// <summary>
/// Extracts text from captured screen images using offline <see cref="OcrEngine"/> (with automatic
/// 2x small-capture upscaling, overlapping band slicing for tall scrolling captures, and Thai/CJK
/// spacing normalization) or optional multimodal AI Vision via <see cref="AiProviderFactory"/>.
/// </summary>
public static class ScreenOcrService
{
    /// <summary>Safe per-band dimension below <see cref="OcrEngine.MaxImageDimension"/> (4096 px).</summary>
    public const int MaxBandDimension = 3600;

    /// <summary>Vertical overlap in pixels when slicing tall scrolling captures into OCR bands.</summary>
    public const int BandOverlapPx = 160;

    /// <summary>Captures smaller than this on both axes are upscaled 2x before Windows OCR for crisp glyph edges.</summary>
    public const int UpscaleThresholdPx = 900;

    private const string AiOcrSystemPrompt =
        "You are a precision OCR engine. Extract all visible text from the screenshot verbatim, " +
        "preserving original languages (including Thai, English, CJK), numbers, symbols, line breaks, " +
        "code indentation, and table columns. Do not add commentary, explanations, or outer markdown fences.";

    /// <summary>Returns all OCR choices: Auto, each installed Windows OCR language, and AI Vision.</summary>
    public static IReadOnlyList<OcrLanguageOption> GetLanguageOptions()
    {
        var list = new List<OcrLanguageOption>
        {
            new(OcrLanguageOption.AutoTag, UiText.Tr("Auto (System OCR)"), IsAiVision: false),
        };

        try
        {
            foreach (var lang in OcrEngine.AvailableRecognizerLanguages)
            {
                if (string.IsNullOrWhiteSpace(lang.LanguageTag)) continue;
                if (list.Any(o => string.Equals(o.Tag, lang.LanguageTag, StringComparison.OrdinalIgnoreCase)))
                    continue;
                list.Add(new OcrLanguageOption(lang.LanguageTag, $"{lang.DisplayName} ({lang.LanguageTag})", IsAiVision: false));
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Warn("capture", "Could not enumerate Windows OCR languages: " + ex.Message);
        }

        list.Add(new OcrLanguageOption(
            OcrLanguageOption.CustomApiTag,
            UiText.Tr("Custom OCR API"),
            IsAiVision: false,
            IsCustomApi: true));

        list.Add(new OcrLanguageOption(
            OcrLanguageOption.AiVisionTag,
            UiText.Tr("AI Vision (Multi-language / Thai)"),
            IsAiVision: true));

        return list;
    }

    /// <summary>Returns installed Windows offline OCR language tags (e.g. <c>en-US</c>, <c>th</c>).</summary>
    public static IReadOnlyList<string> GetInstalledWindowsLanguageTags()
    {
        try
        {
            return OcrEngine.AvailableRecognizerLanguages
                .Select(l => l.LanguageTag)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Recognizes text from <paramref name="image"/> using the requested <paramref name="languageOrEngineTag"/>
    /// (<c>""</c> for Auto Windows OCR, a BCP-47 tag like <c>"en-US"</c> or <c>"th"</c>, or <c>"ai"</c> for AI Vision).
    /// </summary>
    public static async Task<ScreenOcrResult> RecognizeAsync(
        BitmapSource image,
        string? languageOrEngineTag = null,
        AppConfig? config = null,
        SecretStore? secrets = null,
        HttpMessageHandler? aiHttpHandler = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);

        string tag = (languageOrEngineTag ?? string.Empty).Trim();
        if (string.Equals(tag, OcrLanguageOption.CustomApiTag, StringComparison.OrdinalIgnoreCase))
        {
            return await RecognizeWithCustomApiAsync(image, config, secrets, aiHttpHandler, cancellationToken).ConfigureAwait(false);
        }
        if (string.Equals(tag, OcrLanguageOption.AiVisionTag, StringComparison.OrdinalIgnoreCase))
        {
            return await RecognizeWithAiAsync(image, config, secrets, aiHttpHandler, cancellationToken).ConfigureAwait(false);
        }

        // Extract raw BGRA pixels on the calling thread first so un-frozen WPF BitmapSources never cross threads.
        var buffer = ExtractBgraPixels(image);

        return await Task.Run(
            () => RecognizeWindowsOfflineAsync(buffer, tag, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record RawBgraImage(int Width, int Height, byte[] Pixels);

    private static RawBgraImage ExtractBgraPixels(BitmapSource source)
    {
        int w = source.PixelWidth;
        int h = source.PixelHeight;
        if (w <= 0 || h <= 0)
            return new RawBgraImage(0, 0, Array.Empty<byte>());

        BitmapSource bgra = source.Format == PixelFormats.Bgra32 || source.Format == PixelFormats.Pbgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        int stride = w * 4;
        byte[] pixels = new byte[stride * h];
        bgra.CopyPixels(pixels, stride, 0);
        return new RawBgraImage(w, h, pixels);
    }

    private static async Task<ScreenOcrResult> RecognizeWindowsOfflineAsync(
        RawBgraImage raw,
        string requestedLanguageTag,
        CancellationToken cancellationToken)
    {
        if (raw.Width <= 0 || raw.Height <= 0)
            return new ScreenOcrResult(string.Empty, Array.Empty<OcrDetectedLine>(), "Windows OCR", requestedLanguageTag, UsedAiVision: false);

        var (engine, resolvedTag, engineDisplay, warning) = ResolveWindowsOcrEngine(requestedLanguageTag);
        if (engine == null)
        {
            return new ScreenOcrResult(
                string.Empty,
                Array.Empty<OcrDetectedLine>(),
                UiText.Tr("Windows OCR unavailable"),
                requestedLanguageTag,
                UsedAiVision: false,
                Warning: warning ?? UiText.Tr("No Windows OCR language pack is installed on this PC."));
        }

        var bands = PlanBands(raw.Width, raw.Height, MaxBandDimension, BandOverlapPx);
        var collectedBandLines = new List<(int BandIndex, PixelRect Band, List<OcrDetectedLine> Lines)>(bands.Count);

        for (int b = 0; b < bands.Count; b++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PixelRect band = bands[b];

            double scale = ChoosePreScale(band.Width, band.Height, MaxBandDimension);
            using SoftwareBitmap softwareBitmap = BuildBandSoftwareBitmap(raw, band, scale);

            OcrResult ocrResult = await engine.RecognizeAsync(softwareBitmap).AsTask(cancellationToken).ConfigureAwait(false);
            var bandLines = ConvertOcrLines(ocrResult, band, scale, raw.Width, raw.Height);
            collectedBandLines.Add((b, band, bandLines));
        }

        var mergedLines = MergeBandLines(collectedBandLines, BandOverlapPx);
        var (formattedText, indexedLines) = FormatRecognizedLines(mergedLines);

        return new ScreenOcrResult(
            Text: formattedText,
            Lines: indexedLines,
            EngineLabel: engineDisplay,
            LanguageTag: resolvedTag,
            UsedAiVision: false,
            Warning: warning);
    }

    private static (OcrEngine? Engine, string ResolvedTag, string DisplayLabel, string? Warning) ResolveWindowsOcrEngine(string requestedTag)
    {
        string? warning = null;
        OcrEngine? engine = null;
        string resolvedTag = requestedTag;

        try
        {
            if (!string.IsNullOrWhiteSpace(requestedTag))
            {
                var lang = new Language(requestedTag);
                if (OcrEngine.IsLanguageSupported(lang))
                {
                    engine = OcrEngine.TryCreateFromLanguage(lang);
                    if (engine != null)
                        return (engine, engine.RecognizerLanguage.LanguageTag, $"Windows OCR ({engine.RecognizerLanguage.DisplayName})", null);
                }
                warning = UiText.Format("Windows OCR pack for '{0}' is not installed; using default language instead.", requestedTag);
            }

            // If MicaStats UI is set to Thai and 'th' is installed in Windows OCR, prefer 'th' when Auto is chosen.
            if (string.IsNullOrWhiteSpace(requestedTag) &&
                string.Equals(UiText.Language, "th", StringComparison.OrdinalIgnoreCase))
            {
                var thLang = new Language("th");
                if (OcrEngine.IsLanguageSupported(thLang))
                {
                    engine = OcrEngine.TryCreateFromLanguage(thLang);
                    if (engine != null)
                        return (engine, engine.RecognizerLanguage.LanguageTag, $"Windows OCR ({engine.RecognizerLanguage.DisplayName})", null);
                }
            }

            engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine != null)
            {
                resolvedTag = engine.RecognizerLanguage.LanguageTag;
                return (engine, resolvedTag, $"Windows OCR ({engine.RecognizerLanguage.DisplayName})", warning);
            }

            var first = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault();
            if (first != null)
            {
                engine = OcrEngine.TryCreateFromLanguage(first);
                if (engine != null)
                {
                    resolvedTag = engine.RecognizerLanguage.LanguageTag;
                    return (engine, resolvedTag, $"Windows OCR ({engine.RecognizerLanguage.DisplayName})", warning);
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Error("capture", "Windows OcrEngine creation failed", ex);
            warning = ex.Message;
        }

        return (null, requestedTag, "Windows OCR", warning);
    }

    /// <summary>
    /// Chooses the pre-OCR pixel scale factor for a band:
    /// upscales small crops 2x for crisp glyph recognition, or downscales ultra-wide images to fit <paramref name="maxDimension"/>.
    /// </summary>
    public static double ChoosePreScale(int width, int height, int maxDimension = MaxBandDimension)
    {
        if (width <= 0 || height <= 0) return 1.0;
        if (width < UpscaleThresholdPx && height < UpscaleThresholdPx &&
            width * 2 <= maxDimension && height * 2 <= maxDimension)
        {
            return 2.0;
        }

        int largest = Math.Max(width, height);
        if (largest > maxDimension)
            return (double)maxDimension / largest;

        return 1.0;
    }

    /// <summary>
    /// Slices an image of <paramref name="width"/> x <paramref name="height"/> into vertical bands
    /// of at most <paramref name="maxBandHeight"/> with <paramref name="overlap"/> px seam overlap,
    /// so tall scrolling captures never exceed <see cref="OcrEngine.MaxImageDimension"/>.
    /// </summary>
    public static IReadOnlyList<PixelRect> PlanBands(int width, int height, int maxBandHeight = MaxBandDimension, int overlap = BandOverlapPx)
    {
        if (width <= 0 || height <= 0) return Array.Empty<PixelRect>();
        if (height <= maxBandHeight) return new[] { new PixelRect(0, 0, width, height) };

        int safeOverlap = Math.Clamp(overlap, 0, maxBandHeight / 3);
        int step = Math.Max(1, maxBandHeight - safeOverlap);
        var bands = new List<PixelRect>();

        for (int y = 0; y < height; y += step)
        {
            int h = Math.Min(maxBandHeight, height - y);
            bands.Add(new PixelRect(0, y, width, h));
            if (y + h >= height) break;
        }

        return bands;
    }

    private static SoftwareBitmap BuildBandSoftwareBitmap(RawBgraImage source, PixelRect band, double scale)
    {
        int outW = Math.Max(1, (int)Math.Round(band.Width * scale));
        int outH = Math.Max(1, (int)Math.Round(band.Height * scale));

        if (Math.Abs(scale - 1.0) < 0.001 && band.X == 0 && band.Y == 0 &&
            band.Width == source.Width && band.Height == source.Height)
        {
            var ibuf = CryptographicBuffer.CreateFromByteArray(source.Pixels);
            return SoftwareBitmap.CreateCopyFromBuffer(ibuf, BitmapPixelFormat.Bgra8, source.Width, source.Height, BitmapAlphaMode.Ignore);
        }

        // Crop band into a managed GDI+ bitmap and resample cleanly with HighQualityBicubic when scaled.
        using var bandBmp = new Bitmap(band.Width, band.Height, PixelFormat.Format32bppArgb);
        var srcLock = bandBmp.LockBits(new Rectangle(0, 0, band.Width, band.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int srcStride = source.Width * 4;
            int rowBytes = band.Width * 4;
            for (int row = 0; row < band.Height; row++)
            {
                int srcOffset = (band.Y + row) * srcStride + band.X * 4;
                IntPtr dstRow = srcLock.Scan0 + row * srcLock.Stride;
                Marshal.Copy(source.Pixels, srcOffset, dstRow, rowBytes);
            }
        }
        finally
        {
            bandBmp.UnlockBits(srcLock);
        }

        Bitmap finalBmp = bandBmp;
        bool ownsFinal = false;
        if (outW != band.Width || outH != band.Height)
        {
            finalBmp = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
            ownsFinal = true;
            using var g = Graphics.FromImage(finalBmp);
            g.Clear(Color.White);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var wrap = new ImageAttributes();
            wrap.SetWrapMode(WrapMode.TileFlipXY);
            g.DrawImage(bandBmp, new Rectangle(0, 0, outW, outH), 0, 0, band.Width, band.Height, GraphicsUnit.Pixel, wrap);
        }

        try
        {
            byte[] outBytes = new byte[outW * outH * 4];
            var outLock = finalBmp.LockBits(new Rectangle(0, 0, outW, outH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int dstRowBytes = outW * 4;
                for (int row = 0; row < outH; row++)
                {
                    Marshal.Copy(outLock.Scan0 + row * outLock.Stride, outBytes, row * dstRowBytes, dstRowBytes);
                }
            }
            finally
            {
                finalBmp.UnlockBits(outLock);
            }

            var buffer = CryptographicBuffer.CreateFromByteArray(outBytes);
            return SoftwareBitmap.CreateCopyFromBuffer(buffer, BitmapPixelFormat.Bgra8, outW, outH, BitmapAlphaMode.Ignore);
        }
        finally
        {
            if (ownsFinal) finalBmp.Dispose();
        }
    }

    private static List<OcrDetectedLine> ConvertOcrLines(OcrResult result, PixelRect band, double scale, int fullW, int fullH)
    {
        var lines = new List<OcrDetectedLine>(result.Lines.Count);
        double invScale = scale > 0 ? 1.0 / scale : 1.0;

        foreach (OcrLine line in result.Lines)
        {
            var words = new List<OcrDetectedWord>(line.Words.Count);
            int minX = int.MaxValue, minY = int.MaxValue, maxR = int.MinValue, maxB = int.MinValue;

            foreach (OcrWord w in line.Words)
            {
                if (string.IsNullOrWhiteSpace(w.Text)) continue;
                var r = w.BoundingRect;
                int x = Math.Clamp(band.X + (int)Math.Round(r.X * invScale), 0, fullW);
                int y = Math.Clamp(band.Y + (int)Math.Round(r.Y * invScale), 0, fullH);
                int width = Math.Max(1, (int)Math.Round(r.Width * invScale));
                int height = Math.Max(1, (int)Math.Round(r.Height * invScale));
                if (x + width > fullW) width = Math.Max(1, fullW - x);
                if (y + height > fullH) height = Math.Max(1, fullH - y);

                var rect = new PixelRect(x, y, width, height);
                words.Add(new OcrDetectedWord(w.Text.Trim(), rect));

                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x + width > maxR) maxR = x + width;
                if (y + height > maxB) maxB = y + height;
            }

            if (words.Count == 0) continue;

            string joined = JoinWordsSmart(words.Select(w => w.Text));
            if (string.IsNullOrWhiteSpace(joined)) continue;

            var lineRect = new PixelRect(minX, minY, Math.Max(1, maxR - minX), Math.Max(1, maxB - minY));
            lines.Add(new OcrDetectedLine(joined, lineRect, words));
        }

        return lines;
    }

    /// <summary>
    /// Merges lines recognized across overlapping bands, dropping partial edge cuts and duplicate
    /// lines in the seam overlap region.
    /// </summary>
    internal static List<OcrDetectedLine> MergeBandLines(
        IReadOnlyList<(int BandIndex, PixelRect Band, List<OcrDetectedLine> Lines)> bandResults,
        int overlapPx)
    {
        if (bandResults.Count == 0) return new List<OcrDetectedLine>();
        if (bandResults.Count == 1) return new List<OcrDetectedLine>(bandResults[0].Lines);

        var merged = new List<OcrDetectedLine>();
        for (int i = 0; i < bandResults.Count; i++)
        {
            var (_, band, lines) = bandResults[i];
            bool hasPrev = i > 0;
            bool hasNext = i + 1 < bandResults.Count;

            // Clip lines clipped within 3px of an internal seam boundary when the adjacent band covers them whole.
            int topCutGuard = hasPrev ? band.Y + 3 : int.MinValue;
            int bottomCutGuard = hasNext ? band.Bottom - 3 : int.MaxValue;

            foreach (var line in lines)
            {
                if (hasPrev && line.Bounds.Y <= topCutGuard) continue;
                if (hasNext && line.Bounds.Bottom >= bottomCutGuard) continue;

                if (hasPrev && line.Bounds.Y < band.Y + overlapPx + 24 && IsSeamDuplicate(merged, line))
                    continue;

                merged.Add(line);
            }
        }

        return merged;
    }

    private static bool IsSeamDuplicate(List<OcrDetectedLine> existing, OcrDetectedLine candidate)
    {
        double candCenterY = candidate.Bounds.Y + candidate.Bounds.Height * 0.5;
        for (int i = existing.Count - 1; i >= 0 && i >= existing.Count - 24; i--)
        {
            var prev = existing[i];
            double prevCenterY = prev.Bounds.Y + prev.Bounds.Height * 0.5;
            double maxH = Math.Max(8.0, Math.Max(prev.Bounds.Height, candidate.Bounds.Height));
            if (Math.Abs(candCenterY - prevCenterY) > maxH * 0.7) continue;

            // Check horizontal overlap as well so side-by-side table columns are never mistaken as duplicates!
            int overlapLeft = Math.Max(prev.Bounds.X, candidate.Bounds.X);
            int overlapRight = Math.Min(prev.Bounds.Right, candidate.Bounds.Right);
            if (overlapRight <= overlapLeft) continue;

            if (string.Equals(NormalizeForMatch(prev.Text), NormalizeForMatch(candidate.Text), StringComparison.OrdinalIgnoreCase) ||
                prev.Text.Contains(candidate.Text, StringComparison.OrdinalIgnoreCase) ||
                candidate.Text.Contains(prev.Text, StringComparison.OrdinalIgnoreCase))
            {
                if (candidate.Text.Length > prev.Text.Length)
                    existing[i] = candidate;
                return true;
            }
        }

        return false;
    }

    private static string NormalizeForMatch(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (!char.IsWhiteSpace(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Orders recognized lines into visual reading order (grouping side-by-side columns on the same
    /// baseline) and assigns character spans into the final formatted string.
    /// </summary>
    public static (string Text, IReadOnlyList<OcrDetectedLine> IndexedLines) FormatRecognizedLines(IReadOnlyList<OcrDetectedLine> rawLines)
    {
        if (rawLines.Count == 0)
            return (string.Empty, Array.Empty<OcrDetectedLine>());

        var sorted = rawLines
            .OrderBy(l => l.Bounds.Y + l.Bounds.Height * 0.5)
            .ThenBy(l => l.Bounds.X)
            .ToList();

        // Group lines that sit on the same horizontal row, then sort each row left-to-right.
        var rows = new List<List<OcrDetectedLine>>();
        foreach (var line in sorted)
        {
            double cy = line.Bounds.Y + line.Bounds.Height * 0.5;
            if (rows.Count > 0)
            {
                var currentRow = rows[^1];
                double rowCy = currentRow.Average(r => r.Bounds.Y + r.Bounds.Height * 0.5);
                double tol = Math.Max(6.0, Math.Min(line.Bounds.Height, currentRow[0].Bounds.Height) * 0.45);
                if (Math.Abs(cy - rowCy) <= tol)
                {
                    currentRow.Add(line);
                    continue;
                }
            }

            rows.Add(new List<OcrDetectedLine> { line });
        }

        var sb = new StringBuilder();
        var indexed = new List<OcrDetectedLine>(rawLines.Count);

        for (int r = 0; r < rows.Count; r++)
        {
            if (r > 0) sb.Append('\n');
            var row = rows[r];
            row.Sort((a, b) => a.Bounds.X.CompareTo(b.Bounds.X));

            for (int c = 0; c < row.Count; c++)
            {
                if (c > 0)
                {
                    int gap = row[c].Bounds.X - row[c - 1].Bounds.Right;
                    sb.Append(gap > row[c].Bounds.Height * 1.5 ? "    " : " ");
                }

                int start = sb.Length;
                string text = row[c].Text;
                sb.Append(text);
                indexed.Add(row[c] with { CharOffset = start, CharLength = text.Length });
            }
        }

        return (sb.ToString(), indexed);
    }

    /// <summary>
    /// Joins OCR words while suppressing artificial spaces that <see cref="OcrEngine"/> inserts
    /// between adjacent Thai or CJK characters, preserving normal spacing around Latin/digits.
    /// </summary>
    public static string JoinWordsSmart(IEnumerable<string> words)
    {
        var sb = new StringBuilder();
        char prevLast = '\0';

        foreach (string raw in words)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string word = raw.Trim();
            if (sb.Length > 0)
            {
                char nextFirst = word[0];
                if (!IsScriptWithoutWordSpaces(prevLast) || !IsScriptWithoutWordSpaces(nextFirst))
                    sb.Append(' ');
            }

            sb.Append(word);
            prevLast = word[^1];
        }

        return sb.ToString();
    }

    private static bool IsScriptWithoutWordSpaces(char c) =>
        (c >= '\u0E00' && c <= '\u0E7F') || // Thai
        (c >= '\u0E80' && c <= '\u0EFF') || // Lao
        (c >= '\u3040' && c <= '\u30FF') || // Hiragana & Katakana
        (c >= '\u4E00' && c <= '\u9FFF');   // CJK Unified Ideographs

    /// <summary>
    /// Multimodal AI Vision OCR using the user's configured <see cref="AiProviderFactory"/> provider
    /// (supports Thai, mixed scripts, Markdown tables, and code blocks even without Windows OCR packs).
    /// </summary>
    public static async Task<ScreenOcrResult> RecognizeWithAiAsync(
        BitmapSource image,
        AppConfig? config = null,
        SecretStore? secrets = null,
        HttpMessageHandler? httpHandler = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);

        var cfg = config ?? App.ConfigService?.Config;
        if (cfg == null)
        {
            return new ScreenOcrResult(
                string.Empty,
                Array.Empty<OcrDetectedLine>(),
                UiText.Tr("AI Vision OCR"),
                OcrLanguageOption.AiVisionTag,
                UsedAiVision: true,
                Warning: UiText.Tr("Configure an AI provider in Settings → AI to use AI Vision OCR."));
        }

        var store = secrets ?? new SecretStore(SecretStore.DefaultPath);
        var clientResult = AiProviderFactory.Create(cfg, store, httpHandler);
        if (clientResult.Client == null)
        {
            return new ScreenOcrResult(
                string.Empty,
                Array.Empty<OcrDetectedLine>(),
                UiText.Tr("AI Vision OCR"),
                OcrLanguageOption.AiVisionTag,
                UsedAiVision: true,
                Warning: clientResult.Problem ?? UiText.Tr("Configure an AI provider in Settings → AI to use AI Vision OCR."));
        }

        // Encode bands on the caller thread before awaiting network I/O.
        var pngBands = EncodePngBands(image, maxBandHeight: 4096);
        string modelLabel = cfg.AiProvider == AiProviders.OpenAiCompatible
            ? $"AI Vision ({cfg.AiCompatibleModel})"
            : $"AI Vision ({cfg.AiClaudeModel})";

        using IChatClient client = clientResult.Client;
        var pieces = new List<string>(pngBands.Count);

        for (int i = 0; i < pngBands.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, AiOcrSystemPrompt),
                new(ChatRole.User, new AIContent[]
                {
                    new DataContent(pngBands[i], "image/png"),
                    new TextContent("Extract all visible text from this image verbatim."),
                }),
            };

            var options = new ChatOptions
            {
                Temperature = 0f,
                MaxOutputTokens = 4000,
            };

            ChatResponse response = await client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            string piece = CleanAiOcrText(response.Text);
            if (!string.IsNullOrWhiteSpace(piece))
                pieces.Add(piece);
        }

        string combined = string.Join("\n", pieces);
        return new ScreenOcrResult(
            Text: combined,
            Lines: Array.Empty<OcrDetectedLine>(),
            EngineLabel: modelLabel,
            LanguageTag: OcrLanguageOption.AiVisionTag,
            UsedAiVision: true);
    }

    /// <summary>
    /// Calls the dedicated Custom OCR API configured in Settings → Capture (supporting OpenAI Vision
    /// <c>/chat/completions</c>, HTTP <c>multipart/form-data</c> file upload, and HTTP JSON Base64).
    /// </summary>
    public static async Task<ScreenOcrResult> RecognizeWithCustomApiAsync(
        BitmapSource image,
        AppConfig? config = null,
        SecretStore? secrets = null,
        HttpMessageHandler? httpHandler = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);

        var cfg = config ?? App.ConfigService?.Config;
        if (cfg == null)
        {
            return new ScreenOcrResult(
                string.Empty,
                Array.Empty<OcrDetectedLine>(),
                UiText.Tr("Custom OCR API"),
                OcrLanguageOption.CustomApiTag,
                UsedAiVision: false,
                Warning: UiText.Tr("Configure your Custom OCR API URL in Settings → Capture."));
        }

        string rawUrl = (cfg.CaptureOcrApiUrl ?? string.Empty).Trim();
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            return new ScreenOcrResult(
                string.Empty,
                Array.Empty<OcrDetectedLine>(),
                UiText.Tr("Custom OCR API"),
                OcrLanguageOption.CustomApiTag,
                UsedAiVision: false,
                Warning: UiText.Tr("Enter a valid http:// or https:// Custom OCR API URL in Settings → Capture."));
        }

        var store = secrets ?? new SecretStore(SecretStore.DefaultPath);
        string? rawKey = store.Get(SecretNames.CaptureOcrKey)?.Trim();
        string mode = cfg.CaptureOcrApiMode ?? CustomOcrApiModes.OpenAiVision;
        string model = (cfg.CaptureOcrApiModel ?? string.Empty).Trim();
        string fieldName = string.IsNullOrWhiteSpace(cfg.CaptureOcrApiFieldName) ? "file" : cfg.CaptureOcrApiFieldName.Trim();

        var pngBands = EncodePngBands(image, maxBandHeight: 4096);
        using HttpClient http = AiProviderFactory.NewHttpClient(
            httpHandler ?? new SocketsHttpHandler(),
            owned: httpHandler == null,
            TimeSpan.FromSeconds(60));

        var pieces = new List<string>(pngBands.Count);

        for (int i = 0; i < pngBands.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using HttpRequestMessage req = BuildCustomOcrRequest(baseUri, mode, model, fieldName, rawKey, pngBands[i]);
            using HttpResponseMessage resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                string snippet = body.Length > 240 ? body[..240] + "…" : body;
                return new ScreenOcrResult(
                    string.Empty,
                    Array.Empty<OcrDetectedLine>(),
                    UiText.Tr("Custom OCR API"),
                    OcrLanguageOption.CustomApiTag,
                    UsedAiVision: false,
                    Warning: UiText.Format("Custom OCR API returned HTTP {0}: {1}", (int)resp.StatusCode, string.IsNullOrWhiteSpace(snippet) ? resp.ReasonPhrase ?? "Error" : snippet.Trim()));
            }

            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            string extracted = ExtractTextFromCustomOcrResponse(body, mediaType);
            if (!string.IsNullOrWhiteSpace(extracted))
                pieces.Add(extracted);
        }

        string label = !string.IsNullOrEmpty(model)
            ? $"Custom OCR ({model})"
            : $"Custom OCR ({baseUri.Host})";

        return new ScreenOcrResult(
            Text: string.Join("\n", pieces),
            Lines: Array.Empty<OcrDetectedLine>(),
            EngineLabel: label,
            LanguageTag: OcrLanguageOption.CustomApiTag,
            UsedAiVision: false);
    }

    /// <summary>
    /// Verifies the configured Custom OCR API end-to-end by rendering a synthetic in-memory PNG
    /// (<c>"MicaStats OCR 2026"</c>) and checking the HTTP response.
    /// </summary>
    public static async Task<(bool Success, string Message)> TestCustomApiAsync(
        AppConfig config,
        SecretStore? secrets = null,
        HttpMessageHandler? httpHandler = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        BitmapSource synthetic;
        using (var bmp = new Bitmap(420, 96, PixelFormat.Format32bppArgb))
        {
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var font = new System.Drawing.Font("Segoe UI", 20f, System.Drawing.FontStyle.Regular);
            g.DrawString("MicaStats OCR 2026", font, System.Drawing.Brushes.Black, 18f, 24f);
            synthetic = ScreenCaptureEngine.ToBitmapSource(bmp);
        }

        try
        {
            var result = await RecognizeWithCustomApiAsync(synthetic, config, secrets, httpHandler, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(result.Warning))
                return (false, result.Warning);

            if (string.IsNullOrWhiteSpace(result.Text))
                return (true, UiText.Tr("Connected, but the endpoint returned empty text."));

            string preview = result.Text.Replace('\n', ' ').Trim();
            if (preview.Length > 80) preview = preview[..80] + "…";
            return (true, UiText.Format("Connected — recognized: {0}", preview));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, UiText.Format("Connection failed: {0}", ex.Message));
        }
    }

    private static HttpRequestMessage BuildCustomOcrRequest(
        Uri configuredUri,
        string mode,
        string model,
        string fieldName,
        string? apiKey,
        byte[] pngBytes)
    {
        HttpRequestMessage req;

        if (string.Equals(mode, CustomOcrApiModes.MultipartForm, StringComparison.OrdinalIgnoreCase))
        {
            req = new HttpRequestMessage(HttpMethod.Post, configuredUri);
            var form = new MultipartFormDataContent();
            var filePart = new ByteArrayContent(pngBytes);
            filePart.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(filePart, string.IsNullOrWhiteSpace(fieldName) ? "file" : fieldName, "capture.png");
            if (!string.IsNullOrWhiteSpace(model))
                form.Add(new StringContent(model, Encoding.UTF8), "model");
            req.Content = form;
        }
        else if (string.Equals(mode, CustomOcrApiModes.JsonBase64, StringComparison.OrdinalIgnoreCase))
        {
            req = new HttpRequestMessage(HttpMethod.Post, configuredUri);
            string b64 = Convert.ToBase64String(pngBytes);
            string dataUrl = "data:image/png;base64," + b64;

            object payload;
            if (configuredUri.AbsolutePath.EndsWith("/ocr", StringComparison.OrdinalIgnoreCase) &&
                configuredUri.Host.Contains("mistral", StringComparison.OrdinalIgnoreCase))
            {
                payload = new
                {
                    model = string.IsNullOrWhiteSpace(model) ? "mistral-ocr-latest" : model,
                    document = new { type = "image_url", image_url = dataUrl },
                };
            }
            else
            {
                payload = new
                {
                    image = b64,
                    image_url = dataUrl,
                    mime_type = "image/png",
                    model = string.IsNullOrWhiteSpace(model) ? null : model,
                };
            }

            string json = JsonSerializer.Serialize(payload);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        else
        {
            // Default: OpenAiVision (/v1/chat/completions or full endpoint URL).
            Uri endpoint = ResolveOpenAiCompletionsUri(configuredUri);
            req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            string dataUrl = "data:image/png;base64," + Convert.ToBase64String(pngBytes);

            var payload = new
            {
                model = string.IsNullOrWhiteSpace(model) ? "default" : model,
                temperature = 0,
                max_tokens = 4000,
                messages = new object[]
                {
                    new { role = "system", content = AiOcrSystemPrompt },
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "image_url", image_url = new { url = dataUrl } },
                            new { type = "text", text = "Extract all visible text from this image verbatim." },
                        },
                    },
                },
            };

            string json = JsonSerializer.Serialize(payload);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            string cleanToken = apiKey.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? apiKey[7..].Trim()
                : apiKey;
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanToken);
            req.Headers.TryAddWithoutValidation("X-API-Key", cleanToken);
        }

        return req;
    }

    internal static Uri ResolveOpenAiCompletionsUri(Uri uri)
    {
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return uri;

        var builder = new UriBuilder(uri);
        builder.Path = path + "/chat/completions";
        return builder.Uri;
    }

    /// <summary>
    /// Extracts recognized OCR text from plain-text or common JSON OCR server schemas
    /// (OpenAI <c>choices</c>, Mistral <c>pages</c>, Surya <c>text_lines</c>, Paddle/FastAPI <c>text</c>/<c>markdown</c>/<c>lines</c>/<c>results</c>).
    /// </summary>
    public static string ExtractTextFromCustomOcrResponse(string? body, string? mediaType = null)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        string trimmed = body.Trim();

        if (string.Equals(mediaType, "text/plain", StringComparison.OrdinalIgnoreCase) ||
            (trimmed[0] != '{' && trimmed[0] != '['))
        {
            return CleanAiOcrText(trimmed);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            string extracted = ExtractFromJsonElement(doc.RootElement);
            return CleanAiOcrText(extracted);
        }
        catch
        {
            return CleanAiOcrText(trimmed);
        }
    }

    private static string ExtractFromJsonElement(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String)
            return el.GetString() ?? string.Empty;

        if (el.ValueKind == JsonValueKind.Array)
        {
            var items = new List<string>();
            foreach (var item in el.EnumerateArray())
            {
                string part = ExtractFromJsonElement(item);
                if (!string.IsNullOrWhiteSpace(part)) items.Add(part);
            }
            return string.Join("\n", items);
        }

        if (el.ValueKind != JsonValueKind.Object)
            return string.Empty;

        // 1. OpenAI chat completions: choices[0].message.content
        if (el.TryGetProperty("choices", out JsonElement choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.ValueKind == JsonValueKind.Object &&
                first.TryGetProperty("message", out JsonElement msg) &&
                msg.ValueKind == JsonValueKind.Object &&
                msg.TryGetProperty("content", out JsonElement content))
            {
                return ExtractFromJsonElement(content);
            }
        }

        // 2. Mistral / document OCR: pages[*].markdown or pages[*].text
        if (el.TryGetProperty("pages", out JsonElement pages) && pages.ValueKind == JsonValueKind.Array)
        {
            var pageTexts = new List<string>();
            foreach (var page in pages.EnumerateArray())
            {
                if (page.ValueKind != JsonValueKind.Object) continue;
                if (page.TryGetProperty("markdown", out var md) && md.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(md.GetString()))
                    pageTexts.Add(md.GetString()!);
                else if (page.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tx.GetString()))
                    pageTexts.Add(tx.GetString()!);
            }
            if (pageTexts.Count > 0) return string.Join("\n\n", pageTexts);
        }

        // 3. Direct string fields: text, markdown, content, ocr_text, output, raw_text
        foreach (string key in new[] { "text", "markdown", "content", "ocr_text", "output", "raw_text" })
        {
            if (el.TryGetProperty(key, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString() ?? string.Empty;
        }

        // 4. Line arrays: text_lines (Surya), lines, results, blocks
        foreach (string arrKey in new[] { "text_lines", "lines", "results", "blocks" })
        {
            if (el.TryGetProperty(arrKey, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                string joined = ExtractFromJsonElement(arr);
                if (!string.IsNullOrWhiteSpace(joined)) return joined;
            }
        }

        // 5. Nested wrapper objects: result, data, response
        foreach (string nestedKey in new[] { "result", "data", "response" })
        {
            if (el.TryGetProperty(nestedKey, out JsonElement nested))
            {
                string inner = ExtractFromJsonElement(nested);
                if (!string.IsNullOrWhiteSpace(inner)) return inner;
            }
        }

        return string.Empty;
    }

    private static List<byte[]> EncodePngBands(BitmapSource image, int maxBandHeight)
    {
        var bands = PlanBands(image.PixelWidth, image.PixelHeight, maxBandHeight, overlap: 48);
        var encoded = new List<byte[]>(bands.Count);

        foreach (var band in bands)
        {
            BitmapSource part = band.X == 0 && band.Y == 0 && band.Width == image.PixelWidth && band.Height == image.PixelHeight
                ? image
                : new CroppedBitmap(image, new Int32Rect(band.X, band.Y, band.Width, band.Height));

            using var ms = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(part));
            encoder.Save(ms);
            encoded.Add(ms.ToArray());
        }

        return encoded;
    }

    internal static string CleanAiOcrText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

        // Strip outer triple-backtick wrapper only if the entire reply is a single generic code fence.
        if (trimmed.StartsWith("```", StringComparison.Ordinal) && trimmed.EndsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = trimmed.IndexOf('\n');
            if (firstNewline > 0)
            {
                string inner = trimmed[(firstNewline + 1)..^3];
                if (!inner.Contains("```", StringComparison.Ordinal))
                    return inner.Trim('\r', '\n');
            }
        }

        return trimmed;
    }
}
