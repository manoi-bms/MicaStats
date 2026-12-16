using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Pad;
using Xunit;
using DataFormats = System.Windows.DataFormats;
using DataObject = System.Windows.DataObject;

namespace Kil0bitSystemMonitor.Tests;

public sealed class PadFileDropTests : IDisposable
{
    private readonly string _tempDir;

    public PadFileDropTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "MicaPadDropTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void extract_dropped_files_filters_folders_and_ignores_plain_text_drags() => UiThread.Run(() =>
    {
        string fileA = Path.Combine(_tempDir, "notes.md");
        string subDir = Path.Combine(_tempDir, "folder");
        File.WriteAllText(fileA, "# Hello");
        Directory.CreateDirectory(subDir);

        var fileDrop = new DataObject(DataFormats.FileDrop, new[] { fileA, subDir });
        var extracted = MicaPadWindow.ExtractDroppedFiles(fileDrop);
        Assert.Equal([fileA], extracted);

        // Plain text drag (AvalonEdit internal drag-drop) must not be intercepted as a FileDrop.
        var textDrag = new DataObject(DataFormats.UnicodeText, "selected text");
        Assert.Empty(MicaPadWindow.ExtractDroppedFiles(textDrag));
    });

    [Fact]
    public void micapad_window_enables_allow_drop_and_opens_multiple_dragged_files_without_duplicates() => UiThread.Run(() =>
    {
        string file1 = Path.Combine(_tempDir, "first.txt");
        string file2 = Path.Combine(_tempDir, "second.json");
        string binary = Path.Combine(_tempDir, "raw.bin");
        File.WriteAllText(file1, "first file content");
        File.WriteAllText(file2, "{\"ok\":true}");
        File.WriteAllBytes(binary, [0x00, 0x01, 0x02, 0x03, 0x00, 0xFF]);

        var dispatcher = Dispatcher.CurrentDispatcher;
        using var env = new PadTestEnv(post: action => dispatcher.BeginInvoke(action));
        var window = new MicaPadWindow(env.Workspace, new AppConfig());
        try
        {
            window.LoadSession();
            Assert.True(window.AllowDrop);

            int opened = window.OpenDroppedFiles([file1, file2]);
            Assert.Equal(2, opened);
            Assert.Contains(env.Workspace.Open, n => string.Equals(n.Meta.SourcePath, file1, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(env.Workspace.Open, n => string.Equals(n.Meta.SourcePath, file2, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("{\"ok\":true}", window.Editor.Text);

            // Dropping file1 again reuses the existing tab instead of creating a duplicate tab.
            int tabsBefore = env.Workspace.Open.Count;
            window.OpenDroppedFiles([file1]);
            Assert.Equal(tabsBefore, env.Workspace.Open.Count);
            Assert.Equal("first file content", window.Editor.Text);

            // Dropping a binary file safely warns in the info bar instead of corrupting an editor tab.
            window.OpenDroppedFiles([binary]);
            Assert.Equal(Visibility.Visible, window.InfoBar.Visibility);
            Assert.Contains("binary", window.InfoText.Text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            window.CloseForExit();
        }
    });
}
