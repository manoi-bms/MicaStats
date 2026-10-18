package com.kil0bit.micastats.display.ui

import android.content.res.Configuration
import android.view.WindowManager
import androidx.activity.compose.LocalActivity
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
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
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.text.withStyle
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
    onOpen: (TileKind) -> Unit = {},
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
            .background(Palette.Screen)
            .padding(horizontal = 14.dp, vertical = 10.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        Header(pcName, via, stale, onChoosePc, onForget)
        val hotTitle = tiles.firstOrNull { it.hot }?.let { tileTitle(it.kind) }
        if (alert != null || hotTitle != null) {
            AlertBar(alert?.let { "${it.label} — ${it.detail}" } ?: stringResource(R.string.over_threshold, hotTitle!!))
        }
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            tiles.chunked(columns).forEach { row ->
                Row(Modifier.weight(1f), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    row.forEach { tile -> Tile(tile, Modifier.weight(1f).fillMaxHeight()) { onOpen(tile.kind) } }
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
        Box(
            Modifier
                .size(34.dp)
                .clip(RoundedCornerShape(10.dp))
                .background(Palette.Brand),
            contentAlignment = Alignment.Center,
        ) {
            Icon(Glyphs.Computer, null, tint = Color.White, modifier = Modifier.size(18.dp))
        }
        Spacer(Modifier.width(10.dp))
        Column(Modifier.weight(1f)) {
            Text(pcName, color = Palette.Ink, fontSize = 17.sp, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis)
            Text("MicaStats", color = Palette.Faint, fontSize = 11.sp, letterSpacing = 0.6.sp)
        }
        ConnectionPill(via, stale)
        Spacer(Modifier.width(12.dp))
        Text(DateFormat.getTimeInstance(DateFormat.SHORT).format(now), color = Palette.Ink, fontSize = 22.sp, fontWeight = FontWeight.Medium)
        Box {
            IconButton(onClick = { menu = true }) { Icon(Glyphs.More, stringResource(R.string.menu), tint = Palette.Muted) }
            DropdownMenu(expanded = menu, onDismissRequest = { menu = false }) {
                DropdownMenuItem(text = { Text(stringResource(R.string.choose_pc)) }, onClick = { menu = false; onChoosePc() })
                DropdownMenuItem(text = { Text(stringResource(R.string.forget_pc)) }, onClick = { menu = false; onForget() })
            }
        }
    }
}

/** Wi-Fi or USB, with a softly pulsing dot while data is live, grey while reconnecting. */
@Composable
private fun ConnectionPill(via: Via, stale: Boolean) {
    val pulse by rememberInfiniteTransition(label = "live").animateFloat(
        initialValue = 0.35f, targetValue = 1f,
        animationSpec = infiniteRepeatable(tween(1200), RepeatMode.Reverse), label = "pulse",
    )
    Row(
        Modifier
            .clip(RoundedCornerShape(50))
            .background(Palette.TileHigh)
            .border(1.dp, Palette.Outline, RoundedCornerShape(50))
            .padding(horizontal = 10.dp, vertical = 5.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(
            Modifier
                .size(8.dp)
                .alpha(if (stale) 1f else pulse)
                .clip(CircleShape)
                .background(if (stale) Palette.Faint else Palette.Memory),
        )
        Spacer(Modifier.width(7.dp))
        Icon(if (via == Via.Usb) Glyphs.Usb else Glyphs.Wifi, null, tint = Palette.Muted, modifier = Modifier.size(14.dp))
        Spacer(Modifier.width(5.dp))
        Text(
            if (stale) stringResource(R.string.reconnecting) else stringResource(if (via == Via.Usb) R.string.via_usb else R.string.via_wifi),
            color = Palette.Muted, fontSize = 12.sp,
        )
    }
}

@Composable
private fun AlertBar(text: String) {
    Row(
        Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(12.dp))
            .background(Palette.AmberBack)
            .border(1.dp, Palette.Amber.copy(alpha = 0.35f), RoundedCornerShape(12.dp))
            .padding(horizontal = 12.dp, vertical = 7.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Icon(Glyphs.Warning, null, tint = Palette.Amber, modifier = Modifier.size(16.dp))
        Spacer(Modifier.width(8.dp))
        Text(text, color = Palette.Amber, fontSize = 13.sp, fontWeight = FontWeight.Medium, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

@Composable
private fun tileTitle(kind: TileKind): String = stringResource(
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

private fun TileKind.look(): Pair<Color, ImageVector> = when (this) {
    TileKind.Cpu -> Palette.Cpu to Glyphs.Cpu
    TileKind.Gpu -> Palette.Gpu to Glyphs.Gpu
    TileKind.Ram -> Palette.Memory to Glyphs.Memory
    TileKind.Network -> Palette.Network to Glyphs.Network
    TileKind.Disk -> Palette.Disk to Glyphs.Disk
    TileKind.Battery -> Palette.Battery to Glyphs.Battery
    TileKind.Processes -> Palette.Processes to Glyphs.Processes
    TileKind.Sensors -> Palette.Sensors to Glyphs.Sensors
}

@Composable
private fun Tile(tile: TileModel, modifier: Modifier, onOpen: () -> Unit) {
    val (base, glyph) = tile.kind.look()
    val color = if (tile.hot) Palette.Amber else base
    val shape = RoundedCornerShape(18.dp)
    BoxWithConstraints(
        modifier
            .clip(shape)
            .background(Brush.verticalGradient(listOf(Palette.TileHigh, Palette.Tile)))
            .border(1.dp, if (tile.hot) Palette.Amber.copy(alpha = 0.6f) else Palette.Outline, shape)
            .clickable(onClick = onOpen),
    ) {
        val big = (maxHeight.value * 0.25f).coerceIn(28f, 76f)
        Column(Modifier.fillMaxSize()) {
            Column(Modifier.fillMaxWidth().padding(start = 14.dp, end = 14.dp, top = 14.dp, bottom = 6.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Box(
                        Modifier
                            .size(26.dp)
                            .clip(CircleShape)
                            .background(color.copy(alpha = 0.16f)),
                        contentAlignment = Alignment.Center,
                    ) {
                        Icon(glyph, null, tint = color, modifier = Modifier.size(15.dp))
                    }
                    Spacer(Modifier.width(8.dp))
                    Text(tileTitle(tile.kind).uppercase(), color = Palette.Muted, fontSize = 11.sp, fontWeight = FontWeight.SemiBold,
                        letterSpacing = 1.sp, maxLines = 1)
                    Spacer(Modifier.weight(1f))
                    if (tile.hot) {
                        Text(
                            stringResource(R.string.hot), color = Palette.Background, fontSize = 10.sp, fontWeight = FontWeight.Bold,
                            modifier = Modifier.clip(RoundedCornerShape(50)).background(Palette.Amber).padding(horizontal = 7.dp, vertical = 2.dp),
                        )
                    } else if (tile.label.isNotEmpty()) {
                        Text(tile.label, color = Palette.Faint, fontSize = 11.sp, maxLines = 1, overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.padding(start = 8.dp))
                    }
                }
                if (tile.lines.isNotEmpty()) {
                    Column(Modifier.padding(top = 10.dp), verticalArrangement = Arrangement.spacedBy(5.dp)) {
                        tile.lines.forEach { line ->
                            Text(line, color = Palette.Ink, fontSize = 13.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        }
                    }
                } else {
                    Row(verticalAlignment = Alignment.Bottom, modifier = Modifier.padding(top = 4.dp)) {
                        BigValue(tile.value, big, if (tile.hot) Palette.Amber else Palette.Ink)
                        Spacer(Modifier.weight(1f))
                        tile.percent?.let { Gauge(it, color, Modifier.width(64.dp).padding(bottom = (big * 0.3f).dp)) }
                    }
                    DetailLine(tile)
                }
            }
            if (tile.lines.isEmpty()) {
                // The last minute along the bottom edge, below the numbers so lines never cross text.
                Sparkline(tile.series, color, percent = tile.kind != TileKind.Network,
                    modifier = Modifier.fillMaxWidth().weight(1f).padding(top = 2.dp))
            }
        }
    }
}

/** "42%" as a large 42 with a smaller %, "↓ 12.4 MB/s" as a large 12.4 with a smaller unit. */
@Composable
private fun BigValue(value: String, size: Float, color: Color) {
    val match = Regex("""^([↓↑]\s)?([\d.,—]+)(.*)$""").find(value)
    val text = buildAnnotatedString {
        if (match == null) {
            append(value)
        } else {
            val (arrow, number, unit) = match.destructured
            if (arrow.isNotEmpty()) withStyle(SpanStyle(fontSize = (size * 0.55f).sp, color = Palette.Muted)) { append(arrow) }
            append(number)
            withStyle(SpanStyle(fontSize = (size * 0.5f).sp, fontWeight = FontWeight.Medium, color = Palette.Muted)) { append(unit) }
        }
    }
    Text(text, color = color, fontSize = size.sp, fontWeight = FontWeight.SemiBold, maxLines = 1, letterSpacing = (-0.5).sp)
}

@Composable
private fun Gauge(percent: Double, color: Color, modifier: Modifier) {
    val shown by animateFloatAsState((percent / 100.0).toFloat().coerceIn(0f, 1f), tween(600), label = "gauge")
    Canvas(modifier.height(4.dp)) {
        val radius = CornerRadius(size.height / 2, size.height / 2)
        drawRoundRect(Palette.Outline, cornerRadius = radius)
        drawRoundRect(color, size = size.copy(width = size.width * shown), cornerRadius = radius)
    }
}

@Composable
private fun DetailLine(tile: TileModel) {
    Row(verticalAlignment = Alignment.CenterVertically) {
        if (tile.battery == BatteryNote.Charging) {
            Icon(Glyphs.Bolt, null, tint = Palette.Battery, modifier = Modifier.size(14.dp))
            Spacer(Modifier.width(4.dp))
        }
        val note = when (tile.battery) {
            BatteryNote.Charging -> stringResource(R.string.battery_charging)
            BatteryNote.Full -> stringResource(R.string.battery_full)
            BatteryNote.OnBattery -> stringResource(R.string.battery_on_battery)
            BatteryNote.None -> ""
        }
        Text(listOf(note, tile.detail).filter { it.isNotEmpty() }.joinToString(" · "),
            color = Palette.Muted, fontSize = 12.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

/** The last minute as a smooth line over a soft fill; percentages use a fixed 0–100 scale. */
@Composable
private fun Sparkline(series: List<Double>, color: Color, percent: Boolean, modifier: Modifier) {
    Canvas(modifier) {
        if (series.size < 2 || size.height <= 0f) return@Canvas
        val top = if (percent) 100.0 else (series.maxOrNull() ?: 1.0).coerceAtLeast(1.0)
        val step = size.width / (series.size - 1)
        fun point(i: Int) = Offset(i * step, size.height - (series[i].coerceIn(0.0, top) / top * size.height).toFloat())
        val line = Path().apply {
            moveTo(point(0).x, point(0).y)
            for (i in 1 until series.size) {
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
        drawPath(fill, Brush.verticalGradient(listOf(color.copy(alpha = 0.28f), color.copy(alpha = 0f))))
        drawPath(line, color, style = Stroke(width = 2.dp.toPx(), cap = StrokeCap.Round))
        val last = point(series.lastIndex)
        drawCircle(color.copy(alpha = 0.25f), radius = 6.dp.toPx(), center = last)
        drawCircle(color, radius = 3.dp.toPx(), center = last)
    }
}

/** The dashboard keeps the screen on and hides the system bars; both end when it leaves. */
@Composable
internal fun KeepScreenOnAndImmersive() {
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
