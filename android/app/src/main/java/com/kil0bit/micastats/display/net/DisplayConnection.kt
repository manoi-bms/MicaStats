package com.kil0bit.micastats.display.net

import com.kil0bit.micastats.display.protocol.Incoming
import com.kil0bit.micastats.display.protocol.Proc
import com.kil0bit.micastats.display.protocol.Protocol
import com.kil0bit.micastats.display.protocol.Snapshot
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.runInterruptible
import java.io.IOException

enum class Via { Wifi, Usb }

/** Where to connect. [pcId] is known when discovery found the PC, null for a typed address or USB. */
data class PcTarget(val name: String, val host: String, val port: Int, val via: Via, val pcId: String? = null)

enum class FailReason { IdentityChanged, Declined, Expired, Muted, KnownDevice }

sealed interface ConnectionState {
    data object Idle : ConnectionState
    data class Connecting(val target: PcTarget) : ConnectionState
    /** [check] is the check code of the PC certificate; the notice on the PC shows the same one. */
    data class WaitingForOwner(val target: PcTarget, val check: String) : ConnectionState
    data class EnterCode(val target: PcTarget, val check: String, val attemptsLeft: Int? = null, val wrong: Boolean = false) : ConnectionState
    data class Live(val target: PcTarget, val pcName: String) : ConnectionState
    data class Reconnecting(val target: PcTarget) : ConnectionState
    data class Failed(val target: PcTarget, val reason: FailReason) : ConnectionState
}

data class AlertNote(val label: String, val detail: String, val at: Long)

/**
 * The phone's side of the display link: connect, pair once, then follow the PC's status. Network
 * trouble is never final — it waits 1, 2, 4, then every 8 seconds and tries again. Only the PC's
 * answers end it: a declined pairing, or a known PC whose certificate changed.
 */
class DisplayConnection(
    private val scope: CoroutineScope,
    private val opener: TlsOpener,
    private val store: CredentialStore,
    private val deviceName: String,
    private val wantsProcesses: Boolean,
    private val staleAfterMs: Long = 3000,
    private val backoffMs: List<Long> = listOf(1000, 2000, 4000, 8000),
    private val now: () -> Long = System::currentTimeMillis,
) {
    private class Fatal(val reason: FailReason) : Exception()

    private val _state = MutableStateFlow<ConnectionState>(ConnectionState.Idle)
    private val _snapshot = MutableStateFlow<Snapshot?>(null)
    private val _history = MutableStateFlow<List<Snapshot>>(emptyList())
    private val _processes = MutableStateFlow<List<Proc>>(emptyList())
    private val _alerts = MutableSharedFlow<AlertNote>(extraBufferCapacity = 8)
    private val _stale = MutableStateFlow(true)

    val state: StateFlow<ConnectionState> = _state
    val snapshot: StateFlow<Snapshot?> = _snapshot
    val history: StateFlow<List<Snapshot>> = _history
    val processes: StateFlow<List<Proc>> = _processes
    val alerts: SharedFlow<AlertNote> = _alerts
    /** True when no snapshot came for a while: the header shows "Reconnecting…". */
    val stale: StateFlow<Boolean> = _stale

    @Volatile private var link: Link? = null
    /** The link on which this phone sent a pairing code; a token is only accepted there. */
    @Volatile private var codeSentOn: Link? = null
    @Volatile private var lastSnapshotAt = 0L
    private var job: Job? = null
    private var ticker: Job? = null

    fun connect(target: PcTarget) {
        disconnect()
        job = scope.launch(Dispatchers.IO) { run(target) }
        ticker = scope.launch {
            while (isActive) {
                _stale.value = _state.value !is ConnectionState.Live || now() - lastSnapshotAt > staleAfterMs
                delay((staleAfterMs / 3).coerceIn(50, 1000))
            }
        }
    }

    fun submitCode(code: String) {
        val current = link ?: return
        codeSentOn = current
        scope.launch(Dispatchers.IO) { runCatching { current.send(Protocol.pair(code)) } }
    }

    fun disconnect() {
        job?.cancel()
        ticker?.cancel()
        link?.close()
        link = null
        job = null
        _state.value = ConnectionState.Idle
    }

    private suspend fun run(target: PcTarget) {
        var failures = 0
        while (scope.isActive) {
            _state.value = if (failures == 0) ConnectionState.Connecting(target) else ConnectionState.Reconnecting(target)
            try {
                session(target) { failures = 0 }
            } catch (fatal: Fatal) {
                _state.value = ConnectionState.Failed(target, fatal.reason)
                return
            } catch (e: IOException) {
                // The PC is asleep, the Wi-Fi changed, or the cable was pulled: try again shortly.
            } finally {
                link?.close()
                link = null
            }
            _state.value = ConnectionState.Reconnecting(target)
            delay(backoffMs[failures.coerceAtMost(backoffMs.lastIndex)])
            failures++
        }
    }

    private suspend fun session(target: PcTarget, onLive: () -> Unit) {
        val opened = runInterruptible { opener.open(target.host, target.port) }
        link = opened
        val known = store.byFingerprint(opened.fingerprint)
        // A PC we paired with — by its id or the address we reached it at — that now shows
        // another certificate is not that PC. Discovery only hints at addresses; the pairing decides.
        val saved = target.pcId?.let(store::byPcId) ?: store.byAddress(target.host, target.port)
        if (known == null && saved != null) throw Fatal(FailReason.IdentityChanged)
        opened.send(Protocol.hello(store.deviceId(), deviceName, known?.token, wantsProcesses))
        var token = known?.token
        // 64 bits of the certificate fingerprint: the PC notice shows the same.
        val check = opened.fingerprint.take(16).chunked(4).joinToString(" ")
        while (true) {
            val line = runInterruptible { opened.readLine() } ?: throw IOException("Closed by the PC")
            when (val message = Protocol.decode(line)) {
                is Incoming.Pairing -> _state.value = when (message.state) {
                    "waiting" -> ConnectionState.WaitingForOwner(target, check)
                    "enter-code" -> ConnectionState.EnterCode(target, check)
                    "wrong-code" -> ConnectionState.EnterCode(target, check, message.attemptsLeft, wrong = true)
                    "declined" -> throw Fatal(FailReason.Declined)
                    "expired" -> throw Fatal(FailReason.Expired)
                    "muted" -> throw Fatal(FailReason.Muted)
                    else -> _state.value
                }
                is Incoming.Paired -> {
                    // Only after this phone typed a code on this very link.
                    if (codeSentOn !== opened) throw IOException("Unexpected pairing")
                    token = message.token
                }
                is Incoming.Welcome -> {
                    val pairedToken = token ?: throw IOException("Welcomed without a token")
                    if (known != null && message.pcId != known.pcId) throw Fatal(FailReason.IdentityChanged)
                    val existing = store.byPcId(message.pcId)
                    if (known == null && existing != null && existing.fingerprint != opened.fingerprint) throw Fatal(FailReason.IdentityChanged)
                    store.save(SavedPc(message.pcId, message.pcName, opened.fingerprint, pairedToken, target.host, target.port))
                    _state.value = ConnectionState.Live(target, message.pcName)
                    onLive()
                }
                is Incoming.History -> _history.value = message.samples.takeLast(60)
                is Incoming.SnapshotMsg -> {
                    lastSnapshotAt = now()
                    _stale.value = false
                    _snapshot.value = message.snapshot
                    _history.value = (_history.value + message.snapshot).takeLast(60)
                }
                is Incoming.Alert -> _alerts.tryEmit(AlertNote(message.label, message.detail, message.at))
                is Incoming.Processes -> _processes.value = message.top
                is Incoming.Bye -> if (message.reason == "known-device") throw Fatal(FailReason.KnownDevice) else throw IOException(message.reason)
                else -> Unit
            }
        }
    }
}
