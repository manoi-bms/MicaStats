package com.kil0bit.micastats.display.ui

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color

/** MicaStats colors: the desktop app's dark palette, with one accent per kind of reading. */
object Palette {
    val Background = Color(0xFF0B0D12)
    val BackgroundTop = Color(0xFF121722)
    val Tile = Color(0xFF151922)
    val TileHigh = Color(0xFF1B2030)
    val Outline = Color(0x14FFFFFF)
    val Accent = Color(0xFF3FD2E4)
    val Amber = Color(0xFFE8A53C)
    val AmberBack = Color(0x26E8A53C)
    val Ink = Color(0xFFEEF1F7)
    val Muted = Color(0xFF8E95A8)
    val Faint = Color(0xFF5B6275)

    val Cpu = Color(0xFF3FD2E4)
    val Gpu = Color(0xFFA78BFA)
    val Memory = Color(0xFF34D399)
    val Network = Color(0xFF60A5FA)
    val Disk = Color(0xFFFB923C)
    val Battery = Color(0xFFA3E635)
    val Processes = Color(0xFFF472B6)
    val Sensors = Color(0xFFFBBF24)

    /** The second stop of each reading's gradient, for rings and bars. */
    val CpuDeep = Color(0xFF6366F1)
    val GpuDeep = Color(0xFF7C3AED)
    val MemoryDeep = Color(0xFF059669)
    val NetworkDeep = Color(0xFF2563EB)
    val DiskDeep = Color(0xFFF43F5E)
    val BatteryDeep = Color(0xFF22C55E)
    /** Kernel time and upload, as iStat Menus draws them. */
    val Red = Color(0xFFF0524F)
    val RedDeep = Color(0xFFE11D48)

    /** A raised card: solid under its shadow, lit from above, with a bright top edge and a dark lower one. */
    val CardBase = Color(0xFF151A29)
    val CardFace = Brush.verticalGradient(listOf(Color(0xFF20263B), Color(0xFF141927)))
    val Bevel = Brush.verticalGradient(listOf(Color(0x38FFFFFF), Color(0x0FFFFFFF), Color(0x05FFFFFF), Color(0x4D000000)))

    val Screen = Brush.radialGradient(listOf(Color(0xFF1D2340), Color(0xFF0B0D14)), center = Offset.Zero, radius = 1800f)
    val Brand = Brush.linearGradient(listOf(Color(0xFF3FD2E4), Color(0xFF6366F1)))
}

@Composable
fun DisplayTheme(content: @Composable () -> Unit) {
    MaterialTheme(
        colorScheme = darkColorScheme(
            primary = Palette.Accent,
            onPrimary = Palette.Background,
            background = Palette.Background,
            onBackground = Palette.Ink,
            surface = Palette.Tile,
            onSurface = Palette.Ink,
            surfaceVariant = Palette.TileHigh,
            onSurfaceVariant = Palette.Muted,
            outline = Palette.Outline,
            error = Palette.Amber,
        ),
        content = content,
    )
}
