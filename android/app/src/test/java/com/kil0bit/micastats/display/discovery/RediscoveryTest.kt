package com.kil0bit.micastats.display.discovery

import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.SavedPc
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

    @Test
    fun channel_resolver_prefers_usb_then_wifi_then_bluetooth_and_auto_upgrades_or_fails_over() {
        val bt = PcTarget("LAPTOP", "bt://AA:BB:CC:DD:EE:FF", 47615, Via.Bluetooth, "pc-1")
        val wifi = PcTarget("LAPTOP", "192.168.1.14", 47615, Via.Wifi, "pc-1")
        val usb = PcTarget("LAPTOP", "127.0.0.1", 47615, Via.Usb, "pc-1")
        val savedPc = SavedPc("pc-1", "LAPTOP", "FP1", "tok", "192.168.1.14", 47615)

        // Initial auto-pick prefers USB over Wi-Fi and Bluetooth
        assertEquals(usb, ChannelResolver.pickInitialTarget(listOf(bt, wifi, usb), savedPc))
        assertEquals(wifi, ChannelResolver.pickInitialTarget(listOf(bt, wifi), savedPc))
        assertEquals(bt, ChannelResolver.pickInitialTarget(listOf(bt), savedPc))

        // First-time unpaired auto-pick connects when USB is present or when 1 PC is on LAN
        assertEquals(usb, ChannelResolver.pickInitialTarget(listOf(wifi.copy(pcId = "pc-2"), usb), null))
        assertEquals(wifi, ChannelResolver.pickInitialTarget(listOf(wifi), null))
        assertNull(ChannelResolver.pickInitialTarget(listOf(wifi, wifi.copy(host = "192.168.1.99", pcId = "pc-2")), null))

        // Live failover: USB unplugged -> switches to Wi-Fi; Wi-Fi lost -> switches to Bluetooth
        assertEquals(wifi.copy(fallback = usb), ChannelResolver.resolveSwitch(usb, reconnecting = true, listOf(bt, wifi)))
        assertEquals(bt.copy(fallback = wifi), ChannelResolver.resolveSwitch(wifi, reconnecting = true, listOf(bt)))

        // Live upgrade: watching on Bluetooth or Wi-Fi -> upgrades automatically when USB is plugged in
        assertEquals(usb.copy(fallback = wifi), ChannelResolver.resolveSwitch(wifi, reconnecting = false, listOf(usb, bt)))
        assertNull(ChannelResolver.resolveSwitch(wifi, reconnecting = false, listOf(bt)))
    }
}
