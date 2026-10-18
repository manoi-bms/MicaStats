using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Kil0bitSystemMonitor.Companion;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.RemoteDisplay;
using Xunit;

namespace Kil0bitSystemMonitor.Tests;

public sealed class RemoteDisplaySettingsTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void settings_page_markup_has_switch_pair_button_device_list_and_usb_section()
    {
        XDocument panel = UiMarkup.Load(Path.Combine("Companion", "RemoteDisplayPanel.xaml"));
        var names = panel.Descendants().Select(e => e.Attribute(X + "Name")?.Value).Where(n => n != null).ToHashSet();
        foreach (string name in new[] { "EnabledToggle", "StatusText", "PairButton", "DevicesList", "AdbToggle", "AdbPathBox", "PortBox", "PlatformToolsLink" })
            Assert.Contains(name, names);

        XDocument settings = UiMarkup.Load("SettingsWindow.xaml");
        Assert.Single(settings.Descendants(), e => e.Name.LocalName == "NavigationViewItem" && e.Attribute("Tag")?.Value == "RemoteDisplay");
        Assert.Single(settings.Descendants(), e => e.Name.LocalName == "RemoteDisplayPanel");
    }

    [Fact]
    public void panel_switches_write_the_settings() => UiThread.Run(() =>
    {
        var config = new AppConfig();
        var panel = new RemoteDisplayPanel();
        panel.Load(null, config);

        panel.EnabledToggle.IsOn = true;
        panel.AdbToggle.IsOn = false;
        panel.PortBox.Text = "50000";
        panel.PortBox.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.UIElement.LostFocusEvent));

        Assert.True(config.RemoteDisplayEnabled);
        Assert.False(config.RemoteDisplayAdbEnabled);
        Assert.Equal(50000, config.RemoteDisplayPort);
    });

    private static RemoteDisplayHost Host(AppConfig config) => new(config, new RemoteDisplayHostServices(
        () => throw new InvalidOperationException("not started"), null, new SystemNetworkChanges(),
        new HiddenProcessRunner(), _ => null, TimeProvider.System, IPAddress.Loopback, "Laptop"));

    [Fact]
    public void pair_notice_shows_the_code_after_pair() => UiThread.Run(() =>
    {
        var host = Host(new AppConfig());
        var request = host.Pairing.Request("phone-1", "OPPO A31", "192.168.1.50")!;
        var notice = RemoteDisplayPairWindow.Create(host, request);
        try
        {
            notice.ClickPair();

            Assert.NotNull(notice.ShownCode);
            Assert.Equal(host.Pairing.CurrentCode, notice.ShownCode);
        }
        finally { notice.Close(); }
    });

    [Fact]
    public void not_now_declines_the_request() => UiThread.Run(() =>
    {
        var host = Host(new AppConfig());
        var request = host.Pairing.Request("phone-1", "OPPO A31", "192.168.1.50")!;
        var notice = RemoteDisplayPairWindow.Create(host, request);

        notice.ClickNotNow();

        Assert.Null(host.Pairing.PendingRequest);
        Assert.Null(host.Pairing.Request("phone-1", "OPPO A31", "192.168.1.50"));
    });

    [Fact]
    public void every_new_string_has_thai()
    {
        string root = PadWindowTests.RepoRoot();
        var thai = new Dictionary<string, string>();
        foreach (string file in Directory.GetFiles(Path.Combine(root, "Services", "Localization", "Catalogs"), "*.json"))
            foreach (var entry in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file))!)
                thai[entry.Key] = entry.Value;
        var literal = new Regex(@"UiText\.(?:Tr|Format)\(\s*""((?:[^""\\]|\\.)*)""");
        string[] sources = ["RemoteDisplayPairWindow.cs", Path.Combine("Companion", "RemoteDisplayPanel.xaml.cs")];
        var missing = sources
            .SelectMany(source => literal.Matches(File.ReadAllText(Path.Combine(root, source))).Select(m => Regex.Unescape(m.Groups[1].Value)))
            .Where(key => !thai.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            .Distinct()
            .ToList();

        Assert.True(missing.Count == 0, "Missing Thai: " + string.Join(" | ", missing));
    }
}
