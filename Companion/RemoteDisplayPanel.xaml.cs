using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using Kil0bitSystemMonitor.Helpers;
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
    private bool _updatingPortBox;
    private bool _portEdited;
    private bool _portInvalid;

    public sealed record DeviceRow(string Id, string Name, string Detail, bool IsConnected = false, string ConnectedBadge = "")
    {
        public Visibility ConnectedVisibility => IsConnected ? Visibility.Visible : Visibility.Collapsed;
    }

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
        _portEdited = false;
        _portInvalid = false;
        _loading = true;
        try
        {
            EnabledToggle.IsOn = config.RemoteDisplayEnabled;
            AdbToggle.IsOn = config.RemoteDisplayAdbEnabled;
            BluetoothToggle.IsOn = config.RemoteDisplayBluetoothEnabled;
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

    private void OnHostChanged() => Dispatcher.BeginInvoke(new Action(Refresh));

    internal void Refresh() => Refresh(_host?.Status);

    internal void Refresh(RemoteDisplayStatus? status)
    {
        if (_config == null) return;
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
        string? activeCode = _host?.Pairing.CurrentCode;
        PairText.Text = pending != null ? UiText.Format("{0} is waiting to pair.", pending.DeviceName) : "";
        if (activeCode is { Length: > 0 } code)
        {
            ActivePairCodePanel.Visibility = Visibility.Visible;
            ActivePairCodeText.Text = code.Length == 6 ? code[..3] + " " + code[3..] : code;
            if (_host?.CheckCode is { Length: > 0 } check)
            {
                ActiveCheckCodeText.Text = UiText.Format("Check code: {0} — must match on the device.", check);
                ActiveCheckCodeText.Visibility = Visibility.Visible;
            }
            else
            {
                ActiveCheckCodeText.Text = "";
                ActiveCheckCodeText.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            ActivePairCodePanel.Visibility = Visibility.Collapsed;
            ActivePairCodeText.Text = "";
            ActiveCheckCodeText.Text = "";
            ActiveCheckCodeText.Visibility = Visibility.Collapsed;
        }

        var rows = _config.RemoteDisplayDevices
            .OrderByDescending(d => d.LastSeen)
            .Select(d =>
            {
                // Invariant culture: a Thai locale would stamp Buddhist-era years.
                string seen = d.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                bool connected = status?.ConnectedNames.Contains(d.Name, StringComparer.OrdinalIgnoreCase) == true;
                string detail = connected
                    ? UiText.Format("Connected now · Last seen {0}", seen)
                    : UiText.Format("Last seen {0}", seen);
                return new DeviceRow(d.Id, d.Name, detail, connected, connected ? UiText.Tr("Connected") : "");
            })
            .ToList();
        DevicesList.ItemsSource = rows;
        NoDevicesText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        PortHintText.Text = _portInvalid ? UiText.Tr("Enter a port number from 1024 to 65534.") : "";
        PortHintText.Visibility = _portInvalid ? Visibility.Visible : Visibility.Collapsed;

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

        BluetoothStatusText.Text = !_config.RemoteDisplayBluetoothEnabled ? UiText.Tr("Bluetooth is off.")
            : !on ? UiText.Tr("Turn on Phone & tablet display above to accept Bluetooth connections.")
            : status?.BluetoothListening == true ? UiText.Tr("Bluetooth ready. Paired phones can connect automatically.")
            : UiText.Tr("Bluetooth radio is off or unavailable on this PC.");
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

    private void OnBluetoothToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || _config == null) return;
        _config.RemoteDisplayBluetoothEnabled = BluetoothToggle.IsOn;
        Refresh();
    }

    private void OnAdbPathChanged(object sender, RoutedEventArgs e) => CommitAdbPath();

    private void OnAdbPathKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        CommitAdbPath();
        e.Handled = true;
    }

    private void CommitAdbPath()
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

    private void OnPortTextEdited(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loading || _updatingPortBox) return;
        _portEdited = true;
    }

    private void OnPortChanged(object sender, RoutedEventArgs e) => CommitPort(explicitSubmit: false);

    private void OnPortKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        CommitPort(explicitSubmit: true);
        e.Handled = true;
    }

    private void CommitPort(bool explicitSubmit)
    {
        if (_loading || _config == null) return;
        if (!explicitSubmit && !_portEdited && _portInvalid) return;

        string text = PortBox.Text.Trim();
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) &&
            port is >= 1024 and <= 65534)
        {
            _portInvalid = false;
            _config.RemoteDisplayPort = port;
        }
        else
        {
            _portInvalid = true;
        }

        _updatingPortBox = true;
        try { PortBox.Text = _config.RemoteDisplayPort.ToString(CultureInfo.InvariantCulture); }
        finally { _updatingPortBox = false; }
        _portEdited = false;
        Refresh();
    }

    private void OnPair(object sender, RoutedEventArgs e)
    {
        if (_host?.AcceptPairing() == true) ToastStack.CloseAll<RemoteDisplayPairWindow>();
        Refresh();
    }

    internal void RemoveDevice(string id)
    {
        if (_host != null) _host.Trust.Remove(id);
        else if (_config != null) _config.RemoteDisplayDevices = _config.RemoteDisplayDevices.Where(d => d.Id != id).ToList();
        Refresh();
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _config == null) return;
        string deviceName = _config.RemoteDisplayDevices.FirstOrDefault(d => d.Id == id)?.Name ?? id;
        var dialog = new ModernWpf.Controls.ContentDialog
        {
            Title = UiText.Format("Remove {0}?", deviceName),
            Content = UiText.Tr("This device will disconnect immediately and will need a new pairing code to watch this PC again."),
            PrimaryButtonText = UiText.Tr("Remove"),
            CloseButtonText = UiText.Tr("Cancel"),
            DefaultButton = ModernWpf.Controls.ContentDialogButton.Close,
        };
        ModernWpf.ThemeManager.SetRequestedTheme(dialog, ModernWpf.ElementTheme.Dark);
        if (await dialog.ShowAsync() != ModernWpf.Controls.ContentDialogResult.Primary) return;
        RemoveDevice(id);
    }

    private void OnOpenLink(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
