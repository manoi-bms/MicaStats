package com.kil0bit.micastats.display.ui

import com.kil0bit.micastats.display.protocol.Cpu
import com.kil0bit.micastats.display.protocol.Gpu
import com.kil0bit.micastats.display.protocol.Net
import com.kil0bit.micastats.display.protocol.Ram
import com.kil0bit.micastats.display.protocol.Snapshot
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class ChartModelTest {
    private fun sample(t: Long, cpu: Double, down: Double = 0.0, up: Double = 0.0) = Snapshot(
        t = t, cpu = Cpu(cpu, 4.0, null), gpu = Gpu(5.0, 50.0, 0.5, ""), ram = Ram(60.0, 38.0, 64.0),
        net = Net(down, up, "Wi-Fi"),
    )

    @Test
    fun cpu_chart_has_current_average_and_peak() {
        val samples = listOf(10.0, 30.0, 20.0).mapIndexed { i, v -> sample(i * 1000L, v) }

        val chart = ChartModel.of(TileKind.Cpu, samples, windowSeconds = 60)

        assertEquals(listOf(10.0, 30.0, 20.0), chart.series.single().values)
        assertEquals(100.0, chart.max, 0.0)
        assertEquals("20%", chart.stats.first { it.kind == StatKind.Current }.value)
        assertEquals("20%", chart.stats.first { it.kind == StatKind.Average }.value)
        assertEquals("30%", chart.stats.first { it.kind == StatKind.Peak }.value)
    }

    @Test
    fun window_keeps_only_the_most_recent_samples() {
        val samples = (0 until 600).map { sample(it * 1000L, it.toDouble() % 100) }

        assertEquals(60, ChartModel.of(TileKind.Cpu, samples, windowSeconds = 60).series.single().values.size)
        assertEquals(300, ChartModel.of(TileKind.Cpu, samples, windowSeconds = 300).series.single().values.size)
    }

    @Test
    fun network_draws_download_and_upload_on_one_scale() {
        val samples = listOf(sample(0, 1.0, down = 2_000_000.0, up = 100_000.0), sample(1000, 1.0, down = 4_000_000.0, up = 300_000.0))

        val chart = ChartModel.of(TileKind.Network, samples, windowSeconds = 60)

        assertEquals(2, chart.series.size)
        assertEquals(4_000_000.0, chart.max, 0.0)
        assertTrue(chart.stats.any { it.kind == StatKind.PeakDown && it.value == "3.8 MB/s" })
    }
    @Test
    fun cpu_chart_stacks_system_time_when_known() {
        val samples = listOf(2.0, 6.0).mapIndexed { i, sys -> sample(i * 1000L, 20.0).let { it.copy(cpu = it.cpu.copy(system = sys)) } }

        val chart = ChartModel.of(TileKind.Cpu, samples, windowSeconds = 60)

        assertEquals(listOf(2.0, 6.0), chart.series.single { it.secondary }.values)
        assertEquals("6%", chart.stats.first { it.kind == StatKind.System }.value)
    }
}
