using System;
using System.Collections.Generic;

namespace Kil0bitSystemMonitor.Services.Capture;

/// <summary>An OCR recognition option shown in Settings and the Capture Editor OCR drawer.</summary>
public sealed record OcrLanguageOption(
    string Tag,
    string DisplayName,
    bool IsAiVision = false)
{
    public const string AutoTag = "";
    public const string AiVisionTag = "ai";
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
