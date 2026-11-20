using System;
using System.Collections.Generic;

namespace Kil0bitSystemMonitor.Services.Capture;

/// <summary>An OCR recognition option shown in Settings and the Capture Editor OCR drawer.</summary>
public sealed record OcrLanguageOption(
    string Tag,
    string DisplayName,
    bool IsAiVision = false,
    bool IsCustomApi = false)
{
    public const string AutoTag = "";
    public const string CustomApiTag = "custom";
    public const string AiVisionTag = "ai";
}

/// <summary>Protocol modes supported by the dedicated Custom OCR API in Settings → Capture.</summary>
public static class CustomOcrApiModes
{
    public const string OpenAiVision = "OpenAiVision";
    public const string MultipartForm = "MultipartForm";
    public const string JsonBase64 = "JsonBase64";
}

/// <summary>One word recognized by <see cref="ScreenOcrService"/>, in native capture image pixels.</summary>
public sealed record OcrDetectedWord(
    string Text,
    PixelRect Bounds);

/// <summary>One text line recognized by <see cref="ScreenOcrService"/>, in native capture image pixels.</summary>
public sealed record OcrDetectedLine(
    string Text,
    PixelRect Bounds,
    IReadOnlyList<OcrDetectedWord> Words)
{
    public int CharOffset { get; init; }
    public int CharLength { get; init; }
}

/// <summary>Complete OCR output for a captured image.</summary>
public sealed record ScreenOcrResult(
    string Text,
    IReadOnlyList<OcrDetectedLine> Lines,
    string EngineLabel,
    string LanguageTag,
    bool UsedAiVision,
    string? Warning = null)
{
    public int LineCount => string.IsNullOrEmpty(Text)
        ? 0
        : Lines.Count > 0
            ? Lines.Count
            : Text.Split('\n').Length;

    public int CharacterCount => Text?.Length ?? 0;
}
