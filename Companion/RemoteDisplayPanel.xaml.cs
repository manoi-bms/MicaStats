using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services.Localization;
using Kil0bitSystemMonitor.Services.RemoteDisplay;
using Button = System.Windows.Controls.Button;
using UserControl = System.Windows.Controls.UserControl;

namespace Kil0bitSystemMonitor.Companion;

/// <summary>Settings &gt; Phone &amp; tablet display.</summary>
public partial class RemoteDisplayPanel : UserControl
{
    private RemoteDisplayHost? _host;
    private AppConfig? _config;
    private bool _loading;

    public sealed record DeviceRow(string Id, string Name, string Detail);

    public RemoteDisplayPanel()
    {
        InitializeComponent();
        Unloaded += (_, _) => Detach();
    }

    public void Load(RemoteDisplayHost? host, AppConfig config)
    {
        Detach();
        _host = host;
        _config = config;
        _loading = true;
        try
        {
            EnabledToggle.IsOn = config.RemoteDisplayEnabled;
            AdbToggle.IsOn = config.RemoteDisplayAdbEnabled;
            AdbPathBox.Text = config.RemoteDisplayAdbPath;
            PortBox.Text = config.RemoteDisplayPort.ToString(CultureInfo.InvariantCulture);
        }
        finally { _loading = false; }
        if (_host != null) _host.Changed += OnHostChanged;
        Refresh();
    }

    public void Detach()
    {
        if (_host != null) _host.Changed -= OnHostChanged;
        _host = null;
    }

    private void OnHostChanged() => Dispatcher.BeginInvoke(Refresh);

    internal void Refresh()
    {
        if (_config == null) return;
        var status = _host?.Status;
        bool on = _config.RemoteDisplayEnabled;
        StatusText.Text = !on ? UiText.Tr("Off. No port is open and this PC is not announced on the network.")
            : status?.Error is { } error ? UiText.Format("Could not start: {0}. Try another port.", UiText.Tr(error))
            : status?.Running == true
                ? status.Connected == 0 ? UiText.Tr("On. Waiting for a device.")
                  : UiText.Format("On. Showing on: {0}", string.Join(", ", status.ConnectedNames))
            : UiText.Tr("Starting…");
        AddressText.Text = on ? UiText.Format("This PC: {0} · port {1}", string.Join(", ", LocalAddresses()), _config.RemoteDisplayPort) : "";

        var pending = status?.PendingRequest;
        PairButton.IsEnabled = pending != null;
        PairText.Text = pending != null ? UiText.Format("{0} is waiting to pair.", pending.DeviceName)
            : _host?.Pairing.CurrentCode is { } code ? UiText.Format("Code: {0}", code) : "";

        var rows = _config.RemoteDisplayDevices
            .OrderByDescending(d => d.LastSeen)
            // Invariant culture: a Thai locale would stamp Buddhist-era years.
            .Select(d => new DeviceRow(d.Id, d.Name, UiText.Format("Last seen {0}",
                d.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))))
            .ToList();
        DevicesList.ItemsSource = rows;
        NoDevicesText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        AdbStatusText.Text = !_config.RemoteDisplayAdbEnabled ? UiText.Tr("USB is off.")
            : status?.AdbFound == false || (status == null && AdbBridge.FindAdb(_config.RemoteDisplayAdbPath) == null)
                ? UiText.Tr("adb was not found. Install platform-tools or set its location below.")
                : UiText.Tr("adb found.");
        var phones = status?.UsbPhones ?? Array.Empty<AdbPhone>();
        UsbPhonesText.Text = phones.Count == 0 ? UiText.Tr("No phone with USB debugging is connected.")
            : string.Join(" · ", phones.Select(p => p.State switch
            {
                AdbState.Authorized => UiText.Format("{0}: connected", p.Model),
                AdbState.Unauthorized => UiText.Format("{0}: allow USB debugging on the phone", p.Model),
                _ => UiText.Format("{0}: offline", p.Model),
            }));
    }

    /// <summary>IPv4 addresses of the Wi-Fi and Ethernet adapters that are up.</summary>
    private static IEnumerable<string> LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .Distinct()
                .ToArray();
        }
        catch (NetworkInformationException)
        {
            return Array.Empty<string>();
        }
    }

    private void OnEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || _config == null) return;
        _config.RemoteDisplayEnabled = EnabledToggle.IsOn;
        Refresh();
    }

    private void OnAdbToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || _config == null) return;
        _config.RemoteDisplayAdbEnabled = AdbToggle.IsOn;
        Refresh();
    }

    private void OnAdbPathChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _config == null) return;
        _config.RemoteDisplayAdbPath = AdbPathBox.Text;
        Refresh();
    }

    private void OnBrowseAdb(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "adb.exe|adb.exe", Title = UiText.Tr("Find adb.exe") };
        if (dialog.ShowDialog() != true || _config == null) return;
        AdbPathBox.Text = dialog.FileName;
        _config.RemoteDisplayAdbPath = dialog.FileName;
        Refresh();
    }

    private void OnPortChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _config == null) return;
        if (int.TryParse(PortBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port))
            _config.RemoteDisplayPort = port;
        PortBox.Text = _config.RemoteDisplayPort.ToString(CultureInfo.InvariantCulture);
        Refresh();
    }

    private void OnPair(object sender, RoutedEventArgs e)
    {
        if (_host?.Pairing.PendingRequest is { } request) RemoteDisplayPairWindow.ShowFor(_host, request);
        Refresh();
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        if (_host != null) _host.Trust.Remove(id);
        else if (_config != null) _config.RemoteDisplayDevices = _config.RemoteDisplayDevices.Where(d => d.Id != id).ToList();
        Refresh();
    }

    private void OnOpenLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
