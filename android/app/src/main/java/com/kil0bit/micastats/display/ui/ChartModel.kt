package com.kil0bit.micastats.display.ui

import com.kil0bit.micastats.display.protocol.Snapshot
import java.util.Locale

/** The named numbers under a chart; the screen turns each kind into words in the phone's language. */
enum class StatKind { Current, Average, Peak, Clock, Temperature, SystemTemperature, Video, Used, Down, Up, PeakDown, PeakUp, Adapter, Free, Status, User, System, Commit, Cached, Load, Available }

data class Stat(val kind: StatKind, val value: String)

/** A ring gauge: [percent] fills it (0..100), [text] is written inside, [kind] names it underneath. */
data class Ring(val kind: StatKind, val percent: Double, val text: String)

/** One line on a chart. [secondary] lines use the second accent (upload on the network chart). */
data class ChartSeries(val values: List<Double>, val secondary: Boolean = false)

/** Everything an iStat-style chart screen shows for one reading over the chosen time. */
data class ChartData(val series: List<ChartSeries>, val max: Double, val percent: Boolean, val stats: List<Stat>)

object ChartModel {
    private const val DASH = "—"

    fun of(kind: TileKind, samples: List<Snapshot>, windowSeconds: Int): ChartData {
        val window = samples.takeLast(windowSeconds.coerceAtLeast(2))
        val last = window.lastOrNull()
        return when (kind) {
            TileKind.Cpu -> percentChart(window.map { it.cpu.usage }, listOfNotNull(
                last?.cpu?.system?.let { Stat(StatKind.System, "%.0f%%".f(it)) },
                Stat(StatKind.Clock, last?.cpu?.ghz?.let { "%.2f GHz".f(it) } ?: DASH),
                last?.cpu?.tempC?.let { Stat(StatKind.Temperature, "%.0f°C".f(it)) }
                    ?: last?.sensors?.firstOrNull { it.name.startsWith("System") }?.let { Stat(StatKind.SystemTemperature, "%.0f°C".f(it.value)) },
            ), stacked = if (last?.cpu?.system != null) window.map { it.cpu.system ?: 0.0 } else null)
            TileKind.Gpu -> percentChart(window.map { it.gpu.usage }, listOf(
                Stat(StatKind.Temperature, last?.gpu?.tempC?.let { "%.0f°C".f(it) } ?: DASH),
                Stat(StatKind.Video, last?.gpu?.vramGb?.let { "%.1f GB".f(it) } ?: DASH),
            ))
            TileKind.Ram -> percentChart(window.map { it.ram.pct }, listOf(
                Stat(StatKind.Used, last?.let { "%.1f / %.0f GB".f(it.ram.usedGb, it.ram.totalGb) } ?: DASH),
            ))
            TileKind.Disk -> percentChart(window.mapNotNull { it.disk?.activity }, listOf(
                Stat(StatKind.Free, last?.disk?.let { "%.0f GB".f(it.freeGb) } ?: DASH),
            ))
            TileKind.Battery -> percentChart(window.mapNotNull { it.battery?.pct?.toDouble() }, emptyList())
            TileKind.Network -> {
                val down = window.map { it.net.downBps }
                val up = window.map { it.net.upBps }
                ChartData(
                    listOf(ChartSeries(down), ChartSeries(up, secondary = true)),
                    max = (down + up).maxOrNull()?.coerceAtLeast(1024.0) ?: 1024.0,
                    percent = false,
                    stats = listOf(
                        Stat(StatKind.Down, DashboardModel.rate(down.lastOrNull() ?: 0.0)),
                        Stat(StatKind.Up, DashboardModel.rate(up.lastOrNull() ?: 0.0)),
                        Stat(StatKind.PeakDown, DashboardModel.rate(down.maxOrNull() ?: 0.0)),
                        Stat(StatKind.PeakUp, DashboardModel.rate(up.maxOrNull() ?: 0.0)),
                        Stat(StatKind.Adapter, last?.net?.adapter?.ifEmpty { DASH } ?: DASH),
                    ),
                )
            }
            TileKind.Processes, TileKind.Sensors -> ChartData(emptyList(), 100.0, true, emptyList())
        }
    }

    /** [stacked] is a part of each value (kernel time inside CPU), drawn over the bars in red. */
    private fun percentChart(values: List<Double>, extra: List<Stat>, stacked: List<Double>? = null) = ChartData(
        listOfNotNull(ChartSeries(values), stacked?.let { ChartSeries(it, secondary = true) }),
        max = 100.0,
        percent = true,
        stats = listOf(
            Stat(StatKind.Current, values.lastOrNull()?.let { "%.0f%%".f(it) } ?: DASH),
            Stat(StatKind.Average, if (values.isEmpty()) DASH else "%.0f%%".f(values.average())),
            Stat(StatKind.Peak, values.maxOrNull()?.let { "%.0f%%".f(it) } ?: DASH),
        ) + extra,
    )

    private fun String.f(vararg args: Any) = String.format(Locale.US, this, *args)
}
