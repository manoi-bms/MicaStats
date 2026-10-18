package com.kil0bit.micastats.display.discovery

import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.Via
import com.kil0bit.micastats.display.protocol.Incoming
import com.kil0bit.micastats.display.protocol.Protocol
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.SocketTimeoutException

/**
 * The fallback for networks where mDNS does not get through: broadcast "MICASTATS?" to the
 * discovery port and collect the PCs that answer.
 */
object UdpProbe {
    private const val MAX_REPLIES = 16

    fun parseReply(text: String, fromHost: String): PcTarget? {
        val here = Protocol.decode(text) as? Incoming.Here ?: return null
        if (here.pcId.isEmpty() || here.port !in 1..65535) return null
        return PcTarget(here.pcName.ifEmpty { fromHost }, fromHost, here.port, Via.Wifi, here.pcId)
    }

    /** Blocking: sends one probe and listens for [listenMs]. */
    fun probe(port: Int = Protocol.DEFAULT_PORT + 1, listenMs: Int = 1200): List<PcTarget> {
        val found = mutableListOf<PcTarget>()
        DatagramSocket().use { socket ->
            socket.broadcast = true
            socket.soTimeout = 200
            val probe = Protocol.PROBE.toByteArray(Charsets.US_ASCII)
            socket.send(DatagramPacket(probe, probe.size, InetAddress.getByName("255.255.255.255"), port))
            val buffer = ByteArray(2048)
            val end = System.currentTimeMillis() + listenMs
            while (System.currentTimeMillis() < end && found.size < MAX_REPLIES) {
                val packet = DatagramPacket(buffer, buffer.size)
                try {
                    socket.receive(packet)
                } catch (_: SocketTimeoutException) {
                    continue
                }
                val text = String(packet.data, 0, packet.length, Charsets.UTF_8)
                parseReply(text, packet.address.hostAddress ?: continue)?.let(found::add)
            }
        }
        return found
    }
}
