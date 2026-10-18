package com.kil0bit.micastats.display.discovery

import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.Via
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class UdpProbeTest {
    @Test
    fun probe_reply_parses_to_target() {
        val reply = """{"type":"here","v":1,"pcId":"pc-1","pcName":"LAPTOP-01","port":47615}"""

        assertEquals(PcTarget("LAPTOP-01", "192.168.1.20", 47615, Via.Wifi, "pc-1"), UdpProbe.parseReply(reply, "192.168.1.20"))
    }

    @Test
    fun other_replies_are_ignored() {
        assertNull(UdpProbe.parseReply("""{"type":"welcome","pcId":"x","pcName":"y"}""", "10.0.0.1"))
        assertNull(UdpProbe.parseReply("garbage", "10.0.0.1"))
    }

    @Test
    fun the_same_pc_found_twice_is_listed_once() {
        val viaNsd = PcTarget("LAPTOP-01", "192.168.1.20", 47615, Via.Wifi, "pc-1")
        val viaProbe = viaNsd.copy(host = "192.168.1.20")
        val other = PcTarget("DESK", "192.168.1.30", 47615, Via.Wifi, "pc-2")

        assertEquals(listOf(viaNsd, other), Discovery.merge(listOf(viaNsd), listOf(viaProbe, other)))
    }
}
