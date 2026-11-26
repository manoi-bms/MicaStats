package com.kil0bit.micastats.display.ui

import android.app.Application
import android.os.Build
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.kil0bit.micastats.display.discovery.ChannelResolver
import com.kil0bit.micastats.display.discovery.Discovery
import com.kil0bit.micastats.display.net.AlertNote
import com.kil0bit.micastats.display.net.BluetoothTunnel
import com.kil0bit.micastats.display.net.ConnectionState
import com.kil0bit.micastats.display.net.DisplayConnection
import com.kil0bit.micastats.display.net.KeystoreCredentialStore
import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.TlsOpener
import com.kil0bit.micastats.display.net.Via
import com.kil0bit.micastats.display.protocol.Protocol
import com.kil0bit.micastats.display.protocol.Snapshot
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/** Ties multi-channel discovery, automatic transport failover (USB / TCP-IP / Bluetooth) and pairing together. */
class AppViewModel(app: Application) : AndroidViewModel(app) {
    val tablet = app.resources.configuration.smallestScreenWidthDp >= 600
    private val store = KeystoreCredentialStore(app)
    val connection = DisplayConnection(viewModelScope, TlsOpener(appContext = app), store, deviceName(), wantsProcesses = true)
    val discovery = Discovery(app, viewModelScope, store)

    private val _picking = MutableStateFlow(true)
    /** True while the PC picker shows: first launch before auto-resolve finds a PC, or when the owner chose another PC. */
    val picking: StateFlow<Boolean> = _picking

    /** True only when the owner explicitly opened the picker, so auto-connect waits for their choice. */
    private var manualPickerRequested = false

    private val _bondedBluetoothPcs = MutableStateFlow<List<PcTarget>>(emptyList())
    val bondedBluetoothPcs: StateFlow<List<PcTarget>> = _bondedBluetoothPcs

    private val _longHistory = MutableStateFlow<List<Snapshot>>(emptyList())
    /** Up to ten minutes of readings for the chart screens; the dashboard tiles show the last one. */
    val longHistory: StateFlow<List<Snapshot>> = _longHistory

    private val _open = MutableStateFlow<TileKind?>(null)
    /** The reading whose chart is open, or null on the dashboard. */
    val open: StateFlow<TileKind?> = _open

    fun openChart(kind: TileKind?) {
        _open.value = kind
    }

    private val _alert = MutableStateFlow<AlertNote?>(null)
    /** The latest alert from the PC, cleared a minute after it came. */
    val alert: StateFlow<AlertNote?> = _alert

    private val _dimmed = MutableStateFlow(false)
    /** Desk-stand night comfort mode: lowers panel brightness while keeping live readings readable. */
    val dimmed: StateFlow<Boolean> = _dimmed

    fun toggleDim() {
        _dimmed.value = !_dimmed.value
    }

    init {
        viewModelScope.launch {
            connection.alerts.collectLatest { note ->
                _alert.value = note
                kotlinx.coroutines.delay(60_000)
                if (_alert.value === note) _alert.value = null
            }
        }
        followAndResolveChannels()
        observeAutoConnectOnLaunch()
        viewModelScope.launch {
            connection.snapshot.collect { snapshot ->
                if (snapshot == null) {
                    _longHistory.value = emptyList()
                } else if (_longHistory.value.lastOrNull()?.t != snapshot.t) {
                    // Start from the PC's own minute of history, then keep adding each second.
                    val base = _longHistory.value.ifEmpty { connection.history.value.dropLast(1) }
                    _longHistory.value = (base + snapshot).takeLast(600)
                }
            }
        }
        refreshBluetoothBonds()
        val last = store.last()
        if (last != null) {
            // Probe USB first (takes ~15 ms on loopback) so a plugged-in phone always prefers USB,
            // otherwise start immediately with the last known channel while background failover watches all 3.
            _picking.value = false
            viewModelScope.launch(Dispatchers.IO) {
                val usbNow = discovery.probeUsbOnce()
                if (usbNow != null && (usbNow.pcId == null || usbNow.pcId == last.pcId)) {
                    connection.connect(usbNow.copy(name = last.pcName, pcId = last.pcId))
                } else {
                    val savedVia = when {
                        last.lastHost == USB_HOST -> Via.Usb
                        BluetoothTunnel.isBluetoothHost(last.lastHost) -> Via.Bluetooth
                        else -> Via.Wifi
                    }
                    connection.connect(PcTarget(last.pcName, last.lastHost, last.lastPort, savedVia, last.pcId))
                }
            }
        } else {
            discovery.start()
        }
    }

    fun refreshBluetoothBonds() {
        _bondedBluetoothPcs.value = discovery.bondedBluetoothPcs()
    }

    /**
     * First-launch automatic channel selection: as soon as USB or a single PC on Wi-Fi/Bluetooth
     * answers, connect to it automatically without making the user hunt through menus.
     */
    private fun observeAutoConnectOnLaunch() {
        viewModelScope.launch {
            discovery.allChannels.collect { channels ->
                if (!_picking.value || manualPickerRequested) return@collect
                val auto = ChannelResolver.pickInitialTarget(channels, store.last()) ?: return@collect
                connect(auto)
            }
        }
    }

    /**
     * Multi-channel failover & upgrade:
     * - When reconnecting (cable unplugged, Wi-Fi changed, etc.), probes USB + TCP/IP + Bluetooth
     *   after 1.2s and switches immediately to the best reachable channel for the same PC.
     * - While live on Wi-Fi or Bluetooth, upgrades automatically to USB when plugged into the PC.
     */
    private fun followAndResolveChannels() {
        viewModelScope.launch {
            connection.state.collectLatest { state ->
                if (_picking.value) return@collectLatest
                when (state) {
                    is ConnectionState.Reconnecting -> {
                        kotlinx.coroutines.delay(1200)
                        discovery.start()
                        discovery.allChannels.collect { channels ->
                            ChannelResolver.resolveSwitch(state.target, reconnecting = true, channels)?.let { next ->
                                discovery.stop()
                                connection.connect(next)
                            }
                        }
                    }
                    is ConnectionState.Live -> {
                        discovery.stop()
                        if (state.target.via != Via.Usb) {
                            // Watch quietly for USB cable connection so plugging in upgrades to USB automatically.
                            while (isActive) {
                                kotlinx.coroutines.delay(5000)
                                val usb = kotlinx.coroutines.withContext(Dispatchers.IO) { discovery.probeUsbOnce() }
                                if (usb != null && (usb.pcId == null || usb.pcId == state.target.pcId)) {
                                    val upgraded = ChannelResolver.resolveSwitch(state.target, reconnecting = false, listOf(usb))
                                    if (upgraded != null) {
                                        connection.connect(upgraded)
                                        break
                                    }
                                }
                            }
                        }
                    }
                    else -> Unit
                }
            }
        }
    }

    fun connect(target: PcTarget) {
        manualPickerRequested = false
        _picking.value = false
        discovery.stop()
        connection.connect(target)
    }

    fun connectUsb() = connect(PcTarget("USB", USB_HOST, Protocol.DEFAULT_PORT, Via.Usb))

    /** "192.168.1.20", "192.168.1.20:47615", or "bt://AA:BB:CC:DD:EE:FF". */
    fun connectTyped(address: String): Boolean {
        val text = address.trim()
        if (text.isEmpty()) return false
        if (BluetoothTunnel.isBluetoothHost(text)) {
            connect(PcTarget(text, BluetoothTunnel.hostFor(BluetoothTunnel.macFromHost(text)), Protocol.DEFAULT_PORT, Via.Bluetooth))
            return true
        }
        val host = text.substringBefore(':')
        val port = text.substringAfter(':', Protocol.DEFAULT_PORT.toString()).toIntOrNull() ?: return false
        if (host.isEmpty() || port !in 1..65535) return false
        connect(PcTarget(host, host, port, if (host == USB_HOST) Via.Usb else Via.Wifi))
        return true
    }

    fun choosePc() {
        manualPickerRequested = true
        connection.disconnect()
        _picking.value = true
        refreshBluetoothBonds()
        discovery.start()
    }

    fun forgetCurrent() {
        val state = connection.state.value
        val target = when (state) {
            is ConnectionState.Live -> state.target
            is ConnectionState.Failed -> state.target
            is ConnectionState.Reconnecting -> state.target
            else -> null
        }
        val saved = target?.let { it.pcId?.let(store::byPcId) ?: store.byAddress(it.host, it.port) }
        saved?.let { store.forget(it.pcId) }
        choosePc()
    }

    fun retry() {
        when (val state = connection.state.value) {
            is ConnectionState.Failed -> connection.connect(state.target)
            else -> Unit
        }
    }

    override fun onCleared() {
        discovery.stop()
        connection.disconnect()
    }

    companion object {
        const val USB_HOST = "127.0.0.1"

        private fun deviceName(): String {
            val maker = Build.MANUFACTURER.orEmpty().replaceFirstChar { it.uppercase() }
            val model = Build.MODEL.orEmpty()
            return (if (model.startsWith(maker, ignoreCase = true)) model else "$maker $model").trim().take(64).ifEmpty { "Android" }
        }
    }
}
