package com.kil0bit.micastats.display.ui

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.viewModels
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.res.stringResource
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.kil0bit.micastats.display.R
import com.kil0bit.micastats.display.net.ConnectionState

class MainActivity : ComponentActivity() {
    private val model: AppViewModel by viewModels()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContent { DisplayTheme { DisplayApp(model) } }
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
                DashboardScreen(name, target.via, stale, DashboardModel.tiles(snapshot, history, model.tablet, processes),
                    alert, model.tablet, model::choosePc, model::forgetCurrent)
            } else {
                BusyScreen(stringResource(R.string.connecting, target?.name ?: ""), model::choosePc)
            }
        }
    }
}
