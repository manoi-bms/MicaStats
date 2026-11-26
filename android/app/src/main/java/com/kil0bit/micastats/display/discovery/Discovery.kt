package com.kil0bit.micastats.display.discovery

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import com.kil0bit.micastats.display.net.BluetoothTunnel
import com.kil0bit.micastats.display.net.CredentialStore
import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.TlsOpener
import com.kil0bit.micastats.display.net.Via
import com.kil0bit.micastats.display.protocol.Protocol
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Multi-channel MicaStats discovery across:
 * 1. USB (`127.0.0.1:47615` via ADB reverse tunnel),
 * 2. TCP/IP (`_micastats._tcp` mDNS, broadcast + `/24` unicast UDP probe, and remembered LAN hosts),
 * 3. Bluetooth RFCOMM (bonded PCs running MicaStats Display).
 */
class Discovery(
    context: Context,
    private val scope: CoroutineScope,
    private val store: CredentialStore? = null,
) {
    private val appContext = context.applicationContext
    private val nsd = appContext.getSystemService(Context.NSD_SERVICE) as NsdManager
    private val wifi = appContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
    private val usbOpener = TlsOpener(connectTimeoutMs = 700, readTimeoutMs = 1200, appContext = appContext)
    private val lanOpener = TlsOpener(connectTimeoutMs = 1200, readTimeoutMs = 1500, appContext = appContext)
    private val btOpener = TlsOpener(connectTimeoutMs = 2200, readTimeoutMs = 2200, appContext = appContext)

    private val viaNsd = ConcurrentHashMap<String, PcTarget>()
    private val viaProbe = ProbeBook()
    private val viaSavedLan = ProbeBook(keepMs = 12_000)
    private val viaBluetooth = ProbeBook(keepMs = 15_000)
    @Volatile private var currentUsb: PcTarget? = null

    private val pending = ConcurrentLinkedQueue<NsdServiceInfo>()
    private val resolving = AtomicBoolean(false)
    private val _found = MutableStateFlow<List<PcTarget>>(emptyList())
    private val _allChannels = MutableStateFlow<List<PcTarget>>(emptyList())
    private var listener: NsdManager.DiscoveryListener? = null
    private var probing: Job? = null
    private var lock: WifiManager.MulticastLock? = null

    /** Best entry per PC for the picker list, plus distinct transports when available. */
    val found: StateFlow<List<PcTarget>> = _found

    /** Every live channel currently reachable, ordered USB -> Wi-Fi -> Bluetooth. */
    val allChannels: StateFlow<List<PcTarget>> = _allChannels

    fun bondedBluetoothPcs(): List<PcTarget> =
        BluetoothTunnel.bondedPcCandidates(appContext).map { (mac, name) ->
            PcTarget(name, BluetoothTunnel.hostFor(mac), Protocol.DEFAULT_PORT, Via.Bluetooth)
        }

    fun start() {
        if (listener != null) return
        lock = runCatching {
            wifi.createMulticastLock("micastats-discovery").apply { setReferenceCounted(false); acquire() }
        }.getOrNull()
        val discovery = object : NsdManager.DiscoveryListener {
            override fun onServiceFound(info: NsdServiceInfo) {
                if (pending.size < MAX_PENDING && pending.none { it.serviceName == info.serviceName }) pending.add(info)
                resolveNext()
            }
            override fun onServiceLost(info: NsdServiceInfo) {
                viaNsd.remove(info.serviceName)
                publish()
            }
            override fun onDiscoveryStarted(serviceType: String) = Unit
            override fun onDiscoveryStopped(serviceType: String) = Unit
            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) = Unit
            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) = Unit
        }
        listener = discovery
        runCatching { nsd.discoverServices(SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, discovery) }
        probing = scope.launch(Dispatchers.IO) {
            var round = 0
            while (isActive) {
                probeAllOnce(includeBluetooth = round % 2 == 0)
                publish()
                round++
                delay(2500)
            }
        }
    }

    private suspend fun probeAllOnce(includeBluetooth: Boolean) = coroutineScope {
        val lookup: (String) -> com.kil0bit.micastats.display.net.SavedPc? = { fp -> store?.byFingerprint(fp) }

        val usbJob = async {
            usbOpener.probeTarget(
                host = "127.0.0.1",
                port = Protocol.DEFAULT_PORT,
                via = Via.Usb,
                fallbackLabel = "USB",
                knownByFingerprint = lookup,
            )
        }

        val udpJob = async {
            runCatching { UdpProbe.probe() }.getOrDefault(emptyList())
        }

        val savedLanJob = async {
            val savedHosts = store?.allSaved().orEmpty()
                .flatMap { pc ->
                    listOfNotNull(
                        pc.lanHost?.let { Triple(it, pc.lanPort ?: Protocol.DEFAULT_PORT, pc.pcName) },
                        pc.lastHost.takeIf { it != "127.0.0.1" && !BluetoothTunnel.isBluetoothHost(it) }
                            ?.let { Triple(it, pc.lastPort, pc.pcName) },
                    )
                }
                .distinctBy { "${it.first}:${it.second}" }
            savedHosts.mapNotNull { (host, port, label) ->
                lanOpener.probeTarget(host, port, Via.Wifi, fallbackLabel = label, knownByFingerprint = lookup)
            }
        }

        val btJob = async {
            if (!includeBluetooth) emptyList()
            else BluetoothTunnel.bondedPcCandidates(appContext).take(4).mapNotNull { (mac, name) ->
                btOpener.probeTarget(
                    host = BluetoothTunnel.hostFor(mac),
                    port = Protocol.DEFAULT_PORT,
                    via = Via.Bluetooth,
                    fallbackLabel = name,
                    knownByFingerprint = lookup,
                )
            }
        }

        currentUsb = usbJob.await()
        udpJob.await().forEach(viaProbe::put)
        savedLanJob.await().forEach(viaSavedLan::put)
        btJob.await().forEach(viaBluetooth::put)
    }

    /** Lightweight single-shot check for USB cable arrival while already watching over Wi-Fi or Bluetooth. */
    fun probeUsbOnce(): PcTarget? {
        val lookup: (String) -> com.kil0bit.micastats.display.net.SavedPc? = { fp -> store?.byFingerprint(fp) }
        val usb = usbOpener.probeTarget("127.0.0.1", Protocol.DEFAULT_PORT, Via.Usb, "USB", lookup)
        currentUsb = usb
        return usb
    }

    fun stop() {
        listener?.let { runCatching { nsd.stopServiceDiscovery(it) } }
        listener = null
        probing?.cancel()
        probing = null
        lock?.let { runCatching { it.release() } }
        lock = null
    }

    /** Android 9 resolves one service at a time. */
    @Suppress("DEPRECATION")
    private fun resolveNext() {
        if (!resolving.compareAndSet(false, true)) return
        val info = pending.poll() ?: run { resolving.set(false); return }
        nsd.resolveService(info, object : NsdManager.ResolveListener {
            override fun onServiceResolved(resolved: NsdServiceInfo) {
                val host = resolved.host?.hostAddress
                if (host != null) {
                    val txt = runCatching { resolved.attributes }.getOrNull().orEmpty()
                    val pcId = txt["id"]?.toString(Charsets.UTF_8)
                    val name = txt["name"]?.toString(Charsets.UTF_8) ?: resolved.serviceName
                    viaNsd[resolved.serviceName] = PcTarget(name, host, resolved.port, Via.Wifi, pcId)
                    publish()
                }
                done()
            }
            override fun onResolveFailed(failed: NsdServiceInfo, errorCode: Int) = done()
            private fun done() {
                resolving.set(false)
                resolveNext()
            }
        })
    }

    private fun publish() {
        val wifiTargets = merge(viaNsd.values.toList(), viaProbe.all() + viaSavedLan.all())
        val usbTargets = listOfNotNull(currentUsb)
        val btTargets = viaBluetooth.all()
        val orderedChannels = ChannelResolver.sortChannels(
            (usbTargets + wifiTargets + btTargets).distinctBy { "${it.via}:${it.pcId ?: it.host}:${it.port}" },
        )
        _allChannels.value = orderedChannels
        _found.value = merge(usbTargets + wifiTargets, btTargets)
    }

    companion object {
        const val SERVICE_TYPE = "_micastats._tcp"
        private const val MAX_PENDING = 16

        private fun key(target: PcTarget) = target.pcId ?: "${target.via}:${target.host}:${target.port}"

        /** One best-channel entry per PC (ordered by priority), so the same PC answering multiple ways appears cleanly. */
        fun merge(first: List<PcTarget>, second: List<PcTarget>): List<PcTarget> =
            ChannelResolver.sortChannels(first + second).distinctBy(::key)
    }
}
