package com.kil0bit.micastats.display.ui

import android.content.res.Configuration
import android.view.WindowManager
import androidx.activity.compose.LocalActivity
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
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
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.AnnotatedString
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
import com.kil0bit.micastats.display.protocol.Proc
import kotlinx.coroutines.delay
import java.text.DateFormat
import java.util.Date
import java.util.Locale

private val PixelShifts = listOf(0 to 0, 1 to 0, 1 to 1, 0 to 1, -1 to 1, -1 to 0, -1 to -1, 0 to -1)

@Composable
fun DashboardScreen(
    pcName: String,
    subtitle: String,
    via: Via,
    stale: Boolean,
    tiles: List<TileModel>,
    processes: List<Proc>,
    alert: AlertNote?,
    tablet: Boolean,
    onChoosePc: () -> Unit,
    onForget: () -> Unit,
    onOpen: (TileKind) -> Unit = {},
    dimmed: Boolean = false,
    onToggleDim: () -> Unit = {},
) {
    KeepScreenOnAndImmersive(dimmed = dimmed)
    var shiftStep by remember { mutableIntStateOf(0) }
    LaunchedEffect(Unit) {
        while (true) {
            delay(120_000)
            shiftStep = (shiftStep + 1) % PixelShifts.size
        }
    }
    val (shiftX, shiftY) = PixelShifts[shiftStep]
    val landscape = LocalConfiguration.current.orientation == Configuration.ORIENTATION_LANDSCAPE
    val byKind = tiles.associateBy { it.kind }
    val battery = byKind[TileKind.Battery]
    val sensors = byKind[TileKind.Sensors]
    Column(
        Modifier
            .fillMaxSize()
            .padding(horizontal = 12.dp, vertical = 8.dp)
            .offset(shiftX.dp, shiftY.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Header(pcName, subtitle, via, stale, dimmed, onToggleDim, onChoosePc, onForget)
        val hotTitle = tiles.firstOrNull { it.hot }?.let { tileTitle(it.kind) }
        if (alert != null || hotTitle != null) {
            AlertBar(alert?.let { "${it.label} — ${it.detail}" } ?: stringResource(R.string.over_threshold, hotTitle!!))
        }
        val gap = Arrangement.spacedBy(8.dp)
        // Like the iStat Menus dropdown: one rich CPU card, and the other readings around it.
        if (landscape) {
            Row(Modifier.weight(1f), horizontalArrangement = gap) {
                byKind[TileKind.Cpu]?.let { CpuCard(it, processes, Modifier.weight(1.3f).fillMaxHeight(), onOpen, fillHeight = true) }
                Column(Modifier.weight(1f).fillMaxHeight(), verticalArrangement = gap) {
                    byKind[TileKind.Ram]?.let { MemoryCard(it, Modifier.weight(1f).fillMaxWidth(), onOpen) }
                    byKind[TileKind.Network]?.let { NetworkCard(it, Modifier.weight(1f).fillMaxWidth(), onOpen) }
                }
                Column(Modifier.weight(1f).fillMaxHeight(), verticalArrangement = gap) {
                    byKind[TileKind.Gpu]?.let { GpuCard(it, Modifier.weight(1f).fillMaxWidth(), onOpen) }
                    byKind[TileKind.Disk]?.let {
                        DiskCard(it, battery, if (!tablet && battery == null) sensors else null, Modifier.weight(1f).fillMaxWidth(), onOpen)
                    }
                }
                if (tablet && sensors != null) SensorsCard(sensors, Modifier.weight(0.9f).fillMaxHeight(), onOpen, fillHeight = true)
            }
        } else {
            Column(Modifier.weight(1f).verticalScroll(rememberScrollState()), verticalArrangement = gap) {
                byKind[TileKind.Cpu]?.let { CpuCard(it, processes, Modifier.fillMaxWidth(), onOpen, fillHeight = false) }
                Row(Modifier.height(164.dp), horizontalArrangement = gap) {
                    byKind[TileKind.Ram]?.let { MemoryCard(it, Modifier.weight(1f).fillMaxHeight(), onOpen) }
                    byKind[TileKind.Gpu]?.let { GpuCard(it, Modifier.weight(1f).fillMaxHeight(), onOpen) }
                }
                Row(Modifier.height(168.dp), horizontalArrangement = gap) {
                    byKind[TileKind.Network]?.let { NetworkCard(it, Modifier.weight(1f).fillMaxHeight(), onOpen) }
                    byKind[TileKind.Disk]?.let { DiskCard(it, battery, null, Modifier.weight(1f).fillMaxHeight(), onOpen) }
                }
                if (sensors != null) SensorsCard(sensors, Modifier.fillMaxWidth().heightIn(min = 150.dp), onOpen, fillHeight = false)
            }
        }
    }
}

@Composable
private fun CpuCard(tile: TileModel, processes: List<Proc>, modifier: Modifier, onOpen: (TileKind) -> Unit, fillHeight: Boolean) {
    val accent = TileKind.Cpu.accent()
    val cpuDetail = if (tile.systemTempC != null && tile.ghzText.isNotEmpty()) {
        val sysTemp = stringResource(R.string.system_temp_short, "%.0f°C".format(Locale.US, tile.systemTempC))
        "${tile.ghzText} · $sysTemp"
    } else {
        tile.detail
    }
    PanelCard(tileTitle(TileKind.Cpu), Glyphs.Cpu, accent, AnnotatedString("${tile.value} · $cpuDetail"), tile.hot, modifier,
        onClick = { onOpen(TileKind.Cpu) }) {
        Spacer(Modifier.height(6.dp))
        Row(Modifier.fillMaxWidth().height(72.dp), verticalAlignment = Alignment.CenterVertically) {
            GlowRing(tile.percent ?: 0.0, accent, tile.value, "", 72.dp)
            Spacer(Modifier.width(10.dp))
            BarGraph(tile.series, accent, Modifier.weight(1f).fillMaxHeight(), stacked = tile.secondary, bars = 48)
        }
        if (tile.stats.isNotEmpty()) {
            Spacer(Modifier.height(6.dp))
            Row(horizontalArrangement = Arrangement.spacedBy(14.dp)) {
                tile.stats.forEach { LegendItem(if (it.kind == StatKind.System) Palette.Red else accent.bright, statName(it.kind), it.value) }
            }
        }
        if (tile.cores.isNotEmpty()) {
            Spacer(Modifier.height(7.dp))
            CoreRings(tile.cores, accent)
        }
        if (processes.isNotEmpty()) {
            Spacer(Modifier.height(6.dp))
            val procTitle = tileTitle(TileKind.Processes)
            val asciiProc = procTitle.isAscii()
            Column(
                Modifier
                    .fillMaxWidth()
                    .then(if (fillHeight) Modifier.weight(1f).clipToBounds() else Modifier)
                    .clip(RoundedCornerShape(8.dp))
                    .clickable { onOpen(TileKind.Processes) }
                    .padding(vertical = 2.dp),
            ) {
                Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
                    Text(
                        procTitle.sectionHeading(),
                        color = Palette.Muted,
                        fontSize = if (asciiProc) 9.5.sp else 11.sp,
                        fontWeight = FontWeight.SemiBold,
                        letterSpacing = if (asciiProc) 1.sp else 0.sp,
                        modifier = Modifier.weight(1f),
                    )
                    Icon(Glyphs.Chevron, null, tint = Palette.Faint, modifier = Modifier.size(12.dp))
                }
                Spacer(Modifier.height(3.dp))
                ProcessList(processes.take(5), accent, Modifier.fillMaxWidth())
            }
        }
    }
}

@Composable
private fun MemoryCard(tile: TileModel, modifier: Modifier, onOpen: (TileKind) -> Unit) {
    val accent = TileKind.Ram.accent()
    PanelCard(tileTitle(TileKind.Ram), Glyphs.Memory, accent, AnnotatedString(tile.value), tile.hot, modifier, onClick = { onOpen(TileKind.Ram) }) {
        BoxWithConstraints(Modifier.weight(1f).fillMaxWidth()) {
            val rings = if (maxWidth > 260.dp) tile.rings else tile.rings.take(1)
            val ring = minOf(maxHeight, maxWidth * (if (rings.size > 1) 0.25f else 0.36f), 72.dp)
            Row(Modifier.fillMaxSize(), verticalAlignment = Alignment.CenterVertically) {
                rings.forEachIndexed { i, r ->
                    GlowRing(r.percent, if (i == 0) accent else TileKind.Cpu.accent(), r.text, statName(r.kind), ring)
                    Spacer(Modifier.width(6.dp))
                }
                Column(Modifier.weight(1f).padding(start = 2.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                    tile.stats.forEach { StatLine(statName(it.kind), it.value) }
                }
            }
        }
    }
}

@Composable
private fun GpuCard(tile: TileModel, modifier: Modifier, onOpen: (TileKind) -> Unit) {
    val accent = TileKind.Gpu.accent()
    PanelCard(tileTitle(TileKind.Gpu), Glyphs.Gpu, accent, AnnotatedString("${tile.value} · ${tile.detail.substringBefore(" · ")}"), tile.hot, modifier,
        onClick = { onOpen(TileKind.Gpu) }) {
        BoxWithConstraints(Modifier.weight(1f).fillMaxWidth()) {
            val rings = if (maxWidth > 320.dp) tile.rings else tile.rings.take(1)
            val ring = minOf(maxHeight, maxWidth * (if (rings.size > 1) 0.26f else 0.34f), 72.dp)
            Row(Modifier.fillMaxSize(), verticalAlignment = Alignment.CenterVertically) {
                rings.forEachIndexed { i, r ->
                    GlowRing(r.percent, if (i == 0) accent else TileKind.Disk.accent(), r.text, statName(r.kind), ring)
                    Spacer(Modifier.width(6.dp))
                }
                Column(Modifier.weight(1f).fillMaxHeight()) {
                    BarGraph(tile.series, accent, Modifier.weight(1f).fillMaxWidth().padding(vertical = 4.dp), bars = 40)
                    if (tile.label.isNotEmpty()) {
                        Text(tile.label, color = Palette.Faint, fontSize = 10.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                    tile.stats.forEach { StatLine(statName(it.kind), it.value) }
                }
            }
        }
    }
}

@Composable
private fun NetworkCard(tile: TileModel, modifier: Modifier, onOpen: (TileKind) -> Unit) {
    val accent = TileKind.Network.accent()
    // Download in the header like the other readings; upload, in red, under its half of the graph.
    PanelCard(tileTitle(TileKind.Network), Glyphs.Network, accent, AnnotatedString(tile.value), false, modifier, onClick = { onOpen(TileKind.Network) }) {
        MirrorGraph(tile.secondary, tile.series, accent, Modifier.weight(1f).fillMaxWidth().padding(vertical = 5.dp), bars = 44)
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text(tile.detail, color = Palette.Red, fontSize = 11.5.sp, fontWeight = FontWeight.Bold, maxLines = 1)
            Spacer(Modifier.weight(1f).width(8.dp))
            Text(tile.label, color = Palette.Faint, fontSize = 10.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
    }
}

@Composable
private fun DiskCard(disk: TileModel, battery: TileModel?, phoneSensors: TileModel?, modifier: Modifier, onOpen: (TileKind) -> Unit) {
    val accent = TileKind.Disk.accent()
    val title = listOf(tileTitle(TileKind.Disk), disk.label).filter { it.isNotEmpty() }.joinToString(" ")
    val diskFree = disk.freeGb?.let { stringResource(R.string.disk_free, "%.0f".format(Locale.US, it)) } ?: disk.detail
    PanelCard(title, Glyphs.Disk, accent, AnnotatedString(disk.value), disk.hot, modifier, onClick = { onOpen(TileKind.Disk) }) {
        BarGraph(disk.series, accent, Modifier.weight(1f).fillMaxWidth().padding(vertical = 5.dp), bars = 44)
        Text(diskFree, color = Palette.Muted, fontSize = 10.5.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
        if (battery != null) {
            Spacer(Modifier.height(4.dp))
            val lime = TileKind.Battery.accent()
            val batTitle = tileTitle(TileKind.Battery)
            val asciiBat = batTitle.isAscii()
            Column(
                Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(8.dp))
                    .clickable { onOpen(TileKind.Battery) }
                    .padding(vertical = 2.dp),
            ) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(if (battery.battery == BatteryNote.Charging) Glyphs.Bolt else Glyphs.Battery, null,
                        tint = if (battery.hot) Palette.Amber else lime.bright, modifier = Modifier.size(12.dp))
                    Spacer(Modifier.width(5.dp))
                    Text(
                        batTitle.sectionHeading(),
                        color = Palette.Muted,
                        fontSize = if (asciiBat) 9.5.sp else 11.sp,
                        fontWeight = FontWeight.SemiBold,
                        letterSpacing = if (asciiBat) 1.sp else 0.sp,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                        modifier = Modifier.weight(1f),
                    )
                    Text(listOf(battery.value, batteryNote(battery.battery)).filter { it.isNotEmpty() }.joinToString(" · "),
                        color = if (battery.hot) Palette.Amber else lime.bright, fontSize = 11.5.sp, fontWeight = FontWeight.Bold, maxLines = 1)
                    Spacer(Modifier.width(2.dp))
                    Icon(Glyphs.Chevron, null, tint = Palette.Faint, modifier = Modifier.size(12.dp))
                }
                Spacer(Modifier.height(3.dp))
                BatteryBar(battery.percent?.toInt() ?: 0, Modifier.fillMaxWidth())
            }
        } else if (phoneSensors != null && phoneSensors.lines.isNotEmpty()) {
            Spacer(Modifier.height(4.dp))
            val sensorTitle = tileTitle(TileKind.Sensors)
            val asciiSensors = sensorTitle.isAscii()
            Column(
                Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(8.dp))
                    .clickable { onOpen(TileKind.Sensors) }
                    .padding(vertical = 2.dp),
                verticalArrangement = Arrangement.spacedBy(2.dp),
            ) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(Glyphs.Sensors, null, tint = TileKind.Sensors.accent().bright, modifier = Modifier.size(12.dp))
                    Spacer(Modifier.width(5.dp))
                    Text(
                        sensorTitle.sectionHeading(),
                        color = Palette.Muted,
                        fontSize = if (asciiSensors) 9.5.sp else 11.sp,
                        fontWeight = FontWeight.SemiBold,
                        letterSpacing = if (asciiSensors) 1.sp else 0.sp,
                        modifier = Modifier.weight(1f),
                    )
                    Icon(Glyphs.Chevron, null, tint = Palette.Faint, modifier = Modifier.size(12.dp))
                }
                phoneSensors.lines.take(2).forEach { line ->
                    StatLine(line.substringBeforeLast("  "), line.substringAfterLast("  "))
                }
            }
        }
    }
}

@Composable
private fun SensorsCard(tile: TileModel, modifier: Modifier, onOpen: (TileKind) -> Unit, fillHeight: Boolean) {
    val accent = TileKind.Sensors.accent()
    PanelCard(tileTitle(TileKind.Sensors), Glyphs.Sensors, accent, AnnotatedString(tile.value), false, modifier, onClick = { onOpen(TileKind.Sensors) }) {
        Spacer(Modifier.height(6.dp))
        Column(
            Modifier.fillMaxWidth().then(if (fillHeight) Modifier.weight(1f).clipToBounds() else Modifier),
            verticalArrangement = Arrangement.spacedBy(3.dp),
        ) {
            tile.lines.forEach { line ->
                StatLine(line.substringBeforeLast("  "), line.substringAfterLast("  "))
            }
        }
    }
}

@Composable
private fun batteryNote(note: BatteryNote): String = when (note) {
    BatteryNote.Charging -> stringResource(R.string.battery_charging)
    BatteryNote.Full -> stringResource(R.string.battery_full)
    BatteryNote.OnBattery -> stringResource(R.string.battery_on_battery)
    BatteryNote.None -> ""
}

@Composable
private fun Header(
    pcName: String,
    subtitle: String,
    via: Via,
    stale: Boolean,
    dimmed: Boolean,
    onToggleDim: () -> Unit,
    onChoosePc: () -> Unit,
    onForget: () -> Unit,
) {
    var now by remember { mutableStateOf(Date()) }
    LaunchedEffect(Unit) {
        while (true) {
            now = Date()
            delay(15_000)
        }
    }
    var menu by remember { mutableStateOf(false) }
    var confirmForget by remember { mutableStateOf(false) }
    if (confirmForget) {
        AlertDialog(
            onDismissRequest = { confirmForget = false },
            containerColor = Palette.TileHigh,
            titleContentColor = Palette.Ink,
            textContentColor = Palette.Muted,
            icon = { Icon(Glyphs.Warning, null, tint = Palette.Amber, modifier = Modifier.size(24.dp)) },
            title = { Text(stringResource(R.string.forget_confirm_title, pcName), fontWeight = FontWeight.SemiBold) },
            text = { Text(stringResource(R.string.forget_confirm_body)) },
            dismissButton = {
                TextButton(onClick = { confirmForget = false }) {
                    Text(stringResource(R.string.cancel), color = Palette.Muted)
                }
            },
            confirmButton = {
                TextButton(onClick = { confirmForget = false; onForget() }) {
                    Text(stringResource(R.string.forget_pc), color = Palette.Amber, fontWeight = FontWeight.SemiBold)
                }
            },
        )
    }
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
            Text(subtitle.ifEmpty { "MicaStats" }, color = Palette.Faint, fontSize = 11.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
        ConnectionPill(via, stale)
        Spacer(Modifier.width(12.dp))
        Text(DateFormat.getTimeInstance(DateFormat.SHORT).format(now), color = Palette.Ink, fontSize = 22.sp, fontWeight = FontWeight.Medium)
        Box {
            IconButton(onClick = { menu = true }) { Icon(Glyphs.More, stringResource(R.string.menu), tint = Palette.Muted) }
            DropdownMenu(expanded = menu, onDismissRequest = { menu = false }) {
                DropdownMenuItem(
                    leadingIcon = { Icon(if (dimmed) Glyphs.Sun else Glyphs.Moon, null, tint = Palette.Accent, modifier = Modifier.size(18.dp)) },
                    text = { Text(stringResource(if (dimmed) R.string.bright_screen else R.string.dim_screen)) },
                    onClick = { menu = false; onToggleDim() },
                )
                DropdownMenuItem(
                    leadingIcon = { Icon(Glyphs.Computer, null, tint = Palette.Muted, modifier = Modifier.size(18.dp)) },
                    text = { Text(stringResource(R.string.choose_pc)) },
                    onClick = { menu = false; onChoosePc() },
                )
                DropdownMenuItem(
                    leadingIcon = { Icon(Glyphs.Trash, null, tint = Palette.Amber, modifier = Modifier.size(18.dp)) },
                    text = { Text(stringResource(R.string.forget_pc), color = Palette.Amber) },
                    onClick = { menu = false; confirmForget = true },
                )
            }
        }
    }
}

/** USB, Wi-Fi, or Bluetooth, with a softly pulsing dot while data is live, grey while reconnecting. */
@Composable
private fun ConnectionPill(via: Via, stale: Boolean) {
    val pulse by rememberInfiniteTransition(label = "live").animateFloat(
        initialValue = 0.35f, targetValue = 1f,
        animationSpec = infiniteRepeatable(tween(1200), RepeatMode.Reverse), label = "pulse",
    )
    val icon = when (via) {
        Via.Usb -> Glyphs.Usb
        Via.Wifi -> Glyphs.Wifi
        Via.Bluetooth -> Glyphs.Bluetooth
    }
    val labelRes = when (via) {
        Via.Usb -> R.string.via_usb
        Via.Wifi -> R.string.via_wifi
        Via.Bluetooth -> R.string.via_bluetooth
    }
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
        Icon(icon, null, tint = Palette.Muted, modifier = Modifier.size(14.dp))
        Spacer(Modifier.width(5.dp))
        Text(
            if (stale) stringResource(R.string.reconnecting) else stringResource(labelRes),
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

/** The dashboard keeps the screen on and hides the system bars; both end when it leaves. */
@Composable
internal fun KeepScreenOnAndImmersive(dimmed: Boolean = false) {
    val activity = LocalActivity.current ?: return
    SideEffect {
        val window = activity.window
        val target = if (dimmed) 0.08f else WindowManager.LayoutParams.BRIGHTNESS_OVERRIDE_NONE
        if (window.attributes.screenBrightness != target) {
            window.attributes = WindowManager.LayoutParams().apply {
                copyFrom(window.attributes)
                screenBrightness = target
            }
        }
    }
    DisposableEffect(activity) {
        val window = activity.window
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        val controller = WindowCompat.getInsetsController(window, window.decorView)
        controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        controller.hide(WindowInsetsCompat.Type.systemBars())
        onDispose {
            window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            window.attributes = WindowManager.LayoutParams().apply {
                copyFrom(window.attributes)
                screenBrightness = WindowManager.LayoutParams.BRIGHTNESS_OVERRIDE_NONE
            }
            controller.show(WindowInsetsCompat.Type.systemBars())
        }
    }
}
