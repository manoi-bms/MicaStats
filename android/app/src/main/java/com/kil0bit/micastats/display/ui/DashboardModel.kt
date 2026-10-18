package com.kil0bit.micastats.display.ui

import com.kil0bit.micastats.display.protocol.Proc
import com.kil0bit.micastats.display.protocol.Snapshot
import java.util.Locale

enum class TileKind { Cpu, Gpu, Ram, Network, Disk, Battery, Processes, Sensors }

/** What the battery is doing, shown as words in the phone's language. */
enum class BatteryNote { None, Charging, Full, OnBattery }

/**
 * One dashboard tile, ready to draw: [value] is the big number, [detail] the small line under the
 * graph, [series] the last minute (0..100 for percentages), [lines] the rows of a list tile.
 * Unknown readings are shown as "—", never as -1.
 */
data class TileModel(
    val kind: TileKind,
    val value: String,
    val detail: String,
    val series: List<Double> = emptyList(),
    val hot: Boolean = false,
    val lines: List<String> = emptyList(),
    val label: String = "",
    /** 0..100 when the big value is a percentage, for the tile's gauge. */
    val percent: Double? = null,
    val battery: BatteryNote = BatteryNote.None,
    /** The firmware's "System" temperature, shown on the CPU tile when the CPU's own is unknown. */
    val systemTempC: Double? = null,
)

object DashboardModel {
    private const val DASH = "—"

    /** Phone: six tiles (battery, or sensors on a PC without one). Tablet adds top processes and sensors. */
    fun tiles(snapshot: Snapshot?, history: List<Snapshot>, tablet: Boolean, processes: List<Proc>): List<TileModel> {
        val s = snapshot ?: return emptyList()
        val hot = s.hot.toSet()
        // The PC reads the CPU die only through a monitoring tool; without one, the firmware's
        // "System" zone is the honest next best thing, and it is labelled as such.
        val system = if (s.cpu.tempC == null) s.sensors.firstOrNull { it.name.startsWith("System") && it.unit == "°C" }?.value else null
        val cpuTemp = s.cpu.tempC?.let { "%.0f°C".f(it) } ?: system?.let { "System %.0f°C".f(it) } ?: "$DASH°C"
        val tiles = mutableListOf(
            TileModel(TileKind.Cpu, pct(s.cpu.usage),
                listOf(s.cpu.ghz?.let { "%.1f GHz".f(it) } ?: "$DASH GHz", cpuTemp).joinToString(" · "),
                history.map { it.cpu.usage }, "cpu" in hot, percent = s.cpu.usage, systemTempC = system),
            TileModel(TileKind.Gpu, pct(s.gpu.usage),
                listOf(s.gpu.tempC?.let { "%.0f°C".f(it) } ?: "$DASH°C", s.gpu.vramGb?.let { "%.1f GB".f(it) } ?: "$DASH GB").joinToString(" · "),
                history.map { it.gpu.usage }, "gpu" in hot, label = gpuLabel(s.gpu.name), percent = s.gpu.usage),
            TileModel(TileKind.Ram, pct(s.ram.pct), "%.1f / %.0f GB".f(s.ram.usedGb, s.ram.totalGb),
                history.map { it.ram.pct }, "ram" in hot, percent = s.ram.pct),
            TileModel(TileKind.Network, "↓ " + rate(s.net.downBps), "↑ " + rate(s.net.upBps),
                history.map { it.net.downBps }, label = s.net.adapter),
            s.disk?.let {
                TileModel(TileKind.Disk, pct(it.activity), "%.0f GB free".f(it.freeGb), history.mapNotNull { h -> h.disk?.activity },
                    "disk" in hot, label = diskLabel(it.name), percent = it.activity)
            } ?: TileModel(TileKind.Disk, DASH, DASH),
        )
        val battery = s.battery?.let {
            TileModel(TileKind.Battery, "${it.pct}%",
                it.minutesLeft?.let { m -> "%dh %02dm".f(m / 60, m % 60) } ?: "",
                emptyList(), "battery" in hot, percent = it.pct.toDouble(),
                battery = when {
                    it.charging -> BatteryNote.Charging
                    it.pct >= 99 -> BatteryNote.Full
                    else -> BatteryNote.OnBattery
                })
        }
        val sensors = TileModel(TileKind.Sensors, s.sensors.size.toString(), "",
            lines = s.sensors.take(6).map { "${it.name}  ${"%.0f".f(it.value)}${it.unit}" })
        if (tablet) {
            battery?.let(tiles::add)
            tiles += TileModel(TileKind.Processes, processes.firstOrNull()?.let { "%.0f%%".f(it.cpu) } ?: DASH, "",
                lines = processes.take(5).map { "${it.name}  ${"%.1f".f(it.cpu)}%  ${"%.0f".f(it.ramMb)} MB" })
            tiles += sensors
        } else {
            tiles += battery ?: sensors
        }
        return tiles
    }

    private fun pct(value: Double) = "%.0f%%".f(value)

    /** "Default" or "Auto" is a setting, not a GPU name; say nothing rather than that. */
    private fun gpuLabel(name: String) = name.takeUnless { it.isBlank() || it.equals("Default", true) || it.equals("Auto", true) || it == "GPU" } ?: ""

    /** Windows counters name disks "0 C:"; the drive letter is what people know. */
    private fun diskLabel(name: String) = name.trim().replace(Regex("""^\d+\s+"""), "")

    /** Bytes per second as KB/s, MB/s or GB/s, like MicaStats. */
    fun rate(bytesPerSecond: Double): String {
        val kb = bytesPerSecond / 1024
        return when {
            kb >= 1024 * 1024 -> "%.1f GB/s".f(kb / 1024 / 1024)
            kb >= 1024 -> "%.1f MB/s".f(kb / 1024)
            else -> "%.0f KB/s".f(kb)
        }
    }

    private fun String.f(vararg args: Any) = String.format(Locale.US, this, *args)
}
