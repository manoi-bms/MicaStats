package com.kil0bit.micastats.display.discovery

import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.Via
import com.kil0bit.micastats.display.protocol.Incoming
import com.kil0bit.micastats.display.protocol.Protocol
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException

/**
 * The fallback for networks where mDNS does not get through: sends "MICASTATS?" to limited +
 * subnet broadcasts, and if Wi-Fi AP isolation filters broadcasts, sweeps unicast UDP across the
 * active private /24 LAN subnet so discovery succeeds whenever unicast IP is reachable.
 */
object UdpProbe {
    private const val MAX_REPLIES = 16

    private data class LanSubnet(val selfIp: Inet4Address, val broadcast: InetAddress?, val prefixLength: Short)

    fun parseReply(text: String, fromHost: String): PcTarget? {
        val here = Protocol.decode(text) as? Incoming.Here ?: return null
        if (here.pcId.isEmpty() || here.port !in 1..65535) return null
        return PcTarget(here.pcName.ifEmpty { fromHost }, fromHost, here.port, Via.Wifi, here.pcId)
    }

    /** Blocking: sends broadcast probes first, then unicast subnet probes if broadcasts are filtered. */
    fun probe(port: Int = Protocol.DEFAULT_PORT + 1, listenMs: Int = 1200): List<PcTarget> {
        val found = LinkedHashMap<String, PcTarget>()
        val subnets = activePrivateSubnets()
        DatagramSocket().use { socket ->
            socket.broadcast = true
            socket.soTimeout = 150
            val probe = Protocol.PROBE.toByteArray(Charsets.US_ASCII)

            // 1. Global + interface directed broadcasts.
            val broadcastTargets = linkedSetOf<InetAddress>()
            runCatching { broadcastTargets.add(InetAddress.getByName("255.255.255.255")) }
            subnets.mapNotNull { it.broadcast }.forEach(broadcastTargets::add)
            for (addr in broadcastTargets) {
                runCatching { socket.send(DatagramPacket(probe, probe.size, addr, port)) }
            }

            val start = System.currentTimeMillis()
            val firstPhaseEnd = start + (listenMs / 4).coerceIn(180, 350)
            collectReplies(socket, firstPhaseEnd, found)

            // 2. Many Wi-Fi APs drop broadcast/multicast UDP while allowing unicast: sweep /24 hosts once.
            if (found.isEmpty()) {
                for (subnet in subnets.take(2)) {
                    val raw = subnet.selfIp.address
                    val selfHost = raw[3].toInt() and 0xFF
                    for (host in 1..254) {
                        if (host == selfHost) continue
                        val targetIp = byteArrayOf(raw[0], raw[1], raw[2], host.toByte())
                        runCatching {
                            val dest = InetAddress.getByAddress(targetIp)
                            socket.send(DatagramPacket(probe, probe.size, dest, port))
                        }
                    }
                }
            }

            collectReplies(socket, start + listenMs, found)
        }
        return found.values.toList()
    }

    private fun collectReplies(socket: DatagramSocket, deadlineMs: Long, found: LinkedHashMap<String, PcTarget>) {
        val buffer = ByteArray(2048)
        while (System.currentTimeMillis() < deadlineMs && found.size < MAX_REPLIES) {
            val packet = DatagramPacket(buffer, buffer.size)
            try {
                socket.receive(packet)
            } catch (_: SocketTimeoutException) {
                continue
            } catch (_: Exception) {
                break
            }
            val host = packet.address?.hostAddress ?: continue
            val text = String(packet.data, 0, packet.length, Charsets.UTF_8)
            parseReply(text, host)?.let { target ->
                found[target.pcId ?: "${target.host}:${target.port}"] = target
            }
        }
    }

    private fun activePrivateSubnets(): List<LanSubnet> = runCatching {
        val result = mutableListOf<LanSubnet>()
        val interfaces = NetworkInterface.getNetworkInterfaces() ?: return emptyList()
        while (interfaces.hasMoreElements()) {
            val nif = interfaces.nextElement()
            if (!nif.isUp || nif.isLoopback || nif.isVirtual) continue
            val name = nif.name.lowercase()
            if (name.startsWith("rmnet") || name.startsWith("ccmni") || name.startsWith("tun") || name.startsWith("dummy")) continue
            for (ia in nif.interfaceAddresses) {
                val ipv4 = ia.address as? Inet4Address ?: continue
                if (!isPrivateIpv4(ipv4.address)) continue
                result.add(LanSubnet(ipv4, ia.broadcast, ia.networkPrefixLength))
            }
        }
        result
    }.getOrDefault(emptyList())

    internal fun isPrivateIpv4(bytes: ByteArray): Boolean {
        if (bytes.size != 4) return false
        val b0 = bytes[0].toInt() and 0xFF
        val b1 = bytes[1].toInt() and 0xFF
        return b0 == 10 || (b0 == 172 && b1 in 16..31) || (b0 == 192 && b1 == 168)
    }
}
