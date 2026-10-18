package com.kil0bit.micastats.display.discovery

import com.kil0bit.micastats.display.net.PcTarget

/** Finding a paired PC again after its address changed (new DHCP lease, another Wi-Fi). */
object Rediscovery {
    /**
     * The new address of [saved] among [found], or null. Matching is by PC id only: discovery
     * just suggests where to look, and the certificate pin still decides who answers there.
     */
    fun newAddress(saved: PcTarget, found: List<PcTarget>): PcTarget? {
        val id = saved.pcId ?: return null
        val match = found.firstOrNull { it.pcId == id } ?: return null
        if (match.host == saved.host && match.port == saved.port) return null
        return saved.copy(host = match.host, port = match.port, fallback = saved)
    }
}

/**
 * Probe answers, which anyone on the network can send: at most [max] are kept, and each is
 * forgotten [keepMs] after it was last heard.
 */
class ProbeBook(private val max: Int = 16, private val keepMs: Long = 15_000, private val now: () -> Long = System::currentTimeMillis) {
    private val entries = LinkedHashMap<String, Pair<PcTarget, Long>>()

    @Synchronized
    fun put(target: PcTarget) {
        val key = target.pcId ?: "${target.host}:${target.port}"
        entries.remove(key)
        if (entries.size >= max) entries.remove(entries.keys.first())
        entries[key] = target to now()
    }

    @Synchronized
    fun all(): List<PcTarget> {
        val cutoff = now() - keepMs
        entries.values.removeAll { it.second < cutoff }
        return entries.values.map { it.first }
    }
}
