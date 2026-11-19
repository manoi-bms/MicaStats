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
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.RoundRect
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.DrawScope
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.drawscope.drawIntoCanvas
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.graphics.nativeCanvas
import androidx.compose.ui.graphics.toArgb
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
import kotlin.math.cos
import kotlin.math.floor
import kotlin.math.min
import kotlin.math.sin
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

internal fun String.isAscii(): Boolean = all { it.code < 128 }

internal fun String.sectionHeading(): String = if (isAscii()) uppercase() else this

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
    val shape = RoundedCornerShape(16.dp)
    val tint = if (hot) Palette.Amber else accent.bright
    val asciiTitle = title.isAscii()
    Column(
        modifier
            .raised(16.dp, if (hot) Palette.Amber else accent.deep)
            .clip(shape)
            .background(Palette.CardFace)
            .drawWithCache {
                val sheen = Brush.radialGradient(listOf(tint.copy(alpha = 0.06f), Color.Transparent), Offset.Zero, size.maxDimension * 0.6f)
                onDrawBehind { drawRect(sheen) }
            }
            .then(if (hot) Modifier.border(1.dp, Palette.Amber.copy(alpha = 0.7f), shape) else Modifier.border(1.dp, Palette.Bevel, shape))
            .then(if (onClick != null) Modifier.clickable(onClick = onClick) else Modifier)
            .padding(horizontal = 11.dp, vertical = 9.dp),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Orb(if (hot) Accent(Palette.Amber, lerp(Palette.Amber, Color.Black, 0.4f)) else accent, Modifier.size(18.dp)) {
                Icon(glyph, null, tint = Color.White, modifier = Modifier.size(11.dp))
            }
            Spacer(Modifier.width(7.dp))
            Text(
                title.sectionHeading(),
                color = Palette.Muted,
                fontSize = if (asciiTitle) 9.5.sp else 11.sp,
                fontWeight = FontWeight.Medium,
                letterSpacing = if (asciiTitle) 1.6.sp else 0.sp,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
            Text(value, color = tint, fontSize = valueSize.sp, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis,
                textAlign = androidx.compose.ui.text.style.TextAlign.End, modifier = Modifier.weight(1f).padding(start = 8.dp))
        }
        ProvideTextStyle(LocalTextStyle.current.copy(lineHeight = 1.3.em, lineHeightStyle = LineHeightStyle(LineHeightStyle.Alignment.Center, LineHeightStyle.Trim.Both))) { content() }
    }
}

/** A soft shadow under a card and a faint glow of its colour around it, so it sits above the screen. */
internal fun Modifier.raised(corner: Dp, glow: Color): Modifier = drawWithCache {
    val r = corner.toPx()
    val glowPaint = android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG).apply {
        color = Palette.CardBase.toArgb()
        setShadowLayer(16.dp.toPx(), 0f, 0f, glow.copy(alpha = 0.12f).toArgb())
    }
    val shadowPaint = android.graphics.Paint(android.graphics.Paint.ANTI_ALIAS_FLAG).apply {
        color = Palette.CardBase.toArgb()
        setShadowLayer(14.dp.toPx(), 0f, 6.dp.toPx(), Color.Black.copy(alpha = 0.5f).toArgb())
    }
    onDrawBehind {
        drawIntoCanvas { canvas ->
            canvas.nativeCanvas.drawRoundRect(0f, 0f, size.width, size.height, r, r, glowPaint)
            canvas.nativeCanvas.drawRoundRect(0f, 0f, size.width, size.height, r, r, shadowPaint)
        }
    }
}

/** A glossy sphere in the reading's colour, lit from the upper left, holding a small icon. */
@Composable
internal fun Orb(accent: Accent, modifier: Modifier, content: @Composable () -> Unit) {
    Box(
        modifier.drawWithCache {
            val light = Offset(size.width * 0.32f, size.height * 0.28f)
            val sphere = Brush.radialGradient(
                listOf(lerp(accent.bright, Color.White, 0.45f), accent.bright, lerp(accent.deep, Color.Black, 0.35f)),
                light, size.minDimension * 0.85f,
            )
            val specRadius = size.minDimension * 0.25f
            val spec = Brush.radialGradient(listOf(Color.White.copy(alpha = 0.35f), Color.Transparent), light, specRadius)
            onDrawBehind {
                drawCircle(sphere)
                drawCircle(spec, specRadius, light)
            }
        },
        contentAlignment = Alignment.Center,
    ) { content() }
}

/** A slim 270° ring: a glossy arc in a dark track with a bright bead at the tip, the value inside and a small label under it. */
@Composable
fun GlowRing(percent: Double, accent: Accent, text: String, label: String, size: Dp, modifier: Modifier = Modifier) {
    val shown by animateFloatAsState((percent / 100.0).toFloat().coerceIn(0f, 1f), tween(700), label = "ring")
    Box(modifier.size(size), contentAlignment = Alignment.Center) {
        Canvas(Modifier.fillMaxSize()) {
            val stroke = size.toPx() * 0.062f
            val inset = stroke * 1.8f
            val arc = Size(this.size.width - inset * 2, this.size.height - inset * 2)
            val at = Offset(inset, inset)
            // A faint dial face lit from above, then the track.
            drawCircle(Brush.radialGradient(listOf(Color.White.copy(alpha = 0.05f), Color.Transparent), Offset(center.x, center.y - arc.height * 0.25f), arc.width * 0.55f),
                arc.width / 2 - stroke)
            drawArc(Color.Black.copy(alpha = 0.32f), 135f, 270f, false, at, arc, style = Stroke(stroke * 1.15f, cap = StrokeCap.Round))
            if (shown > 0.005f) {
                val sweep = 270f * shown
                val brush = Brush.linearGradient(listOf(accent.deep, accent.bright), start = Offset(0f, this.size.height), end = Offset(this.size.width, 0f))
                // Soft halo, the arc, and a fine shine along its upper edge.
                drawArc(accent.bright.copy(alpha = 0.10f), 135f, sweep, false, at, arc, style = Stroke(stroke * 2.4f, cap = StrokeCap.Round))
                drawArc(brush, 135f, sweep, false, at, arc, style = Stroke(stroke, cap = StrokeCap.Round))
                val lift = stroke * 0.2f
                drawArc(Color.White.copy(alpha = 0.35f), 135f, sweep, false, at - Offset(lift, lift), arc, style = Stroke(stroke * 0.22f, cap = StrokeCap.Round))
                val angle = Math.toRadians((135f + sweep).toDouble())
                val tip = Offset(center.x + arc.width / 2 * cos(angle).toFloat(), center.y + arc.height / 2 * sin(angle).toFloat())
                val bead = stroke * 0.85f
                drawCircle(accent.bright.copy(alpha = 0.35f), bead * 1.9f, tip)
                drawCircle(Brush.radialGradient(listOf(Color.White, lerp(accent.bright, Color.White, 0.3f)), tip - Offset(bead * 0.3f, bead * 0.3f), bead * 1.2f), bead, tip)
            }
        }
        Column(horizontalAlignment = Alignment.CenterHorizontally) {
            Text(text, color = Palette.Ink, fontSize = (size.value * 0.23f).sp, fontWeight = FontWeight.SemiBold, maxLines = 1)
            if (label.isNotEmpty()) {
                val asciiLabel = label.isAscii()
                Text(
                    label.sectionHeading(),
                    color = Palette.Muted,
                    fontSize = (size.value * (if (asciiLabel) 0.1f else 0.115f)).coerceAtLeast(7.5f).sp,
                    letterSpacing = if (asciiLabel) 0.9.sp else 0.sp,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }
        }
    }
}

/** Where a graph's columns go: each slot holds one slim column centred in it. */
private class Columns(width: Float, count: Int) {
    val slot = width / count
    val face = slot * 0.6f
    fun x(i: Int) = i * slot + (slot - face) / 2
}

/**
 * One slim glossy column, rounded at its free end, with a shine down its left side like a polished
 * rod. [up] false hangs it below a line, rounded at the bottom.
 */
private fun DrawScope.column(rod: Path, x: Float, top: Float, bottom: Float, c: Columns, fill: Brush, up: Boolean = true) {
    val h = bottom - top
    if (h <= 0f) return
    val r = CornerRadius(min(c.face / 2, h))
    val end = if (up) r else CornerRadius.Zero
    val foot = if (up) CornerRadius.Zero else r
    rod.reset()
    rod.addRoundRect(RoundRect(x, top, x + c.face, bottom, end, end, foot, foot))
    drawPath(rod, fill)
    drawPath(rod, Brush.horizontalGradient(listOf(Color.White.copy(alpha = 0.30f), Color.Transparent, Color.Black.copy(alpha = 0.15f)), startX = x, endX = x + c.face))
}

/**
 * The last minute as slim glossy columns, newest on the right; partial history stays right-aligned.
 * [stacked] is drawn red on top of each column (kernel time inside total CPU).
 */
@Composable
fun BarGraph(values: List<Double>, accent: Accent, modifier: Modifier, max: Double = 100.0, stacked: List<Double> = emptyList(), bars: Int = 60) {
    val rod = androidx.compose.runtime.remember { Path() }
    Canvas(modifier) {
        drawGrid()
        val count = bars.coerceAtLeast(2)
        val shown = bucket(values, count)
        val top = bucket(stacked, count)
        val c = Columns(size.width, count)
        val room = size.height
        val floor = size.height
        val offset = count - shown.size
        shown.forEachIndexed { i, v ->
            val x = c.x(offset + i)
            val h = (v.coerceIn(0.0, max) / max * room).toFloat().coerceAtLeast(1.5.dp.toPx())
            column(rod, x, floor - h, floor, c, Brush.verticalGradient(listOf(accent.bright, accent.deep), startY = floor - h, endY = floor + h))
            val red = top.getOrNull(i - (shown.size - top.size)) ?: return@forEachIndexed
            val rh = (red.coerceIn(0.0, v) / max * room).toFloat()
            if (rh > 0f) column(rod, x, floor - h, floor - h + rh, c, Brush.verticalGradient(listOf(Palette.Red, Palette.RedDeep), startY = floor - h, endY = floor - h + rh))
        }
    }
}

/** Upload above the line in red, download below it in the reading's colour, on one shared scale. */
@Composable
fun MirrorGraph(up: List<Double>, down: List<Double>, accent: Accent, modifier: Modifier, bars: Int = 60) {
    val rod = androidx.compose.runtime.remember { Path() }
    Canvas(modifier) {
        val count = bars.coerceAtLeast(2)
        val u = bucket(up, count)
        val d = bucket(down, count)
        val peak = ((u + d).maxOrNull() ?: 0.0).coerceAtLeast(64.0 * 1024)
        val mid = size.height / 2
        val c = Columns(size.width, count)
        drawLine(Color.White.copy(alpha = 0.10f), Offset(0f, mid), Offset(size.width, mid), 1.dp.toPx())
        // Square-root scale: a quiet second still shows next to a download burst.
        fun height(v: Double) = (sqrt(v.coerceAtLeast(0.0) / peak) * (mid - 1.dp.toPx())).toFloat()
        val upFill = Brush.verticalGradient(listOf(Palette.Red, Palette.RedDeep.copy(alpha = 0.7f)), startY = 0f, endY = mid)
        val downFill = Brush.verticalGradient(listOf(accent.deep.copy(alpha = 0.7f), accent.bright), startY = mid, endY = size.height)
        u.forEachIndexed { i, v ->
            val h = height(v)
            if (h > 0.5f) column(rod, c.x(count - u.size + i), mid - h, mid, c, upFill)
        }
        d.forEachIndexed { i, v ->
            val h = height(v)
            if (h > 0.5f) column(rod, c.x(count - d.size + i), mid, mid + h, c, downFill, up = false)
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
            val stroke = c * 0.12f
            cores.forEachIndexed { i, load ->
                val x = (i % perRow) * (c + g)
                val y = (i / perRow) * (c + g)
                val at = Offset(x + stroke, y + stroke)
                val arc = Size(c - stroke * 2, c - stroke * 2)
                // A dark track, then a glossy arc with a fine shine along its upper left.
                drawArc(Color.Black.copy(alpha = 0.35f), 0f, 360f, false, at, arc, style = Stroke(stroke * 1.1f))
                val p = (load / 100.0).toFloat().coerceIn(0f, 1f)
                // Busy cores go amber, then red; blending straight from cyan to red would pass through grey.
                val color = if (p > 0.8f) lerp(Palette.Amber, Palette.Red, (p - 0.8f) / 0.2f) else accent.bright
                if (p > 0.01f) {
                    drawArc(color, -90f, 360f * p, false, at, arc, style = Stroke(stroke, cap = StrokeCap.Round))
                    drawArc(Color.White.copy(alpha = 0.3f), -90f, 360f * p, false, at - Offset(stroke * 0.18f, stroke * 0.18f), arc,
                        style = Stroke(stroke * 0.25f, cap = StrokeCap.Round))
                }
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
        Text(name, color = Palette.Muted, fontSize = 10.5.sp, maxLines = 1, overflow = TextOverflow.Ellipsis,
            modifier = Modifier.weight(1f).padding(end = 6.dp))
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

/** The battery as a slim glossy capsule in a dark track, glowing softly in its colour. */
@Composable
fun BatteryBar(percent: Int, modifier: Modifier = Modifier) {
    val shown by animateFloatAsState((percent / 100f).coerceIn(0f, 1f), tween(700), label = "battery")
    Canvas(modifier.height(12.dp)) {
        val track = 7.dp.toPx()
        val top = (size.height - track) / 2
        val r = CornerRadius(track / 2)
        drawRoundRect(Color.Black.copy(alpha = 0.35f), Offset(0f, top), Size(size.width, track), r)
        val fillWidth = size.width * shown
        val color = if (percent <= 20) Accent(Palette.Red, Palette.RedDeep) else TileKind.Battery.accent()
        if (fillWidth > 0f) {
            val inner = Size(fillWidth.coerceAtLeast(track), track)
            drawRoundRect(color.bright.copy(alpha = 0.18f), Offset(-2.dp.toPx(), top - 2.dp.toPx()), Size(inner.width + 4.dp.toPx(), track + 4.dp.toPx()), CornerRadius(track))
            drawRoundRect(Brush.horizontalGradient(listOf(color.deep, color.bright)), Offset(0f, top), inner, r)
            // Shine across the upper half, like a glass rod.
            drawRoundRect(Brush.verticalGradient(listOf(Color.White.copy(alpha = 0.45f), Color.Transparent), startY = top, endY = top + track * 0.6f),
                Offset(0f, top), inner, r)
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
