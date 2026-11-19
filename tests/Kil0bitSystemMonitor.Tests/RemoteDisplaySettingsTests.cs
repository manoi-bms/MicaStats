using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Linq;
using Kil0bitSystemMonitor.Companion;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Localization;
using Kil0bitSystemMonitor.Services.RemoteDisplay;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Path = System.IO.Path;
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

    [Fact]
    public void enter_key_commits_port_and_adb_path_and_warns_on_out_of_range_port() => UiThread.Run(() =>
    {
        var config = new AppConfig();
        var panel = new RemoteDisplayPanel();
        panel.Load(null, config);

        panel.AdbPathBox.Text = @"C:\sdk\platform-tools\adb.exe";
        Press(panel.AdbPathBox, Key.Enter);
        Assert.Equal(@"C:\sdk\platform-tools\adb.exe", config.RemoteDisplayAdbPath);

        panel.PortBox.Text = "51234";
        Press(panel.PortBox, Key.Enter);
        Assert.Equal(51234, config.RemoteDisplayPort);
        Assert.Equal(Visibility.Collapsed, panel.PortHintText.Visibility);

        panel.PortBox.Text = "65535";
        Press(panel.PortBox, Key.Enter);
        Assert.Equal(51234, config.RemoteDisplayPort);
        Assert.Equal("51234", panel.PortBox.Text);
        Assert.Equal(Visibility.Visible, panel.PortHintText.Visibility);
        Assert.Equal(UiText.Tr("Enter a port number from 1024 to 65534."), panel.PortHintText.Text);

        panel.PortBox.Text = "80";
        Press(panel.PortBox, Key.Enter);
        Assert.Equal(51234, config.RemoteDisplayPort);
        Assert.Equal(Visibility.Visible, panel.PortHintText.Visibility);

        panel.PortBox.Text = "52000";
        Press(panel.PortBox, Key.Enter);
        Assert.Equal(52000, config.RemoteDisplayPort);
        Assert.Equal(Visibility.Collapsed, panel.PortHintText.Visibility);
    });

    [Fact]
    public void devices_list_shows_connected_now_and_remove_device_updates_list() => UiThread.Run(() =>
    {
        var config = new AppConfig { RemoteDisplayEnabled = true };
        var host = Host(config);
        host.Trust.Trust("phone-1", "OPPO A31");
        host.Trust.Trust("tab-1", "Galaxy Tab");

        var panel = new RemoteDisplayPanel();
        panel.Load(host, config);
        panel.Refresh(new RemoteDisplayStatus(
            Running: true,
            Error: null,
            Port: 47615,
            ConnectedNames: ["OPPO A31"],
            UsbPhones: [],
            AdbFound: false,
            PendingRequest: null));

        var rows = Assert.IsAssignableFrom<IReadOnlyList<RemoteDisplayPanel.DeviceRow>>(panel.DevicesList.ItemsSource);
        Assert.Equal(2, rows.Count);
        var connectedRow = Assert.Single(rows, r => r.Id == "phone-1");
        var idleRow = Assert.Single(rows, r => r.Id == "tab-1");
        Assert.True(connectedRow.IsConnected);
        Assert.Equal(Visibility.Visible, connectedRow.ConnectedVisibility);
        Assert.Equal(UiText.Tr("Connected"), connectedRow.ConnectedBadge);
        Assert.False(idleRow.IsConnected);
        Assert.Equal(Visibility.Collapsed, idleRow.ConnectedVisibility);
        Assert.NotEqual(connectedRow.Detail, idleRow.Detail);

        panel.RemoveDevice("phone-1");
        var remaining = Assert.IsAssignableFrom<IReadOnlyList<RemoteDisplayPanel.DeviceRow>>(panel.DevicesList.ItemsSource);
        Assert.Single(remaining);
        Assert.Equal("tab-1", remaining[0].Id);
        Assert.False(host.Trust.Knows("phone-1"));
        panel.Detach();
    });

    [Fact]
    public Task inline_active_pair_code_panel_shows_formatted_code_and_check_code() => UiThread.RunAsync(async () =>
    {
        string certPath = Path.Combine(Path.GetTempPath(), "micastats-display-tests", Guid.NewGuid().ToString("N") + ".cert");
        Directory.CreateDirectory(Path.GetDirectoryName(certPath)!);
        int port = FreePort();

        var config = new AppConfig { RemoteDisplayEnabled = true, RemoteDisplayPort = port, RemoteDisplayAdbEnabled = false };
        await using var host = new RemoteDisplayHost(config, new RemoteDisplayHostServices(
            () => DisplayCertificate.LoadOrCreate(certPath), null, new SystemNetworkChanges(),
            new HiddenProcessRunner(), _ => null, TimeProvider.System, IPAddress.Loopback, "Laptop") { ProbePort = 0 });
        var panel = new RemoteDisplayPanel();
        try
        {
            await host.ApplyAsync();
            Assert.NotNull(host.CheckCode);
            Assert.NotNull(host.Pairing.Request("phone-2", "Pixel 9", "192.168.1.77"));

            panel.Load(host, config);
            Assert.True(panel.PairButton.IsEnabled);
            Assert.Equal(Visibility.Collapsed, panel.ActivePairCodePanel.Visibility);

            Assert.True(host.AcceptPairing());
            panel.Refresh();

            string code = host.Pairing.CurrentCode!;
            Assert.Equal(6, code.Length);
            Assert.Equal(Visibility.Visible, panel.ActivePairCodePanel.Visibility);
            Assert.Equal(code[..3] + " " + code[3..], panel.ActivePairCodeText.Text);
            Assert.Equal(Visibility.Visible, panel.ActiveCheckCodeText.Visibility);
            Assert.Contains(host.CheckCode!, panel.ActiveCheckCodeText.Text);
        }
        finally
        {
            panel.Detach();
            try { File.Delete(certPath); } catch { }
        }
    });

    private static int FreePort()
    {
        for (int attempt = 0; attempt < 30; attempt++)
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            if (port is >= 1024 and <= 65534) return port;
        }
        throw new InvalidOperationException("No free port in 1024..65534.");
    }

    private static void Press(UIElement target, Key key) =>
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new NoSource(), 0, key) { RoutedEvent = Keyboard.KeyDownEvent });

    private sealed class NoSource : PresentationSource
    {
        public override Visual? RootVisual { get; set; }
        public override bool IsDisposed => false;
        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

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
