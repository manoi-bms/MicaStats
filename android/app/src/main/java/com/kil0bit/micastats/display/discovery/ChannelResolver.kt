package com.kil0bit.micastats.display.discovery

import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.SavedPc
import com.kil0bit.micastats.display.net.Via

/**
 * Automatic multi-channel selection and failover across USB (ADB reverse), TCP/IP (Wi-Fi/LAN),
 * and Bluetooth RFCOMM.
 *
 * Priority order: USB (0) -> TCP/IP Wi-Fi/LAN (1) -> Bluetooth (2).
 */
object ChannelResolver {

    fun priority(via: Via): Int = when (via) {
        Via.Usb -> 0
        Via.Wifi -> 1
        Via.Bluetooth -> 2
    }

    /** Orders reachable endpoints with highest-priority transport first. */
    fun sortChannels(channels: List<PcTarget>): List<PcTarget> =
        channels.sortedBy { priority(it.via) }

    /**
     * Picks a target automatically while on the initial setup/picker screen:
     * 1. If [lastSaved] exists and any channel for that PC (or an unlabelled USB tunnel) is live, pick its best channel.
     * 2. Otherwise if a live USB tunnel is present, pick USB immediately (phone is physically plugged in).
     * 3. Otherwise if exactly one distinct PC is reachable over Wi-Fi or Bluetooth, pick its best channel.
     */
    fun pickInitialTarget(channels: List<PcTarget>, lastSaved: SavedPc?): PcTarget? {
        if (channels.isEmpty()) return null
        val sorted = sortChannels(channels)

        if (lastSaved != null) {
            val matching = sorted.filter { it.pcId == lastSaved.pcId || (it.via == Via.Usb && it.pcId == null) }
            if (matching.isNotEmpty()) return matching.first()
        }

        // Physical USB link is unambiguous even when multiple PCs exist on Wi-Fi.
        sorted.firstOrNull { it.via == Via.Usb }?.let { return it }

        val distinctPcs = sorted.groupBy { it.pcId ?: "${it.via}:${it.host}:${it.port}" }
        return if (distinctPcs.size == 1) distinctPcs.values.first().first() else null
    }

    /**
     * Evaluates whether an active or reconnecting session should switch channels:
     * - While [reconnecting], switches to the highest-priority reachable channel for the same PC
     *   (e.g. USB unplugged -> Wi-Fi, or Wi-Fi lost -> Bluetooth).
     * - While live, upgrades seamlessly if a strictly higher-priority channel for the same PC comes online
     *   (e.g. Bluetooth -> Wi-Fi, or Wi-Fi/Bluetooth -> USB when the cable is plugged in).
     */
    fun resolveSwitch(current: PcTarget, reconnecting: Boolean, channels: List<PcTarget>): PcTarget? {
        if (channels.isEmpty()) return null
        val sorted = sortChannels(channels)
        val candidates = sorted.filter { candidate ->
            samePc(current, candidate) && !sameEndpoint(current, candidate)
        }
        if (candidates.isEmpty()) return null

        val best = candidates.first()
        if (reconnecting) {
            return best.copy(pcId = best.pcId ?: current.pcId, fallback = current)
        }

        // Already live: upgrade only when a strictly faster/more reliable transport appears (e.g. USB plugged in).
        if (priority(best.via) < priority(current.via)) {
            return best.copy(pcId = best.pcId ?: current.pcId, fallback = current)
        }
        return null
    }

    private fun samePc(current: PcTarget, candidate: PcTarget): Boolean {
        if (current.pcId != null && candidate.pcId != null) return current.pcId == candidate.pcId
        // Pre-probe USB tunnel on an older MicaStats server where only one PC is attached over ADB:
        if (candidate.via == Via.Usb && candidate.pcId == null) return true
        return false
    }

    private fun sameEndpoint(a: PcTarget, b: PcTarget): Boolean =
        a.via == b.via && a.host.equals(b.host, ignoreCase = true) && a.port == b.port
}
