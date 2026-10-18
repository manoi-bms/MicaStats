package com.kil0bit.micastats.display.discovery

import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.Via
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class RediscoveryTest {
    private val saved = PcTarget("LAPTOP", "192.168.1.20", 47615, Via.Wifi, "pc-1")

    @Test
    fun the_same_pc_at_a_new_address_is_followed() {
        val moved = saved.copy(host = "192.168.1.77")

        assertEquals(moved.copy(fallback = saved), Rediscovery.newAddress(saved, listOf(moved)))
    }

    @Test
    fun same_address_another_pc_or_no_id_is_ignored() {
        assertNull(Rediscovery.newAddress(saved, listOf(saved)))
        assertNull(Rediscovery.newAddress(saved, listOf(saved.copy(host = "10.0.0.2", pcId = "pc-2"))))
        assertNull(Rediscovery.newAddress(saved.copy(pcId = null), listOf(saved.copy(host = "10.0.0.2"))))
    }

    @Test
    fun probe_book_caps_and_forgets_old_answers() {
        var now = 0L
        val book = ProbeBook(max = 3, keepMs = 10_000) { now }
        (1..10).forEach { book.put(PcTarget("pc$it", "10.0.0.$it", 47615, Via.Wifi, "id-$it")) }
        assertEquals(3, book.all().size)

        now = 20_000
        assertEquals(0, book.all().size)
    }
}
