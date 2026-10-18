package com.kil0bit.micastats.display.ui

import com.kil0bit.micastats.display.protocol.Proc
import com.kil0bit.micastats.display.protocol.Snapshot
import java.util.Locale

enum class TileKind { Cpu, Gpu, Ram, Network, Disk, Battery, Processes, Sensors }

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
)

object DashboardModel {
    private const val DASH = "—"

    /** Phone: six tiles (battery, or sensors on a PC without one). Tablet adds top processes and sensors. */
    fun tiles(snapshot: Snapshot?, history: List<Snapshot>, tablet: Boolean, processes: List<Proc>): List<TileModel> {
        val s = snapshot ?: return emptyList()
        val hot = s.hot.toSet()
        val tiles = mutableListOf(
            TileModel(TileKind.Cpu, pct(s.cpu.usage),
                listOf(s.cpu.ghz?.let { "%.1f GHz".f(it) } ?: "$DASH GHz", s.cpu.tempC?.let { "%.0f°C".f(it) } ?: "$DASH°C").joinToString(" · "),
                history.map { it.cpu.usage }, "cpu" in hot),
            TileModel(TileKind.Gpu, pct(s.gpu.usage),
                listOf(s.gpu.tempC?.let { "%.0f°C".f(it) } ?: "$DASH°C", s.gpu.vramGb?.let { "%.1f GB".f(it) } ?: "$DASH GB").joinToString(" · "),
                history.map { it.gpu.usage }, "gpu" in hot, label = s.gpu.name),
            TileModel(TileKind.Ram, pct(s.ram.pct), "%.1f / %.0f GB".f(s.ram.usedGb, s.ram.totalGb),
                history.map { it.ram.pct }, "ram" in hot),
            TileModel(TileKind.Network, "↓ " + rate(s.net.downBps), "↑ " + rate(s.net.upBps),
                history.map { it.net.downBps }, label = s.net.adapter),
            s.disk?.let { TileModel(TileKind.Disk, pct(it.activity), "%.0f GB free".f(it.freeGb), emptyList(), "disk" in hot, label = it.name) }
                ?: TileModel(TileKind.Disk, DASH, DASH),
        )
        val battery = s.battery?.let {
            TileModel(TileKind.Battery, "${it.pct}%",
                listOfNotNull(if (it.charging) "⚡" else null, it.minutesLeft?.let { m -> "%dh %02dm".f(m / 60, m % 60) }).joinToString(" "),
                emptyList(), "battery" in hot)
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
