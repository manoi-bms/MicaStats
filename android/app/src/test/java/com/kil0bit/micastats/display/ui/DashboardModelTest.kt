package com.kil0bit.micastats.display.ui

import com.kil0bit.micastats.display.protocol.Battery
import com.kil0bit.micastats.display.protocol.Cpu
import com.kil0bit.micastats.display.protocol.Disk
import com.kil0bit.micastats.display.protocol.Gpu
import com.kil0bit.micastats.display.protocol.Net
import com.kil0bit.micastats.display.protocol.Proc
import com.kil0bit.micastats.display.protocol.Ram
import com.kil0bit.micastats.display.protocol.Sensor
import com.kil0bit.micastats.display.protocol.Snapshot
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class DashboardModelTest {
    private fun snapshot(battery: Battery? = null, hot: List<String> = emptyList()) = Snapshot(
        t = 1,
        cpu = Cpu(usage = 42.0, ghz = null, tempC = null),
        gpu = Gpu(usage = 88.0, tempC = 86.0, vramGb = 5.1, name = "NVIDIA RTX"),
        ram = Ram(pct = 63.0, usedGb = 20.1, totalGb = 32.0),
        net = Net(downBps = 12_400_000.0, upBps = 820_000.0, adapter = "Wi-Fi"),
        disk = Disk("C:", 18.0, 412.0),
        battery = battery,
        sensors = listOf(Sensor("CPU package", 71.0, "°C")),
        hot = hot,
    )

    @Test
    fun phone_tiles_hide_battery_without_battery_and_show_dash_for_missing() {
        val tiles = DashboardModel.tiles(snapshot(), listOf(snapshot()), tablet = false, processes = emptyList())

        assertEquals(listOf(TileKind.Cpu, TileKind.Gpu, TileKind.Ram, TileKind.Network, TileKind.Disk, TileKind.Sensors), tiles.map { it.kind })
        val cpu = tiles.first { it.kind == TileKind.Cpu }
        assertEquals("42%", cpu.value)
        assertTrue(cpu.detail.contains("—"))
        assertFalse(tiles.any { it.value.contains("-1") || it.detail.contains("-1") })
    }

    @Test
    fun phone_shows_battery_when_there_is_one() {
        val tiles = DashboardModel.tiles(snapshot(Battery(76, true, 130)), emptyList(), tablet = false, processes = emptyList())

        assertEquals(TileKind.Battery, tiles.last().kind)
        assertEquals("76%", tiles.last().value)
    }

    @Test
    fun tablet_adds_processes_and_sensors() {
        val tiles = DashboardModel.tiles(snapshot(Battery(76, true, 130)), emptyList(), tablet = true,
            processes = listOf(Proc("code.exe", 12.5, 800.0)))

        assertEquals(8, tiles.size)
        assertTrue(tiles.any { it.kind == TileKind.Processes && it.lines.first().contains("code.exe") })
        assertTrue(tiles.any { it.kind == TileKind.Sensors })
    }

    @Test
    fun hot_tile_is_amber() {
        val tiles = DashboardModel.tiles(snapshot(hot = listOf("gpu")), emptyList(), tablet = false, processes = emptyList())

        assertTrue(tiles.first { it.kind == TileKind.Gpu }.hot)
        assertFalse(tiles.first { it.kind == TileKind.Cpu }.hot)
    }

    @Test
    fun labels_read_cleanly_and_disk_has_a_graph() {
        val s = snapshot(Battery(100, false, null)).copy(gpu = Gpu(2.0, 49.0, 0.6, "Default"), disk = Disk("0 C:", 5.0, 1184.0))
        val history = listOf(1.0, 4.0, 5.0).map { s.copy(disk = Disk("0 C:", it, 1184.0)) }
        val tiles = DashboardModel.tiles(s, history, tablet = false, processes = emptyList())

        assertEquals("", tiles.first { it.kind == TileKind.Gpu }.label)
        assertEquals("C:", tiles.first { it.kind == TileKind.Disk }.label)
        assertEquals(listOf(1.0, 4.0, 5.0), tiles.first { it.kind == TileKind.Disk }.series)
        assertEquals(BatteryNote.Full, tiles.first { it.kind == TileKind.Battery }.battery)
    }

    @Test
    fun cpu_tile_shows_the_system_temperature_when_the_die_is_unknown() {
        val s = snapshot().copy(sensors = listOf(Sensor("System (TZ01)", 76.0, "°C")))

        val cpu = DashboardModel.tiles(s, emptyList(), tablet = false, processes = emptyList()).first { it.kind == TileKind.Cpu }

        assertTrue(cpu.detail, cpu.detail.contains("76°C"))
        assertEquals(76.0, cpu.systemTempC!!, 0.0)
    }

    @Test
    fun graph_follows_history_and_rates_read_well() {
        val history = listOf(10.0, 20.0, 30.0).map { snapshot().copy(cpu = Cpu(it)) }
        val tiles = DashboardModel.tiles(snapshot(), history, tablet = false, processes = emptyList())

        assertEquals(listOf(10.0, 20.0, 30.0), tiles.first { it.kind == TileKind.Cpu }.series)
        assertEquals("↓ 11.8 MB/s", tiles.first { it.kind == TileKind.Network }.value)
    }
    @Test
    fun cpu_tile_splits_user_and_system_and_lists_cores() {
        val s = snapshot().copy(cpu = Cpu(24.0, system = 5.0, cores = listOf(10.0, 80.0)))
        val history = listOf(1.0, 2.0).map { snapshot().copy(cpu = Cpu(20.0, system = it)) }

        val cpu = DashboardModel.tiles(s, history, tablet = false, processes = emptyList()).first { it.kind == TileKind.Cpu }

        assertEquals("19%", cpu.stats.first { it.kind == StatKind.User }.value)
        assertEquals("5%", cpu.stats.first { it.kind == StatKind.System }.value)
        assertEquals(listOf(1.0, 2.0), cpu.secondary)
        assertEquals(listOf(10.0, 80.0), cpu.cores)
    }

    @Test
    fun memory_tile_has_used_and_commit_rings() {
        val s = snapshot().copy(ram = Ram(63.0, 20.1, 32.0, commitPct = 48.0, cachedGb = 9.0))

        val ram = DashboardModel.tiles(s, emptyList(), tablet = false, processes = emptyList()).first { it.kind == TileKind.Ram }

        assertEquals(listOf(StatKind.Used to 63.0, StatKind.Commit to 48.0), ram.rings.map { it.kind to it.percent })
        assertEquals("20.1 GB", ram.stats.first { it.kind == StatKind.Used }.value)
        assertEquals("11.9 GB", ram.stats.first { it.kind == StatKind.Available }.value)
        assertEquals("9.0 GB", ram.stats.first { it.kind == StatKind.Cached }.value)
    }

    @Test
    fun network_tile_carries_upload_history() {
        val history = listOf(100.0, 300.0).map { snapshot().copy(net = Net(5.0, it, "Wi-Fi")) }

        val net = DashboardModel.tiles(snapshot(), history, tablet = false, processes = emptyList()).first { it.kind == TileKind.Network }

        assertEquals(listOf(100.0, 300.0), net.secondary)
    }

    @Test
    fun uptime_reads_short() {
        assertEquals("1h 12m", DashboardModel.uptime(4320))
        assertEquals("1d 1h", DashboardModel.uptime(90_000))
        assertEquals("5m", DashboardModel.uptime(300))
        assertEquals("840 MB", DashboardModel.memory(840.0))
        assertEquals("1.2 GB", DashboardModel.memory(1228.8))
    }

    @Test
    fun disk_and_cpu_expose_raw_fields_for_localized_formatting() {
        val s = snapshot().copy(
            cpu = Cpu(usage = 50.0, ghz = 4.2, tempC = null),
            sensors = listOf(Sensor("System (TZ01)", 68.0, "°C")),
            disk = Disk("0 C:", 12.0, 256.0),
        )
        val tiles = DashboardModel.tiles(s, emptyList(), tablet = false, processes = emptyList())
        val cpu = tiles.first { it.kind == TileKind.Cpu }
        val disk = tiles.first { it.kind == TileKind.Disk }

        assertEquals("4.2 GHz", cpu.ghzText)
        assertEquals(68.0, cpu.systemTempC!!, 0.0)
        assertEquals(256.0, disk.freeGb!!, 0.0)
    }

    @Test
    fun section_headings_uppercase_ascii_but_keep_thai_untouched() {
        assertTrue("Memory".isAscii())
        assertEquals("MEMORY", "Memory".sectionHeading())
        assertFalse("หน่วยความจำ".isAscii())
        assertEquals("หน่วยความจำ", "หน่วยความจำ".sectionHeading())
    }
}
