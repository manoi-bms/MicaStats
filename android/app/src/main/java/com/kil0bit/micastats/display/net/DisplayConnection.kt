package com.kil0bit.micastats.display.net

import com.kil0bit.micastats.display.protocol.Incoming
import com.kil0bit.micastats.display.protocol.Proc
import com.kil0bit.micastats.display.protocol.Protocol
import com.kil0bit.micastats.display.protocol.Snapshot
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.withContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.runInterruptible
import java.io.IOException

enum class Via { Usb, Wifi, Bluetooth }

/**
 * Where to connect. [pcId] is known when discovery found the PC, null for a typed address or USB.
 * [fallback] marks an address only suggested by discovery: if the PC there is not the paired one,
 * the connection goes back to [fallback] instead of failing.
 */
data class PcTarget(
    val name: String,
    val host: String,
    val port: Int,
    val via: Via,
    val pcId: String? = null,
    val fallback: PcTarget? = null,
)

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
    /**
     * Each connect gets a new generation. An older attempt may still be blocked in a socket call
     * that cancellation cannot interrupt; when it wakes, it sees it is stale and touches nothing.
     */
    @Volatile private var generation = 0
    private var current: PcTarget? = null
    private var job: Job? = null
    private var ticker: Job? = null

    fun connect(target: PcTarget) {
        val previous = current
        disconnect()
        // Keep dashboard readings on screen when switching channels (USB <-> Wi-Fi <-> Bluetooth) for the same PC.
        val samePc = previous != null && (
            (previous.pcId != null && previous.pcId == target.pcId) ||
                (previous.pcId == null && target.pcId == null && previous.host == target.host && previous.port == target.port)
            )
        if (!samePc) {
            _snapshot.value = null
            _history.value = emptyList()
            _processes.value = emptyList()
        }
        current = target
        val mine = ++generation
        job = scope.launch(Dispatchers.IO) { run(target, mine) }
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
        generation++
        job?.cancel()
        ticker?.cancel()
        link?.close()
        link = null
        job = null
        _state.value = ConnectionState.Idle
    }

    /** Sets the state only for the current attempt. */
    private fun publish(mine: Int, state: ConnectionState) {
        if (mine == generation) _state.value = state
    }

    private suspend fun run(start: PcTarget, mine: Int) {
        var target = start
        var failures = 0
        while (scope.isActive && mine == generation) {
            publish(mine, if (failures == 0) ConnectionState.Connecting(target) else ConnectionState.Reconnecting(target))
            try {
                session(target, mine) { failures = 0 }
            } catch (fatal: Fatal) {
                val back = target.fallback
                if (fatal.reason == FailReason.IdentityChanged && back != null) {
                    // A suggested address answered with someone else: keep trying the saved one.
                    target = back
                    continue
                }
                publish(mine, ConnectionState.Failed(target, fatal.reason))
                return
            } catch (e: IOException) {
                // The PC is asleep, the Wi-Fi changed, or the cable was pulled: try again shortly.
            }
            if (mine != generation) return
            publish(mine, ConnectionState.Reconnecting(target))
            delay(backoffMs[failures.coerceAtMost(backoffMs.lastIndex)])
            failures++
        }
    }

    private suspend fun session(target: PcTarget, mine: Int, onLive: () -> Unit) {
        // Socket connect and handshake ignore interruption, so the open is never cut off halfway:
        // it finishes, and a stale attempt then closes what it opened.
        val opened = withContext(NonCancellable) { opener.open(target.host, target.port) }
        try {
            if (mine != generation || !currentCoroutineContext().isActive) return
            link = opened
            converse(target, mine, opened, onLive)
        } finally {
            // This attempt owns its link: close it, and clear the shared field only if it is ours.
            opened.close()
            if (link === opened) link = null
        }
    }

    private suspend fun converse(target: PcTarget, mine: Int, opened: Link, onLive: () -> Unit) {
        val known = store.byFingerprint(opened.fingerprint)
        // A PC we paired with — by its id or the address we reached it at — that now shows
        // another certificate is not that PC. Discovery only hints at addresses; the pairing decides.
        val saved = target.pcId?.let(store::byPcId) ?: store.byAddress(target.host, target.port)
        if (known == null && saved != null) throw Fatal(FailReason.IdentityChanged)
        opened.send(Protocol.hello(store.deviceId(), deviceName, known?.token, wantsProcesses))
        var token = known?.token
        // 64 bits of the certificate fingerprint: the PC notice shows the same.
        val check = opened.fingerprint.take(16).chunked(4).joinToString(" ")
        while (mine == generation) {
            val line = runInterruptible { opened.readLine() } ?: throw IOException("Closed by the PC")
            if (mine != generation) return
            when (val message = Protocol.decode(line)) {
                is Incoming.Pairing -> when (message.state) {
                    "waiting" -> publish(mine, ConnectionState.WaitingForOwner(target, check))
                    "enter-code" -> publish(mine, ConnectionState.EnterCode(target, check))
                    "wrong-code" -> publish(mine, ConnectionState.EnterCode(target, check, message.attemptsLeft, wrong = true))
                    "declined" -> throw Fatal(FailReason.Declined)
                    "expired" -> throw Fatal(FailReason.Expired)
                    "muted" -> throw Fatal(FailReason.Muted)
                    else -> Unit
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
                    val rememberedLanHost = if (target.via == Via.Wifi && target.host != "127.0.0.1") target.host else existing?.lanHost
                    val rememberedLanPort = if (target.via == Via.Wifi && target.host != "127.0.0.1") target.port else existing?.lanPort
                    val rememberedBtHost = if (target.via == Via.Bluetooth) target.host else existing?.btHost
                    val resolvedTarget = if (target.pcId == message.pcId) target else target.copy(pcId = message.pcId, name = message.pcName)
                    current = resolvedTarget
                    store.save(
                        SavedPc(
                            pcId = message.pcId,
                            pcName = message.pcName,
                            fingerprint = opened.fingerprint,
                            token = pairedToken,
                            lastHost = target.host,
                            lastPort = target.port,
                            lanHost = rememberedLanHost,
                            lanPort = rememberedLanPort,
                            btHost = rememberedBtHost,
                        ),
                    )
                    // The history that follows replaces what the last session showed.
                    _history.value = emptyList()
                    publish(mine, ConnectionState.Live(resolvedTarget, message.pcName))
                    onLive()
                }
                // History comes in several lines; each adds to the graphs.
                is Incoming.History -> _history.value = (_history.value + message.samples).takeLast(60)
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
