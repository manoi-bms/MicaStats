package com.kil0bit.micastats.display.ui

import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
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
import androidx.compose.material3.Icon
import androidx.compose.material3.LocalTextStyle
import androidx.compose.material3.ProvideTextStyle
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.DrawScope
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.em
import androidx.compose.ui.text.style.LineHeightStyle
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.kil0bit.micastats.display.protocol.Proc
import kotlin.math.ceil
import kotlin.math.floor
import kotlin.math.min
import kotlin.math.sqrt

/** A reading's two gradient colours: bright at the top of a bar, deeper at its foot. */
data class Accent(val bright: Color, val deep: Color)

fun TileKind.accent(): Accent = when (this) {
    TileKind.Cpu -> Accent(Palette.Cpu, Palette.CpuDeep)
    TileKind.Gpu -> Accent(Palette.Gpu, Palette.GpuDeep)
    TileKind.Ram -> Accent(Palette.Memory, Palette.MemoryDeep)
    TileKind.Network -> Accent(Palette.Network, Palette.NetworkDeep)
    TileKind.Disk -> Accent(Palette.Disk, Palette.DiskDeep)
    TileKind.Battery -> Accent(Palette.Battery, Palette.BatteryDeep)
    TileKind.Processes -> Accent(Palette.Processes, Palette.RedDeep)
    TileKind.Sensors -> Accent(Palette.Sensors, Palette.Disk)
}

val RedAccent = Accent(Palette.Red, Palette.RedDeep)

/** A glass card with an iStat-style header: icon and small-caps title on the left, the reading on the right. */
@Composable
fun PanelCard(
    title: String,
    glyph: ImageVector,
    accent: Accent,
    value: AnnotatedString,
    hot: Boolean,
    modifier: Modifier = Modifier,
    onClick: (() -> Unit)? = null,
    valueSize: Float = 13f,
    content: @Composable ColumnScope.() -> Unit,
) {
    val shape = RoundedCornerShape(14.dp)
    val tint = if (hot) Palette.Amber else accent.bright
    Column(
        modifier
            .clip(shape)
            .background(Palette.Card)
            .border(1.dp, if (hot) Palette.Amber.copy(alpha = 0.7f) else Palette.CardLine, shape)
            .then(if (onClick != null) Modifier.clickable(onClick = onClick) else Modifier)
            .padding(horizontal = 10.dp, vertical = 8.dp),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Box(Modifier.size(20.dp).clip(CircleShape).background(tint.copy(alpha = 0.18f)), contentAlignment = Alignment.Center) {
                Icon(glyph, null, tint = tint, modifier = Modifier.size(12.dp))
            }
            Spacer(Modifier.width(6.dp))
            Text(title.uppercase(), color = Palette.Muted, fontSize = 10.sp, fontWeight = FontWeight.SemiBold, letterSpacing = 1.sp, maxLines = 1)
            Text(value, color = tint, fontSize = valueSize.sp, fontWeight = FontWeight.Bold, maxLines = 1, overflow = TextOverflow.Ellipsis,
                textAlign = androidx.compose.ui.text.style.TextAlign.End, modifier = Modifier.weight(1f).padding(start = 8.dp))
        }
        ProvideTextStyle(LocalTextStyle.current.copy(lineHeight = 1.3.em, lineHeightStyle = LineHeightStyle(LineHeightStyle.Alignment.Center, LineHeightStyle.Trim.Both))) { content() }
    }
}

/** A 270° glowing ring with the value inside and a small label under it. */
@Composable
fun GlowRing(percent: Double, accent: Accent, text: String, label: String, size: Dp, modifier: Modifier = Modifier) {
    val shown by animateFloatAsState((percent / 100.0).toFloat().coerceIn(0f, 1f), tween(700), label = "ring")
    Box(modifier.size(size), contentAlignment = Alignment.Center) {
        Canvas(Modifier.fillMaxSize()) {
            val stroke = size.toPx() * 0.085f
            val inset = stroke * 1.4f
            val arc = Size(this.size.width - inset * 2, this.size.height - inset * 2)
            val at = Offset(inset, inset)
            drawArc(Color.White.copy(alpha = 0.08f), 135f, 270f, false, at, arc, style = Stroke(stroke, cap = StrokeCap.Round))
            if (shown > 0.005f) {
                val brush = Brush.linearGradient(listOf(accent.deep, accent.bright), start = Offset(0f, this.size.height), end = Offset(this.size.width, 0f))
                // Soft halo under the arc, then the arc itself.
                drawArc(accent.bright.copy(alpha = 0.10f), 135f, 270f * shown, false, at, arc, style = Stroke(stroke * 2.6f, cap = StrokeCap.Round))
                drawArc(accent.bright.copy(alpha = 0.18f), 135f, 270f * shown, false, at, arc, style = Stroke(stroke * 1.7f, cap = StrokeCap.Round))
                drawArc(brush, 135f, 270f * shown, false, at, arc, style = Stroke(stroke, cap = StrokeCap.Round))
            }
        }
        Column(horizontalAlignment = Alignment.CenterHorizontally) {
            Text(text, color = Palette.Ink, fontSize = (size.value * 0.24f).sp, fontWeight = FontWeight.Bold, maxLines = 1)
            if (label.isNotEmpty()) {
                Text(label.uppercase(), color = Palette.Muted, fontSize = (size.value * 0.105f).coerceAtLeast(7f).sp, letterSpacing = 0.6.sp, maxLines = 1)
            }
        }
    }
}

/**
 * The last minute as gradient bars, newest on the right; partial history stays right-aligned.
 * [stacked] is drawn red on top of each bar (kernel time inside total CPU).
 */
@Composable
fun BarGraph(values: List<Double>, accent: Accent, modifier: Modifier, max: Double = 100.0, stacked: List<Double> = emptyList(), bars: Int = 60) {
    Canvas(modifier) {
        drawGrid()
        val count = bars.coerceAtLeast(2)
        val shown = bucket(values, count)
        val top = bucket(stacked, count)
        val gap = 1.dp.toPx()
        val width = ((size.width - gap * (count - 1)) / count).coerceAtLeast(1f)
        val offset = count - shown.size
        shown.forEachIndexed { i, v ->
            val x = (offset + i) * (width + gap)
            val h = (v.coerceIn(0.0, max) / max * size.height).toFloat().coerceAtLeast(1.dp.toPx())
            drawRect(Brush.verticalGradient(listOf(accent.bright, accent.deep), startY = size.height - h, endY = size.height + h),
                Offset(x, size.height - h), Size(width, h))
            val red = top.getOrNull(i - (shown.size - top.size)) ?: return@forEachIndexed
            val rh = (red.coerceIn(0.0, v) / max * size.height).toFloat()
            if (rh > 0f) drawRect(Palette.Red, Offset(x, size.height - h), Size(width, rh))
        }
    }
}

/** Upload above the line in red, download below it in the reading's colour, on one shared scale. */
@Composable
fun MirrorGraph(up: List<Double>, down: List<Double>, accent: Accent, modifier: Modifier, bars: Int = 60) {
    Canvas(modifier) {
        val count = bars.coerceAtLeast(2)
        val u = bucket(up, count)
        val d = bucket(down, count)
        val peak = ((u + d).maxOrNull() ?: 0.0).coerceAtLeast(64.0 * 1024)
        val mid = size.height / 2
        val gap = 1.dp.toPx()
        val width = ((size.width - gap * (count - 1)) / count).coerceAtLeast(1f)
        drawLine(Color.White.copy(alpha = 0.10f), Offset(0f, mid), Offset(size.width, mid), 1.dp.toPx())
        // Square-root scale: a quiet second still shows next to a download burst.
        fun height(v: Double) = (sqrt(v.coerceAtLeast(0.0) / peak) * (mid - 1.dp.toPx())).toFloat()
        val upFill = Brush.verticalGradient(listOf(Palette.Red, Palette.RedDeep.copy(alpha = 0.6f)), startY = 0f, endY = mid)
        val downFill = Brush.verticalGradient(listOf(accent.deep.copy(alpha = 0.6f), accent.bright), startY = mid, endY = size.height)
        u.forEachIndexed { i, v ->
            val h = height(v)
            if (h > 0.5f) drawRect(upFill, Offset((count - u.size + i) * (width + gap), mid - h), Size(width, h))
        }
        d.forEachIndexed { i, v ->
            val h = height(v)
            if (h > 0.5f) drawRect(downFill, Offset((count - d.size + i) * (width + gap), mid), Size(width, h))
        }
    }
}

/** One small ring per logical core, filling the width; a busy core warms towards red. */
@Composable
fun CoreRings(cores: List<Double>, accent: Accent, modifier: Modifier = Modifier) {
    if (cores.isEmpty()) return
    BoxWithConstraints(modifier.fillMaxWidth()) {
        val gap = 4.dp
        val target = 16.dp
        val perRow = floor((maxWidth + gap) / (target + gap)).toInt().coerceAtLeast(ceil(cores.size / 2.0).toInt()).coerceAtLeast(1)
        val cell = min(((maxWidth - gap * (perRow - 1)) / perRow).value, 20f).dp
        val rows = ceil(cores.size / perRow.toDouble()).toInt()
        Canvas(Modifier.fillMaxWidth().height(cell * rows + gap * (rows - 1))) {
            val c = cell.toPx()
            val g = gap.toPx()
            val stroke = c * 0.16f
            cores.forEachIndexed { i, load ->
                val x = (i % perRow) * (c + g)
                val y = (i / perRow) * (c + g)
                val at = Offset(x + stroke / 2, y + stroke / 2)
                val arc = Size(c - stroke, c - stroke)
                drawArc(Color.White.copy(alpha = 0.08f), 0f, 360f, false, at, arc, style = Stroke(stroke))
                val p = (load / 100.0).toFloat().coerceIn(0f, 1f)
                val color = if (p > 0.8f) lerp(accent.bright, Palette.Red, (p - 0.8f) / 0.2f) else accent.bright
                if (p > 0.01f) drawArc(color, -90f, 360f * p, false, at, arc, style = Stroke(stroke, cap = StrokeCap.Round))
            }
        }
    }
}

/** A coloured dot, a name and a value: the legend line under an iStat graph. */
@Composable
fun LegendItem(color: Color, name: String, value: String) {
    Row(verticalAlignment = Alignment.CenterVertically) {
        Box(Modifier.size(7.dp).clip(CircleShape).background(color))
        Spacer(Modifier.width(5.dp))
        Text(name, color = Palette.Muted, fontSize = 11.sp)
        Spacer(Modifier.width(4.dp))
        Text(value, color = Palette.Ink, fontSize = 11.sp, fontWeight = FontWeight.SemiBold)
    }
}

/** A name on the left and its value on the right, in one quiet line. */
@Composable
fun StatLine(name: String, value: String, modifier: Modifier = Modifier) {
    Row(modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
        Text(name, color = Palette.Muted, fontSize = 10.5.sp, maxLines = 1, softWrap = false)
        Spacer(Modifier.weight(1f).width(6.dp))
        Text(value, color = Palette.Ink, fontSize = 11.sp, fontWeight = FontWeight.Medium, maxLines = 1, softWrap = false)
    }
}

/** Top processes: name, memory, and CPU share in the accent colour. */
@Composable
fun ProcessList(processes: List<Proc>, accent: Accent, modifier: Modifier = Modifier) {
    Column(modifier, verticalArrangement = Arrangement.spacedBy(2.dp)) {
        processes.forEach { p ->
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(p.name, color = Palette.Ink.copy(alpha = 0.85f), fontSize = 11.sp, maxLines = 1, overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f))
                Text(DashboardModel.memory(p.ramMb), color = Palette.Faint, fontSize = 10.sp, maxLines = 1, modifier = Modifier.padding(horizontal = 8.dp))
                Text("%.1f%%".format(java.util.Locale.US, p.cpu), color = accent.bright, fontSize = 11.sp, fontWeight = FontWeight.SemiBold,
                    fontFamily = FontFamily.Default, maxLines = 1, modifier = Modifier.width(44.dp), textAlign = androidx.compose.ui.text.style.TextAlign.End)
            }
        }
    }
}

/** A battery-shaped bar filled with the battery's gradient. */
@Composable
fun BatteryBar(percent: Int, modifier: Modifier = Modifier) {
    val shown by animateFloatAsState((percent / 100f).coerceIn(0f, 1f), tween(700), label = "battery")
    Canvas(modifier.height(16.dp)) {
        val nub = 3.dp.toPx()
        val body = Size(size.width - nub - 1.dp.toPx(), size.height)
        val r = CornerRadius(4.dp.toPx())
        drawRoundRect(Palette.Faint, size = body, cornerRadius = r, style = Stroke(1.5.dp.toPx()))
        drawRoundRect(Palette.Faint, Offset(body.width + 1.dp.toPx(), size.height * 0.3f), Size(nub, size.height * 0.4f), CornerRadius(1.dp.toPx()))
        val pad = 3.dp.toPx()
        val fillWidth = (body.width - pad * 2) * shown
        val color = if (percent <= 20) Accent(Palette.Red, Palette.RedDeep) else TileKind.Battery.accent()
        if (fillWidth > 0f) {
            drawRoundRect(Brush.horizontalGradient(listOf(color.deep, color.bright)), Offset(pad, pad), Size(fillWidth, size.height - pad * 2), CornerRadius(2.dp.toPx()))
        }
    }
}

private fun DrawScope.drawGrid() {
    val line = Color.White.copy(alpha = 0.06f)
    drawLine(line, Offset(0f, size.height / 2), Offset(size.width, size.height / 2), 1.dp.toPx())
    drawLine(Color.White.copy(alpha = 0.10f), Offset(0f, size.height), Offset(size.width, size.height), 1.dp.toPx())
}

/** At most [count] values, each the peak of its slice, so a long window keeps its spikes. */
internal fun bucket(values: List<Double>, count: Int): List<Double> {
    if (values.size <= count) return values
    val per = values.size.toDouble() / count
    return List(count) { i ->
        val from = (i * per).toInt()
        val to = ((i + 1) * per).toInt().coerceAtMost(values.size).coerceAtLeast(from + 1)
        values.subList(from, to).max()
    }
}
