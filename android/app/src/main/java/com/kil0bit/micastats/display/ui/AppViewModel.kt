package com.kil0bit.micastats.display.ui

import android.app.Application
import android.os.Build
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.kil0bit.micastats.display.discovery.Discovery
import com.kil0bit.micastats.display.net.AlertNote
import com.kil0bit.micastats.display.net.ConnectionState
import com.kil0bit.micastats.display.net.DisplayConnection
import com.kil0bit.micastats.display.net.KeystoreCredentialStore
import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.TlsOpener
import com.kil0bit.micastats.display.net.Via
import com.kil0bit.micastats.display.protocol.Protocol
import com.kil0bit.micastats.display.protocol.Snapshot
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.collectLatest
import com.kil0bit.micastats.display.discovery.Rediscovery
import kotlinx.coroutines.launch

/** Ties discovery, the connection and the saved pairing together for the screens. */
class AppViewModel(app: Application) : AndroidViewModel(app) {
    val tablet = app.resources.configuration.smallestScreenWidthDp >= 600
    private val store = KeystoreCredentialStore(app)
    val connection = DisplayConnection(viewModelScope, TlsOpener(), store, deviceName(), wantsProcesses = true)
    val discovery = Discovery(app, viewModelScope)

    private val _picking = MutableStateFlow(true)
    /** True while the PC picker shows: first launch, or the owner chose another PC. */
    val picking: StateFlow<Boolean> = _picking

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
        followMovedPc()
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
        val last = store.last()
        if (last != null) {
            connect(PcTarget(last.pcName, last.lastHost, last.lastPort, if (last.lastHost == USB_HOST) Via.Usb else Via.Wifi, last.pcId))
        } else {
            discovery.start()
        }
    }

    /**
     * When a paired PC has been unreachable for a while, look for it again: a new DHCP lease or
     * another Wi-Fi gives it a new address, and its id (checked again by its certificate) finds it.
     */
    private fun followMovedPc() {
        viewModelScope.launch {
            connection.state.collectLatest { state ->
                if (state !is ConnectionState.Reconnecting || state.target.pcId == null || _picking.value) {
                    if (state is ConnectionState.Live && !_picking.value) discovery.stop()
                    return@collectLatest
                }
                kotlinx.coroutines.delay(10_000)
                discovery.start()
                discovery.found.collect { found ->
                    Rediscovery.newAddress(state.target, found)?.let { moved ->
                        discovery.stop()
                        connection.connect(moved)
                    }
                }
            }
        }
    }

    fun connect(target: PcTarget) {
        _picking.value = false
        discovery.stop()
        connection.connect(target)
    }

    fun connectUsb() = connect(PcTarget("USB", USB_HOST, Protocol.DEFAULT_PORT, Via.Usb))

    /** "192.168.1.20" or "192.168.1.20:47615"; false when it cannot be read. */
    fun connectTyped(address: String): Boolean {
        val text = address.trim()
        if (text.isEmpty()) return false
        val host = text.substringBefore(':')
        val port = text.substringAfter(':', Protocol.DEFAULT_PORT.toString()).toIntOrNull() ?: return false
        if (host.isEmpty() || port !in 1..65535) return false
        connect(PcTarget(host, host, port, if (host == USB_HOST) Via.Usb else Via.Wifi))
        return true
    }

    fun choosePc() {
        connection.disconnect()
        _picking.value = true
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
