package com.kil0bit.micastats.display.ui

import android.Manifest
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.kil0bit.micastats.display.R
import com.kil0bit.micastats.display.net.ConnectionState

class MainActivity : ComponentActivity() {
    private val model: AppViewModel by viewModels()
    private val bluetoothPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) {
        model.refreshBluetoothBonds()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        // Draw behind the hidden bars and the camera cutout, so no black strip is left where they
        // were; the content itself stays inside the safe area.
        enableEdgeToEdge()
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S &&
            checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED
        ) {
            bluetoothPermission.launch(Manifest.permission.BLUETOOTH_CONNECT)
        }
        setContent {
            DisplayTheme {
                Box(Modifier.fillMaxSize().background(Palette.Screen).windowInsetsPadding(WindowInsets.safeDrawing)) {
                    DisplayApp(model)
                }
            }
        }
    }
}

@Composable
private fun DisplayApp(model: AppViewModel) {
    val picking by model.picking.collectAsStateWithLifecycle()
    val state by model.connection.state.collectAsStateWithLifecycle()
    val snapshot by model.connection.snapshot.collectAsStateWithLifecycle()
    val history by model.connection.history.collectAsStateWithLifecycle()
    val processes by model.connection.processes.collectAsStateWithLifecycle()
    val stale by model.connection.stale.collectAsStateWithLifecycle()
    val alert by model.alert.collectAsStateWithLifecycle()
    val found by model.discovery.allChannels.collectAsStateWithLifecycle()
    val bondedBt by model.bondedBluetoothPcs.collectAsStateWithLifecycle()
    val open by model.open.collectAsStateWithLifecycle()
    val longHistory by model.longHistory.collectAsStateWithLifecycle()
    val dimmed by model.dimmed.collectAsStateWithLifecycle()

    if (picking) {
        PickerScreen(found, bondedBt, model::connect, model::connectUsb, model::connectTyped)
        return
    }
    when (val s = state) {
        is ConnectionState.WaitingForOwner -> PairScreen(s.target.name, s.check, enterCode = false, attemptsLeft = null, wrong = false,
            onCode = {}, onChoosePc = model::choosePc)
        is ConnectionState.EnterCode -> PairScreen(s.target.name, s.check, enterCode = true, attemptsLeft = s.attemptsLeft, wrong = s.wrong,
            onCode = model.connection::submitCode, onChoosePc = model::choosePc)
        is ConnectionState.Failed -> FailedScreen(s.reason, model::retry, model::choosePc, model::forgetCurrent)
        else -> {
            val target = when (s) {
                is ConnectionState.Live -> s.target
                is ConnectionState.Reconnecting -> s.target
                is ConnectionState.Connecting -> s.target
                else -> null
            }
            // Once there is data, the dashboard stays up while reconnecting; the header shows it.
            if (snapshot != null && target != null) {
                val name = (s as? ConnectionState.Live)?.pcName ?: target.name
                val chart = open
                Box(Modifier.fillMaxSize()) {
                    if (chart != null) {
                        ChartScreen(chart, longHistory, processes, dimmed) { model.openChart(null) }
                    } else {
                        val live = snapshot!!
                        val subtitle = listOfNotNull(
                            live.cpu.name.takeIf { it.isNotBlank() },
                            live.uptimeS?.let { stringResource(R.string.uptime, localizedUptime(it)) },
                        ).joinToString(" · ")
                        DashboardScreen(
                            pcName = name,
                            subtitle = subtitle,
                            via = target.via,
                            stale = stale,
                            tiles = DashboardModel.tiles(live, history, model.tablet, processes),
                            processes = processes,
                            alert = alert,
                            tablet = model.tablet,
                            dimmed = dimmed,
                            onToggleDim = model::toggleDim,
                            onChoosePc = model::choosePc,
                            onForget = model::forgetCurrent,
                            onOpen = model::openChart,
                        )
                    }
                    if (dimmed) {
                        Box(Modifier.fillMaxSize().background(androidx.compose.ui.graphics.Color.Black.copy(alpha = 0.42f)))
                    }
                }
            } else {
                BusyScreen(stringResource(R.string.connecting, target?.name ?: ""), model::choosePc)
            }
        }
    }
}

@Composable
private fun localizedUptime(seconds: Long): String {
    val minutes = seconds / 60
    val hours = minutes / 60
    val days = hours / 24
    return when {
        days > 0 -> stringResource(R.string.uptime_days_hours, days, hours % 24)
        hours > 0 -> stringResource(R.string.uptime_hours_minutes, hours, minutes % 60)
        else -> stringResource(R.string.uptime_minutes, minutes)
    }
}
