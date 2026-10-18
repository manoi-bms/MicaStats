package com.kil0bit.micastats.display.ui

import android.content.res.Configuration
import android.view.WindowManager
import androidx.activity.compose.LocalActivity
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.kil0bit.micastats.display.R
import com.kil0bit.micastats.display.net.AlertNote
import com.kil0bit.micastats.display.net.Via
import kotlinx.coroutines.delay
import java.text.DateFormat
import java.util.Date

@Composable
fun DashboardScreen(
    pcName: String,
    via: Via,
    stale: Boolean,
    tiles: List<TileModel>,
    alert: AlertNote?,
    tablet: Boolean,
    onChoosePc: () -> Unit,
    onForget: () -> Unit,
) {
    KeepScreenOnAndImmersive()
    val landscape = LocalConfiguration.current.orientation == Configuration.ORIENTATION_LANDSCAPE
    val columns = when {
        !landscape -> 2
        tablet -> 4
        else -> 3
    }
    Column(
        Modifier
            .fillMaxSize()
            .background(Palette.Background)
            .padding(10.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Header(pcName, via, stale, onChoosePc, onForget)
        val hotTitle = tiles.firstOrNull { it.hot }?.let { tileTitle(it) }
        if (alert != null || hotTitle != null) AlertBar(alert?.let { "${it.label} — ${it.detail}" } ?: stringResource(R.string.over_threshold, hotTitle!!))
        val rows = tiles.chunked(columns)
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            rows.forEach { row ->
                Row(Modifier.weight(1f), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    row.forEach { tile -> Tile(tile, Modifier.weight(1f).fillMaxSize()) }
                    repeat(columns - row.size) { Spacer(Modifier.weight(1f)) }
                }
            }
        }
    }
}

@Composable
private fun Header(pcName: String, via: Via, stale: Boolean, onChoosePc: () -> Unit, onForget: () -> Unit) {
    var now by remember { mutableStateOf(Date()) }
    LaunchedEffect(Unit) {
        while (true) {
            now = Date()
            delay(15_000)
        }
    }
    var menu by remember { mutableStateOf(false) }
    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
        Box(Modifier.size(9.dp).clip(CircleShape).background(if (stale) Palette.Muted else Palette.Accent))
        Spacer(Modifier.width(8.dp))
        Text("MicaStats · $pcName", color = Palette.Ink, fontSize = 13.sp, fontWeight = FontWeight.SemiBold,
            maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f))
        Text(
            listOfNotNull(
                if (stale) stringResource(R.string.reconnecting) else null,
                stringResource(if (via == Via.Usb) R.string.via_usb else R.string.via_wifi),
                DateFormat.getTimeInstance(DateFormat.SHORT).format(now),
            ).joinToString(" · "),
            color = Palette.Muted, fontSize = 12.sp,
        )
        Box {
            TextButton(onClick = { menu = true }) { Text("⋮", color = Palette.Muted, fontSize = 16.sp) }
            DropdownMenu(expanded = menu, onDismissRequest = { menu = false }) {
                DropdownMenuItem(text = { Text(stringResource(R.string.choose_pc)) }, onClick = { menu = false; onChoosePc() })
                DropdownMenuItem(text = { Text(stringResource(R.string.forget_pc)) }, onClick = { menu = false; onForget() })
            }
        }
    }
}

@Composable
private fun AlertBar(text: String) {
    Text(
        "⚠ $text",
        color = Palette.Amber,
        fontSize = 13.sp,
        maxLines = 1,
        overflow = TextOverflow.Ellipsis,
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(8.dp))
            .background(Palette.AlertBack)
            .padding(horizontal = 10.dp, vertical = 5.dp),
    )
}

@Composable
private fun tileTitle(tile: TileModel): String = stringResource(
    when (tile.kind) {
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
private fun Tile(tile: TileModel, modifier: Modifier) {
    val color = if (tile.hot) Palette.Amber else Palette.Accent
    Column(
        modifier
            .clip(RoundedCornerShape(12.dp))
            .background(Palette.Tile)
            .padding(horizontal = 12.dp, vertical = 10.dp),
        verticalArrangement = Arrangement.SpaceBetween,
    ) {
        val title = tileTitle(tile).uppercase() + if (tile.label.isNotEmpty()) " · ${tile.label}" else ""
        Text(title, color = Palette.Muted, fontSize = 11.sp, letterSpacing = 0.8.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
        if (tile.lines.isNotEmpty()) {
            Column(Modifier.weight(1f).padding(top = 4.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                tile.lines.forEach { Text(it, color = Palette.Ink, fontSize = 13.sp, maxLines = 1, overflow = TextOverflow.Ellipsis) }
            }
        } else {
            Text(tile.value, color = if (tile.hot) Palette.Amber else Palette.Ink, fontSize = 34.sp, fontWeight = FontWeight.SemiBold,
                maxLines = 1, overflow = TextOverflow.Ellipsis)
            Sparkline(tile.series, color, percent = tile.kind != TileKind.Network, modifier = Modifier.fillMaxWidth().weight(1f).padding(vertical = 4.dp))
        }
        Text(tile.detail, color = Palette.Muted, fontSize = 12.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

/** The last minute as a filled line; percentages use a fixed 0–100 scale. */
@Composable
private fun Sparkline(series: List<Double>, color: Color, percent: Boolean, modifier: Modifier) {
    Canvas(modifier.height(24.dp)) {
        if (series.size < 2) return@Canvas
        val top = if (percent) 100.0 else (series.maxOrNull() ?: 1.0).coerceAtLeast(1.0)
        val step = size.width / (series.size - 1)
        fun y(value: Double) = size.height - (value.coerceIn(0.0, top) / top * size.height).toFloat()
        val line = Path().apply {
            moveTo(0f, y(series[0]))
            series.forEachIndexed { i, v -> if (i > 0) lineTo(i * step, y(v)) }
        }
        val fill = Path().apply {
            addPath(line)
            lineTo(size.width, size.height)
            lineTo(0f, size.height)
            close()
        }
        drawPath(fill, Brush.verticalGradient(listOf(color.copy(alpha = 0.35f), color.copy(alpha = 0f))))
        drawPath(line, color, style = Stroke(width = 2.dp.toPx()))
        drawCircle(color, radius = 2.5.dp.toPx(), center = Offset(size.width, y(series.last())))
    }
}

/** The dashboard keeps the screen on and hides the system bars; both end when it leaves. */
@Composable
private fun KeepScreenOnAndImmersive() {
    val activity = LocalActivity.current ?: return
    DisposableEffect(activity) {
        val window = activity.window
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        val controller = WindowCompat.getInsetsController(window, window.decorView)
        controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        controller.hide(WindowInsetsCompat.Type.systemBars())
        onDispose {
            window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            controller.show(WindowInsetsCompat.Type.systemBars())
        }
    }
}
