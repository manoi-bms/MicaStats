package com.kil0bit.micastats.display.ui

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color

/** MicaStats colors: the same dark palette as the desktop app. */
object Palette {
    val Background = Color(0xFF0F1115)
    val Tile = Color(0xFF1A1D24)
    val Accent = Color(0xFF3FD2E4)
    val Amber = Color(0xFFE8A53C)
    val AlertBack = Color(0xFF3A2410)
    val Ink = Color(0xFFE8EAF0)
    val Muted = Color(0xFF8B90A0)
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
            onSurfaceVariant = Palette.Muted,
            error = Palette.Amber,
        ),
        content = content,
    )
}
