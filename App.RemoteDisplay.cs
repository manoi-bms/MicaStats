using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Kil0bitSystemMonitor.Models;
using Kil0bitSystemMonitor.Services;
using Kil0bitSystemMonitor.Services.Diagnostics;
using Kil0bitSystemMonitor.Services.RemoteDisplay;

namespace Kil0bitSystemMonitor;

/// <summary>Phone &amp; tablet display: feeds the host and shows the pairing notice.</summary>
public partial class App
{
    public static RemoteDisplayHost? RemoteDisplay { get; private set; }
    private AppConfig? _remoteDisplayConfig;
    private bool _remoteDisplayRetainsSampler;

    private void StartRemoteDisplay(ConfigService config)
    {
        _remoteDisplayConfig = config.Config;
        var host = new RemoteDisplayHost(config.Config, RemoteDisplayHostServices.Default());
        RemoteDisplay = host;
        host.Pairing.Requested += request => Dispatcher.BeginInvoke(() => RemoteDisplayPairWindow.ShowFor(host, request));
        host.Changed += () => Dispatcher.BeginInvoke(UpdateRemoteDisplaySampler);
        config.Config.PropertyChanged += OnRemoteDisplaySettingsChanged;
        if (m_history != null) m_history.Updated += OnRemoteDisplayMetrics;
        if (s_alerts != null) s_alerts.Raised += OnRemoteDisplayAlert;
        _ = host.ApplyAsync();
    }

    private void OnRemoteDisplaySettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppConfig.RemoteDisplayEnabled) or nameof(AppConfig.RemoteDisplayPort)
            or nameof(AppConfig.RemoteDisplayAdbEnabled) or nameof(AppConfig.RemoteDisplayAdbPath)
            or nameof(AppConfig.RemoteDisplayBluetoothEnabled))
            _ = RemoteDisplay?.ApplyAsync();
    }

    private void OnRemoteDisplayMetrics()
    {
        if (RemoteDisplay is not { } host || m_history?.Latest is not { } metrics || _remoteDisplayConfig == null) return;
        // "Auto" and "Default" are settings, not names; the adapter Windows reports reads better.
        string gpu = _remoteDisplayConfig.GpuAdapter is { Length: > 0 } name && name is not ("Auto" or "Default") ? name
            : SystemInfoProvider.IsResolved ? SystemInfoProvider.Current.GpuName : "GPU";
        try { host.Publish(metrics, s_alerts?.Rules ?? Array.Empty<AlertRule>(), gpu); }
        catch (Exception) { /* One bad tick is skipped; it never reaches the dispatcher. */ }
    }

    private void OnRemoteDisplayAlert(AlertEvent alert) => RemoteDisplay?.PublishAlert(alert);

    /// <summary>Samples processes only while a device that shows them is connected.</summary>
    private void UpdateRemoteDisplaySampler()
    {
        bool wanted = RemoteDisplay?.AnyWantsProcesses == true;
        if (wanted == _remoteDisplayRetainsSampler) return;
        _remoteDisplayRetainsSampler = wanted;
        if (wanted)
        {
            SharedProcessSampler.Updated += OnRemoteDisplayProcesses;
            SharedProcessSampler.Retain();
        }
        else
        {
            SharedProcessSampler.Updated -= OnRemoteDisplayProcesses;
            SharedProcessSampler.Release();
        }
    }

    private void OnRemoteDisplayProcesses() =>
        RemoteDisplay?.PublishProcesses(SharedProcessSampler.TopByCpu
            .Select(p => new DisplayProcess(p.Name, Math.Round(p.CpuPercent, 1), Math.Round(p.WorkingSet / 1048576d)))
            .ToArray());

    private void StopRemoteDisplay()
    {
        if (_remoteDisplayConfig != null) _remoteDisplayConfig.PropertyChanged -= OnRemoteDisplaySettingsChanged;
        if (m_history != null) m_history.Updated -= OnRemoteDisplayMetrics;
        if (s_alerts != null) s_alerts.Raised -= OnRemoteDisplayAlert;
        if (_remoteDisplayRetainsSampler)
        {
            SharedProcessSampler.Updated -= OnRemoteDisplayProcesses;
            SharedProcessSampler.Release();
            _remoteDisplayRetainsSampler = false;
        }
        if (RemoteDisplay is { } host)
        {
            RemoteDisplay = null;
            // Bounded: quitting must not wait on a phone that stopped answering.
            Task.Run(async () => await host.DisposeAsync()).Wait(TimeSpan.FromSeconds(2));
        }
    }
}
