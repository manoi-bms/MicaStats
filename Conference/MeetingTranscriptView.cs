using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using Kil0bitSystemMonitor.Services.Localization;
using RichTextBox = System.Windows.Controls.RichTextBox;

namespace Kil0bitSystemMonitor.Conference;

using Services.Conference;

/// <summary>Selectable conversation text with compact source/time labels and incremental updates.</summary>
public sealed class MeetingTranscriptView : RichTextBox
{
    private readonly List<object> _rows = new();
    private readonly List<Block> _blocks = new();

    public MeetingTranscriptView()
    {
        IsReadOnly = true;
        IsUndoEnabled = false;
        Document.Blocks.Clear();
        Document.PagePadding = new Thickness(0);
        Document.LineHeight = 24;
        Document.FontSize = 15;
        Document.SetResourceReference(TextElement.ForegroundProperty, "Ask.Ink");
    }

    internal string Text => new TextRange(Document.ContentStart, Document.ContentEnd).Text;

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        Document.PagePadding = new Thickness(0);
    }

    internal void SetTranscript(IReadOnlyList<MeetingSegment> segments, IReadOnlyList<MeetingGap> gaps)
    {
        var rows = segments.Select(segment => (segment.Start, Value: (object)segment))
            .Concat(gaps.Select(gap => (gap.Start, Value: (object)gap)))
            .OrderBy(row => row.Start).Select(row => row.Value).ToArray();
        int unchanged = 0;
        while (unchanged < rows.Length && unchanged < _rows.Count && Equals(rows[unchanged], _rows[unchanged]))
            unchanged++;
        if (unchanged == rows.Length && unchanged == _rows.Count) return;

        double offset = VerticalOffset;
        bool followLatest = Selection.IsEmpty && offset + ViewportHeight >= ExtentHeight - 8;
        BeginChange();
        try
        {
            // Preserve unchanged blocks and selections during normal appends. A late ASR result
            // or a completed listening gap rebuilds only the affected chronological tail.
            for (int i = _blocks.Count - 1; i >= unchanged; i--)
            {
                Document.Blocks.Remove(_blocks[i]);
                _blocks.RemoveAt(i);
                _rows.RemoveAt(i);
            }
            for (int i = unchanged; i < rows.Length; i++)
            {
                Block block = rows[i] is MeetingSegment segment
                    ? CreateSegment(segment, StartsTurn(segment, i > 0 ? rows[i - 1] : null), first: i == 0)
                    : CreateGap((MeetingGap)rows[i]);
                Document.Blocks.Add(block);
                _blocks.Add(block);
                _rows.Add(rows[i]);
            }
        }
        finally { EndChange(); }

        if (followLatest) ScrollToEnd();
        else ScrollToVerticalOffset(offset);
    }

    internal bool SelectSegment(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i] is MeetingSegment segment && string.Equals(segment.Id, id, StringComparison.Ordinal))
            {
                Block block = _blocks[i];
                Selection.Select(block.ContentStart, block.ContentEnd);
                block.BringIntoView();
                Focus();
                return true;
            }
        }
        return false;
    }

    /// <summary>A new turn starts when the source changes, after a listening gap, or after a pause.</summary>
    private static bool StartsTurn(MeetingSegment segment, object? previous) =>
        previous is not MeetingSegment before || before.Source != segment.Source ||
        segment.Start - (before.Start + before.Duration) > TurnPause;

    private static readonly TimeSpan TurnPause = TimeSpan.FromSeconds(30);

    private static Block CreateSegment(MeetingSegment segment, bool startsTurn, bool first)
    {
        bool microphone = segment.Source == MeetingSource.Microphone;
        string sourceBrush = microphone ? "Ask.Accent" : "Ask.Muted";
        // One block per recognized chunk; chunks of the same turn share a continuous side bar.
        var section = new Section
        {
            Margin = new Thickness(0, startsTurn && !first ? 14 : 0, 0, 0),
            Padding = new Thickness(12, 0, 0, 6),
            BorderThickness = new Thickness(3, 0, 0, 0),
            ToolTip = $"{Time(segment.Start)}–{Time(segment.Start + segment.Duration)}",
        };
        section.SetResourceReference(Block.BorderBrushProperty, sourceBrush);

        if (startsTurn)
        {
            var header = new Paragraph { Margin = new Thickness(0, 0, 0, 2), FontSize = 12, LineHeight = 18 };
            var source = new Run(UiText.Tr(microphone ? "🎤 Microphone" : "🔊 Conference audio"))
            {
                FontWeight = FontWeights.SemiBold,
                ToolTip = UiText.Format("Source reference: {0}", segment.Id),
            };
            source.SetResourceReference(TextElement.ForegroundProperty, sourceBrush);
            header.Inlines.Add(source);
            var time = new Run($"  ·  {Time(segment.Start)}");
            time.SetResourceReference(TextElement.ForegroundProperty, "Ask.Muted");
            header.Inlines.Add(time);
            section.Blocks.Add(header);
        }

        var text = new Paragraph(new Run(segment.Text)) { Margin = new Thickness(0), FontSize = 15, LineHeight = 24 };
        section.Blocks.Add(text);

        var comparison = segment.Comparison;
        if (comparison == null) return section;
        bool agreement = comparison.Asr1Succeeded && comparison.Asr2Succeeded &&
            comparison.Asr1Text.Length > 0 && comparison.Asr2Text.Length > 0 && comparison.AlternativeText == null;
        if (agreement)
        {
            var agree = new Run(UiText.Tr("  ✓ ASR2 = ASR1")) { FontSize = 11, ToolTip = UiText.Tr("Both ASR services agree") };
            agree.SetResourceReference(TextElement.ForegroundProperty, "Ask.Muted");
            text.Inlines.Add(agree);
        }
        else if (comparison.AlternativeText is { } alternative)
        {
            // A different reading sits in a quiet box under the text, so the main line stays easy to read.
            var heard = new Run(UiText.Tr("ASR1 heard:")) { FontWeight = FontWeights.SemiBold };
            heard.SetResourceReference(TextElement.ForegroundProperty, "Ask.Amber");
            var box = new Paragraph
            {
                FontSize = 13,
                LineHeight = 20,
                Margin = new Thickness(0, 4, 0, 0),
                Padding = new Thickness(8, 3, 8, 3),
                ToolTip = comparison.Notice,
            };
            box.Inlines.Add(heard);
            box.Inlines.Add(new Run(" " + alternative));
            box.SetResourceReference(Block.BackgroundProperty, "Ask.ChipBack");
            box.SetResourceReference(TextElement.ForegroundProperty, "Ask.Ink");
            section.Blocks.Add(box);
        }
        else
        {
            var notice = new Paragraph(new Run("⚠ " + comparison.Notice))
            {
                FontSize = 11,
                LineHeight = 16,
                Margin = new Thickness(0, 2, 0, 0),
            };
            notice.SetResourceReference(TextElement.ForegroundProperty, "Ask.Amber");
            section.Blocks.Add(notice);
        }
        return section;
    }

    private static Block CreateGap(MeetingGap gap)
    {
            var paragraph = new Paragraph(new Run(UiText.Format("⏸ Listening gap   {0}–{1} · Not transcribed", Time(gap.Start), gap.End is { } end ? Time(end) : UiText.Tr("ongoing"))))
        {
            FontSize = 12,
            Margin = new Thickness(0, 14, 0, 0),
            TextAlignment = TextAlignment.Center,
        };
        paragraph.SetResourceReference(TextElement.ForegroundProperty, "Ask.Amber");
        return paragraph;
    }

    private static string Time(TimeSpan time) => time.ToString(time.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture);
}
