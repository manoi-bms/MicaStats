package com.kil0bit.micastats.display.ui

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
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

    override fun onCreate(savedInstanceState: Bundle?) {
        // Draw behind the hidden bars and the camera cutout, so no black strip is left where they
        // were; the content itself stays inside the safe area.
        enableEdgeToEdge()
        super.onCreate(savedInstanceState)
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
    val found by model.discovery.found.collectAsStateWithLifecycle()
    val open by model.open.collectAsStateWithLifecycle()
    val longHistory by model.longHistory.collectAsStateWithLifecycle()

    if (picking) {
        PickerScreen(found, model::connect, model::connectUsb, model::connectTyped)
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
                if (chart != null) {
                    ChartScreen(chart, longHistory, processes) { model.openChart(null) }
                } else {
                    val live = snapshot!!
                    val subtitle = listOfNotNull(
                        live.cpu.name.takeIf { it.isNotBlank() },
                        live.uptimeS?.let { stringResource(R.string.uptime, DashboardModel.uptime(it)) },
                    ).joinToString(" · ")
                    DashboardScreen(name, subtitle, target.via, stale, DashboardModel.tiles(live, history, model.tablet, processes),
                        processes, alert, model.tablet, model::choosePc, model::forgetCurrent, model::openChart)
                }
            } else {
                BusyScreen(stringResource(R.string.connecting, target?.name ?: ""), model::choosePc)
            }
        }
    }
}
