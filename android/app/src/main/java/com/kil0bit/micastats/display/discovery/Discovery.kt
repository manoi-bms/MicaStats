package com.kil0bit.micastats.display.discovery

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.Via
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Finds MicaStats PCs: mDNS/Bonjour (`_micastats._tcp`) through Android's NsdManager, and the UDP
 * probe every few seconds for networks where multicast is filtered.
 */
class Discovery(context: Context, private val scope: CoroutineScope) {
    private val nsd = context.getSystemService(Context.NSD_SERVICE) as NsdManager
    private val wifi = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
    private val viaNsd = ConcurrentHashMap<String, PcTarget>()
    private val viaProbe = ProbeBook()
    private val pending = ConcurrentLinkedQueue<NsdServiceInfo>()
    private val resolving = AtomicBoolean(false)
    private val _found = MutableStateFlow<List<PcTarget>>(emptyList())
    private var listener: NsdManager.DiscoveryListener? = null
    private var probing: Job? = null
    private var lock: WifiManager.MulticastLock? = null

    val found: StateFlow<List<PcTarget>> = _found

    fun start() {
        if (listener != null) return
        lock = wifi.createMulticastLock("micastats-discovery").apply { setReferenceCounted(false); acquire() }
        val discovery = object : NsdManager.DiscoveryListener {
            override fun onServiceFound(info: NsdServiceInfo) {
                // Anyone can announce services: resolve each name once, and only a bounded number.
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
            while (isActive) {
                runCatching { UdpProbe.probe() }.getOrDefault(emptyList()).forEach(viaProbe::put)
                publish()
                delay(3000)
            }
        }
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
        _found.value = merge(viaNsd.values.toList(), viaProbe.all())
    }

    companion object {
        const val SERVICE_TYPE = "_micastats._tcp"
        private const val MAX_PENDING = 16

        private fun key(target: PcTarget) = target.pcId ?: "${target.host}:${target.port}"

        /** One entry per PC, mDNS first: the same PC answering both ways appears once. */
        fun merge(first: List<PcTarget>, second: List<PcTarget>): List<PcTarget> =
            (first + second).distinctBy(::key)
    }
}
