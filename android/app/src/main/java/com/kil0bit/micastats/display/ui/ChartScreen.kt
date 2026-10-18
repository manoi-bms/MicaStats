package com.kil0bit.micastats.display.ui

import android.content.res.Configuration
import androidx.activity.compose.BackHandler
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.PathEffect
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.kil0bit.micastats.display.R
import com.kil0bit.micastats.display.protocol.Proc
import com.kil0bit.micastats.display.protocol.Snapshot

private val Windows = listOf(60, 300, 600)

/**
 * One reading in detail, the way iStat Menus shows it: a large chart over the chosen time with
 * gridlines, and the numbers that matter beside it. Back or the arrow returns to the dashboard.
 */
@Composable
fun ChartScreen(kind: TileKind, samples: List<Snapshot>, processes: List<Proc>, onClose: () -> Unit) {
    BackHandler(onBack = onClose)
    KeepScreenOnAndImmersive()
    var window by rememberSaveable { mutableIntStateOf(60) }
    val data = ChartModel.of(kind, samples, window)
    val (color, glyph) = when (kind) {
        TileKind.Cpu -> Palette.Cpu to Glyphs.Cpu
        TileKind.Gpu -> Palette.Gpu to Glyphs.Gpu
        TileKind.Ram -> Palette.Memory to Glyphs.Memory
        TileKind.Network -> Palette.Network to Glyphs.Network
        TileKind.Disk -> Palette.Disk to Glyphs.Disk
        TileKind.Battery -> Palette.Battery to Glyphs.Battery
        TileKind.Processes -> Palette.Processes to Glyphs.Processes
        TileKind.Sensors -> Palette.Sensors to Glyphs.Sensors
    }
    val landscape = LocalConfiguration.current.orientation == Configuration.ORIENTATION_LANDSCAPE
    Column(
        Modifier
            .fillMaxSize()
            .background(Palette.Screen)
            .padding(horizontal = 14.dp, vertical = 10.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
            IconButton(onClick = onClose) {
                Icon(Glyphs.Chevron, stringResource(R.string.back), tint = Palette.Muted, modifier = Modifier.rotate(180f))
            }
            Box(Modifier.size(30.dp).clip(CircleShape).background(color.copy(alpha = 0.16f)), contentAlignment = Alignment.Center) {
                Icon(glyph, null, tint = color, modifier = Modifier.size(17.dp))
            }
            Spacer(Modifier.width(10.dp))
            Text(title(kind), color = Palette.Ink, fontSize = 20.sp, fontWeight = FontWeight.SemiBold, modifier = Modifier.weight(1f))
            if (data.series.isNotEmpty()) Windows.forEach { seconds ->
                val selected = seconds == window
                Text(
                    stringResource(R.string.minutes_short, seconds / 60),
                    color = if (selected) Palette.Background else Palette.Muted,
                    fontSize = 12.sp, fontWeight = FontWeight.SemiBold,
                    modifier = Modifier
                        .padding(start = 6.dp)
                        .clip(RoundedCornerShape(50))
                        .background(if (selected) color else Palette.TileHigh)
                        .clickable { window = seconds }
                        .padding(horizontal = 12.dp, vertical = 6.dp),
                )
            }
        }
        val body: @Composable (Modifier) -> Unit = { m ->
            Box(m.clip(RoundedCornerShape(18.dp)).background(Palette.Tile).border(1.dp, Palette.Outline, RoundedCornerShape(18.dp)).padding(14.dp)) {
                when {
                    kind == TileKind.Processes -> ListBody(processes.map { "${it.name}|${"%.1f".format(it.cpu)}%  ·  ${"%.0f".format(it.ramMb)} MB" })
                    kind == TileKind.Sensors -> ListBody(samples.lastOrNull()?.sensors?.map { "${it.name}|${"%.1f".format(it.value)} ${it.unit}" } ?: emptyList())
                    else -> BigChart(data, color, Modifier.fillMaxSize())
                }
            }
        }
        val stats: @Composable (Modifier) -> Unit = { m ->
            Column(m.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                data.stats.forEach { stat -> StatRow(stat, if (stat.kind == StatKind.Up || stat.kind == StatKind.PeakUp) Palette.Processes else color) }
            }
        }
        if (landscape) {
            Row(Modifier.weight(1f), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                body(Modifier.weight(2.4f).fillMaxHeight())
                if (data.stats.isNotEmpty()) stats(Modifier.weight(1f).fillMaxHeight())
            }
        } else {
            body(Modifier.weight(1f).fillMaxWidth())
            if (data.stats.isNotEmpty()) stats(Modifier.fillMaxWidth())
        }
    }
}

@Composable
private fun title(kind: TileKind) = stringResource(
    when (kind) {
        TileKind.Cpu -> R.string.tile_cpu
        TileKind.Gpu -> R.string.tile_gpu
        TileKind.Ram -> R.string.tile_ram
        TileKind.Network -> R.string.tile_network
        TileKind.Disk -> R.string.tile_disk
        TileKind.Battery -> R.string.tile_battery
        TileKind.Processes -> R.string.tile_processes
        TileKind.Sensors -> R.string.tile_sensors
    },
)

@Composable
private fun StatRow(stat: Stat, color: Color) {
    Row(
        Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(12.dp))
            .background(Palette.Tile)
            .border(1.dp, Palette.Outline, RoundedCornerShape(12.dp))
            .padding(horizontal = 14.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(Modifier.size(8.dp).clip(CircleShape).background(color))
        Spacer(Modifier.width(10.dp))
        Text(statName(stat.kind), color = Palette.Muted, fontSize = 13.sp, modifier = Modifier.weight(1f))
        Text(stat.value, color = Palette.Ink, fontSize = 16.sp, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

@Composable
private fun statName(kind: StatKind) = stringResource(
    when (kind) {
        StatKind.Current -> R.string.stat_current
        StatKind.Average -> R.string.stat_average
        StatKind.Peak -> R.string.stat_peak
        StatKind.Clock -> R.string.stat_clock
        StatKind.Temperature -> R.string.stat_temperature
        StatKind.SystemTemperature -> R.string.stat_system_temperature
        StatKind.Video -> R.string.stat_video
        StatKind.Used -> R.string.stat_used
        StatKind.Down -> R.string.stat_down
        StatKind.Up -> R.string.stat_up
        StatKind.PeakDown -> R.string.stat_peak_down
        StatKind.PeakUp -> R.string.stat_peak_up
        StatKind.Adapter -> R.string.stat_adapter
        StatKind.Free -> R.string.stat_free
        StatKind.Status -> R.string.stat_status
    },
)

/** Rows of "name|value". */
@Composable
private fun ListBody(rows: List<String>) {
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        rows.forEach { row ->
            val (name, value) = row.split('|', limit = 2).let { it[0] to it.getOrElse(1) { "" } }
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(name, color = Palette.Ink, fontSize = 15.sp, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f))
                Text(value, color = Palette.Muted, fontSize = 14.sp)
            }
        }
    }
}

/** A large area chart with quarter gridlines and a scale on the right edge. */
@Composable
private fun BigChart(data: ChartData, color: Color, modifier: Modifier) {
    Column(modifier) {
        Row(Modifier.weight(1f)) {
            Canvas(Modifier.weight(1f).fillMaxHeight()) {
                val dash = PathEffect.dashPathEffect(floatArrayOf(4.dp.toPx(), 6.dp.toPx()))
                for (q in 0..4) {
                    val y = size.height * q / 4
                    drawLine(Palette.Outline, Offset(0f, y), Offset(size.width, y), strokeWidth = 1.dp.toPx(), pathEffect = if (q in 1..3) dash else null)
                }
                data.series.forEach { series ->
                    val values = series.values
                    if (values.size < 2) return@forEach
                    val lineColor = if (series.secondary) Palette.Processes else color
                    val step = size.width / (values.size - 1)
                    fun point(i: Int) = Offset(i * step, size.height - (values[i].coerceIn(0.0, data.max) / data.max * size.height).toFloat())
                    val line = Path().apply {
                        moveTo(point(0).x, point(0).y)
                        for (i in 1 until values.size) {
                            val a = point(i - 1)
                            val b = point(i)
                            val mid = (a.x + b.x) / 2
                            cubicTo(mid, a.y, mid, b.y, b.x, b.y)
                        }
                    }
                    val fill = Path().apply {
                        addPath(line)
                        lineTo(size.width, size.height)
                        lineTo(0f, size.height)
                        close()
                    }
                    drawPath(fill, Brush.verticalGradient(listOf(lineColor.copy(alpha = if (series.secondary) 0.15f else 0.30f), Color.Transparent)))
                    drawPath(line, lineColor, style = Stroke(width = 2.5.dp.toPx(), cap = StrokeCap.Round))
                    drawCircle(lineColor, radius = 4.dp.toPx(), center = point(values.lastIndex))
                }
            }
            Column(Modifier.fillMaxHeight().padding(start = 8.dp), verticalArrangement = Arrangement.SpaceBetween) {
                for (q in 4 downTo 0) {
                    val value = data.max * q / 4
                    Text(if (data.percent) "%.0f%%".format(value) else DashboardModel.rate(value), color = Palette.Faint, fontSize = 10.sp)
                }
            }
        }
    }
}
