using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Data;
using System.Xml.Linq;
using Kil0bitSystemMonitor.Helpers;
using Kil0bitSystemMonitor.Services.Localization;
using Kil0bitSystemMonitor.ViewModels;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

[Collection("UiTextGlobal")]
public sealed class OtherUiLocalizationTests
{
    [Fact]
    public void Process_sort_key_survives_Thai_header_and_column_reordering()
    {
        UiThread.Run(() =>
        {
            string previous = UiText.Language;
            try
            {
                UiText.SetLanguage("th");
                var memory = new GridViewColumn { Header = UiText.Tr("Memory") };
                ProcessSortKey.SetKey(memory, "Memory");
                var name = new GridViewColumn { Header = UiText.Tr("Name") };
                ProcessSortKey.SetKey(name, "Name");
                var view = new GridView();
                view.Columns.Add(name);
                view.Columns.Add(memory);

                view.Columns.Remove(memory);
                view.Columns.Insert(0, memory);

                Assert.Equal("หน่วยความจำ", memory.Header);
                Assert.Equal("Memory", ProcessSortKey.GetKey(memory));
                Assert.Equal(ProcessSortColumn.Memory,
                    TaskManagerViewModel.ColumnFor(ProcessSortKey.GetKey(memory)));

                var converter = new ProcessSortGlyphConverter();
                Assert.Equal("▲", converter.Convert(
                    new object[] { ProcessSortKey.GetKey(memory), ProcessSortColumn.Memory, false },
                    typeof(string), null!, CultureInfo.InvariantCulture));
                Assert.Equal("เรียงจากน้อยไปมาก", converter.Convert(
                    new object[] { ProcessSortKey.GetKey(memory), ProcessSortColumn.Memory, false, UiText.Language },
                    typeof(string), "Description", CultureInfo.InvariantCulture));

                var description = new TextBlock();
                var binding = new MultiBinding { Converter = converter, ConverterParameter = "Description" };
                binding.Bindings.Add(new System.Windows.Data.Binding { Source = ProcessSortKey.GetKey(memory) });
                binding.Bindings.Add(new System.Windows.Data.Binding { Source = ProcessSortColumn.Memory });
                binding.Bindings.Add(new System.Windows.Data.Binding { Source = false });
                binding.Bindings.Add(new System.Windows.Data.Binding(nameof(UiTextProvider.Language)) { Source = UiText.Provider });
                description.SetBinding(TextBlock.TextProperty, binding);
                Assert.Equal("เรียงจากน้อยไปมาก", description.Text);
                UiText.SetLanguage("en");
                Assert.Equal("Sorted ascending", description.Text);
                Assert.Equal(ProcessSortColumn.Memory,
                    TaskManagerViewModel.ColumnFor(ProcessSortKey.GetKey(memory)));
            }
            finally
            {
                UiText.SetLanguage(previous);
            }
        });
    }

    [Fact]
    public void Layout_enum_attributes_in_Xaml_never_use_localized_text()
    {
        string root = PadWindowTests.RepoRoot();
        XDocument statsPanel = XDocument.Load(Path.Combine(root, "StatsPanelWindow.xaml"));
        Assert.Equal("Height", (string?)statsPanel.Root?.Attribute("SizeToContent"));

        var enumAttributes = new HashSet<string>(StringComparer.Ordinal)
        {
            "SizeToContent",
            "Visibility",
            "Orientation",
            "HorizontalAlignment",
            "VerticalAlignment",
        };

        var violations = new List<string>();
        foreach (string file in Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(segment =>
                    segment is "bin" or "obj" or "tests" or "artifacts" or ".git" or "android" or ".scratch"))
                continue;

            foreach (XElement element in XDocument.Load(file).Descendants())
            {
                foreach (XAttribute attribute in element.Attributes())
                {
                    if (enumAttributes.Contains(attribute.Name.LocalName) &&
                        attribute.Value.Contains("{loc:Text", StringComparison.Ordinal))
                    {
                        violations.Add($"{relative}: {element.Name.LocalName}.{attribute.Name.LocalName}={attribute.Value}");
                    }
                }

                if (element.Name.LocalName == "Setter" &&
                    (string?)element.Attribute("Property") is string prop &&
                    enumAttributes.Contains(prop) &&
                    ((string?)element.Attribute("Value"))?.Contains("{loc:Text", StringComparison.Ordinal) == true)
                {
                    violations.Add($"{relative}: Setter({prop})={element.Attribute("Value")?.Value}");
                }
            }
        }

        Assert.Empty(violations);
    }
}
