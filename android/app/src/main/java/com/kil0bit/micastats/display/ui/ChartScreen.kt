package com.kil0bit.micastats.display.ui

import android.content.res.Configuration
import androidx.activity.compose.BackHandler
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
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.kil0bit.micastats.display.R
import com.kil0bit.micastats.display.protocol.Proc
import com.kil0bit.micastats.display.protocol.Snapshot
import java.util.Locale

private val Windows = listOf(60, 300, 600)

/**
 * One reading in detail, the way iStat Menus shows it: a large chart over the chosen time with
 * gridlines, and the numbers that matter beside it. Back or the arrow returns to the dashboard.
 */
@Composable
fun ChartScreen(kind: TileKind, samples: List<Snapshot>, processes: List<Proc>, dimmed: Boolean = false, onClose: () -> Unit) {
    BackHandler(onBack = onClose)
    KeepScreenOnAndImmersive(dimmed = dimmed)
    var window by rememberSaveable { mutableIntStateOf(60) }
    val data = ChartModel.of(kind, samples, window)
    val accent = kind.accent()
    val color = accent.bright
    val glyph = when (kind) {
        TileKind.Cpu -> Glyphs.Cpu
        TileKind.Gpu -> Glyphs.Gpu
        TileKind.Ram -> Glyphs.Memory
        TileKind.Network -> Glyphs.Network
        TileKind.Disk -> Glyphs.Disk
        TileKind.Battery -> Glyphs.Battery
        TileKind.Processes -> Glyphs.Processes
        TileKind.Sensors -> Glyphs.Sensors
    }
    val landscape = LocalConfiguration.current.orientation == Configuration.ORIENTATION_LANDSCAPE
    val cardShape = RoundedCornerShape(18.dp)
    Column(
        Modifier
            .fillMaxSize()
            .padding(horizontal = 14.dp, vertical = 10.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
            IconButton(onClick = onClose) {
                Icon(Glyphs.Chevron, stringResource(R.string.back), tint = Palette.Muted, modifier = Modifier.rotate(180f))
            }
            Orb(accent, Modifier.size(30.dp)) {
                Icon(glyph, null, tint = Color.White, modifier = Modifier.size(16.dp))
            }
            Spacer(Modifier.width(10.dp))
            Text(title(kind), color = Palette.Ink, fontSize = 20.sp, fontWeight = FontWeight.SemiBold,
                maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f))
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
                        .border(1.dp, if (selected) color else Palette.Outline, RoundedCornerShape(50))
                        .clickable { window = seconds }
                        .padding(horizontal = 12.dp, vertical = 6.dp),
                )
            }
        }
        val body: @Composable (Modifier) -> Unit = { m ->
            Box(
                m.raised(18.dp, accent.deep)
                    .clip(cardShape)
                    .background(Palette.CardFace)
                    .border(1.dp, Palette.Bevel, cardShape)
                    .padding(14.dp),
            ) {
                when {
                    kind == TileKind.Processes -> ListBody(processes.map {
                        "${it.name}|${"%.1f".format(Locale.US, it.cpu)}%  ·  ${DashboardModel.memory(it.ramMb)}"
                    })
                    kind == TileKind.Sensors -> ListBody(samples.lastOrNull()?.sensors?.map {
                        "${it.name}|${"%.1f".format(Locale.US, it.value)} ${it.unit}"
                    } ?: emptyList())
                    else -> BigChart(data, accent, Modifier.fillMaxSize())
                }
            }
        }
        val stats: @Composable (Modifier) -> Unit = { m ->
            Column(m.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                data.stats.forEach { stat ->
                    val dotColor = when (stat.kind) {
                        StatKind.Up, StatKind.PeakUp, StatKind.System -> Palette.Red
                        else -> color
                    }
                    StatRow(stat, dotColor)
                }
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
    val shape = RoundedCornerShape(12.dp)
    Row(
        Modifier
            .fillMaxWidth()
            .clip(shape)
            .background(Palette.CardFace)
            .border(1.dp, Palette.Bevel, shape)
            .padding(horizontal = 14.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(Modifier.size(8.dp).clip(CircleShape).background(color))
        Spacer(Modifier.width(10.dp))
        Text(statName(stat.kind), color = Palette.Muted, fontSize = 13.sp, maxLines = 1, overflow = TextOverflow.Ellipsis,
            modifier = Modifier.weight(1f).padding(end = 8.dp))
        Text(stat.value, color = Palette.Ink, fontSize = 16.sp, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

@Composable
internal fun statName(kind: StatKind) = stringResource(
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
        StatKind.User -> R.string.stat_user
        StatKind.System -> R.string.stat_system
        StatKind.Commit -> R.string.stat_commit
        StatKind.Cached -> R.string.stat_cached
        StatKind.Load -> R.string.stat_load
        StatKind.Available -> R.string.stat_available
    },
)

/** Rows of "name|value". */
@Composable
private fun ListBody(rows: List<String>) {
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        rows.forEach { row ->
            val (name, value) = row.split('|', limit = 2).let { it[0] to it.getOrElse(1) { "" } }
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(name, color = Palette.Ink, fontSize = 15.sp, maxLines = 1, overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f).padding(end = 8.dp))
                Text(value, color = Palette.Muted, fontSize = 14.sp, maxLines = 1)
            }
        }
    }
}

/**
 * The chosen window as iStat-style gradient bars with a scale on the right. CPU stacks its kernel
 * time in red; network puts upload above the line and download below it.
 */
@Composable
private fun BigChart(data: ChartData, accent: Accent, modifier: Modifier) {
    val main = data.series.firstOrNull { !it.secondary }?.values ?: emptyList()
    val second = data.series.firstOrNull { it.secondary }?.values ?: emptyList()
    val bars = main.size.coerceIn(2, 120)
    if (!data.percent) {
        val peak = data.max.coerceAtLeast(64.0 * 1024)
        val peakLabel = DashboardModel.rate(peak)
        Row(modifier) {
            MirrorGraph(second, main, accent, Modifier.weight(1f).fillMaxHeight(), bars = bars)
            Column(Modifier.fillMaxHeight().padding(start = 8.dp), horizontalAlignment = Alignment.End, verticalArrangement = Arrangement.SpaceBetween) {
                Text("↑ $peakLabel", color = Palette.Red.copy(alpha = 0.85f), fontSize = 10.sp, textAlign = TextAlign.End)
                Text("0", color = Palette.Faint, fontSize = 10.sp, textAlign = TextAlign.End)
                Text("↓ $peakLabel", color = accent.bright.copy(alpha = 0.85f), fontSize = 10.sp, textAlign = TextAlign.End)
            }
        }
        return
    }
    Row(modifier) {
        BarGraph(main, accent, Modifier.weight(1f).fillMaxHeight(), max = data.max, stacked = second, bars = bars)
        Column(Modifier.fillMaxHeight().padding(start = 8.dp), horizontalAlignment = Alignment.End, verticalArrangement = Arrangement.SpaceBetween) {
            for (q in 4 downTo 0) {
                Text("%.0f%%".format(Locale.US, data.max * q / 4), color = Palette.Faint, fontSize = 10.sp, textAlign = TextAlign.End)
            }
        }
    }
}
