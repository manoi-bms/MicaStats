package com.kil0bit.micastats.display.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.kil0bit.micastats.display.R
import com.kil0bit.micastats.display.net.FailReason
import com.kil0bit.micastats.display.net.PcTarget

@Composable
private fun Page(content: @Composable () -> Unit) {
    Column(
        Modifier
            .fillMaxSize()
            .background(Palette.Background)
            .verticalScroll(rememberScrollState())
            .padding(24.dp),
        horizontalAlignment = Alignment.CenterHorizontally,
    ) {
        Column(Modifier.widthIn(max = 560.dp).fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(12.dp)) {
            Text(stringResource(R.string.app_name), color = Palette.Accent, fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
            content()
        }
    }
}

@Composable
private fun Card(title: String, detail: String, onClick: () -> Unit) {
    Column(
        Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(12.dp))
            .background(Palette.Tile)
            .clickable(onClick = onClick)
            .padding(16.dp),
    ) {
        Text(title, color = Palette.Ink, fontSize = 17.sp, fontWeight = FontWeight.SemiBold)
        Text(detail, color = Palette.Muted, fontSize = 13.sp)
    }
}

@Composable
fun PickerScreen(found: List<PcTarget>, onPick: (PcTarget) -> Unit, onUsb: () -> Unit, onTyped: (String) -> Boolean) {
    var address by rememberSaveable { mutableStateOf("") }
    var bad by rememberSaveable { mutableStateOf(false) }
    Page {
        Text(stringResource(R.string.pick_title), color = Palette.Ink, fontSize = 24.sp, fontWeight = FontWeight.SemiBold)
        Row(verticalAlignment = Alignment.CenterVertically) {
            CircularProgressIndicator(Modifier.padding(end = 10.dp).height(16.dp), strokeWidth = 2.dp, color = Palette.Accent)
            Text(stringResource(R.string.searching), color = Palette.Muted, fontSize = 13.sp)
        }
        if (found.isEmpty()) Text(stringResource(R.string.no_pcs), color = Palette.Muted, fontSize = 13.sp)
        found.forEach { pc -> Card(pc.name, "${pc.host}:${pc.port}") { onPick(pc) } }
        Card(stringResource(R.string.usb_title), stringResource(R.string.usb_detail), onUsb)
        Spacer(Modifier.height(4.dp))
        Text(stringResource(R.string.manual_title), color = Palette.Ink, fontSize = 15.sp, fontWeight = FontWeight.SemiBold)
        OutlinedTextField(
            value = address,
            onValueChange = { address = it; bad = false },
            placeholder = { Text(stringResource(R.string.manual_hint)) },
            singleLine = true,
            isError = bad,
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
            modifier = Modifier.fillMaxWidth(),
        )
        Button(onClick = { bad = !onTyped(address) }) { Text(stringResource(R.string.connect)) }
    }
}

@Composable
fun BusyScreen(message: String, onChoosePc: () -> Unit) {
    Page {
        Row(verticalAlignment = Alignment.CenterVertically) {
            CircularProgressIndicator(Modifier.padding(end = 12.dp).height(20.dp), strokeWidth = 2.dp, color = Palette.Accent)
            Text(message, color = Palette.Ink, fontSize = 17.sp)
        }
        OutlinedButton(onClick = onChoosePc) { Text(stringResource(R.string.choose_pc)) }
    }
}

@Composable
fun PairScreen(pcName: String, check: String, enterCode: Boolean, attemptsLeft: Int?, wrong: Boolean, onCode: (String) -> Unit, onChoosePc: () -> Unit) {
    var code by rememberSaveable { mutableStateOf("") }
    Page {
        Text(stringResource(R.string.pair_title), color = Palette.Ink, fontSize = 24.sp, fontWeight = FontWeight.SemiBold)
        if (!enterCode) {
            Text(stringResource(R.string.waiting_owner, pcName), color = Palette.Ink, fontSize = 16.sp)
            CircularProgressIndicator(color = Palette.Accent)
        } else {
            Text(stringResource(R.string.enter_code, pcName), color = Palette.Ink, fontSize = 16.sp)
            if (wrong) Text(stringResource(R.string.wrong_code, attemptsLeft ?: 0), color = Palette.Amber, fontSize = 14.sp)
            OutlinedTextField(
                value = code,
                onValueChange = { value -> code = value.filter(Char::isDigit).take(6) },
                singleLine = true,
                textStyle = androidx.compose.ui.text.TextStyle(fontSize = 32.sp, letterSpacing = 8.sp, textAlign = TextAlign.Center, color = Palette.Ink),
                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword),
                modifier = Modifier.fillMaxWidth(),
            )
            Button(onClick = { onCode(code); code = "" }, enabled = code.length == 6) { Text(stringResource(R.string.pair)) }
            Text(stringResource(R.string.check_code, check), color = Palette.Muted, fontSize = 13.sp)
        }
        OutlinedButton(onClick = onChoosePc) { Text(stringResource(R.string.choose_pc)) }
    }
}

@Composable
fun FailedScreen(reason: FailReason, onRetry: () -> Unit, onChoosePc: () -> Unit, onForget: () -> Unit) {
    Page {
        Text(
            stringResource(
                when (reason) {
                    FailReason.Declined -> R.string.failed_declined
                    FailReason.Expired -> R.string.failed_expired
                    FailReason.Muted -> R.string.failed_muted
                    FailReason.IdentityChanged -> R.string.failed_identity
                    FailReason.KnownDevice -> R.string.failed_known
                },
            ),
            color = Palette.Ink, fontSize = 17.sp,
        )
        Button(onClick = onRetry) { Text(stringResource(R.string.try_again)) }
        OutlinedButton(onClick = onChoosePc) { Text(stringResource(R.string.choose_pc)) }
        if (reason == FailReason.IdentityChanged) {
            Text(stringResource(R.string.forget_warning), color = Palette.Amber, fontSize = 13.sp)
            OutlinedButton(onClick = onForget) { Text(stringResource(R.string.forget_pc)) }
        }
    }
}
