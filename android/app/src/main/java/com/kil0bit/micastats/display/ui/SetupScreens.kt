package com.kil0bit.micastats.display.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.kil0bit.micastats.display.R
import com.kil0bit.micastats.display.net.BluetoothTunnel
import com.kil0bit.micastats.display.net.FailReason
import com.kil0bit.micastats.display.net.PcTarget
import com.kil0bit.micastats.display.net.Via

private val CardShape = RoundedCornerShape(16.dp)

@Composable
private fun Page(content: @Composable () -> Unit) {
    Box(
        Modifier
            .fillMaxSize()
            .background(Palette.Screen),
        contentAlignment = Alignment.TopCenter,
    ) {
        Column(
            Modifier
                .widthIn(max = 560.dp)
                .fillMaxWidth()
                .verticalScroll(rememberScrollState())
                .padding(horizontal = 24.dp, vertical = 28.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp),
        ) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Box(
                    Modifier.size(36.dp).clip(RoundedCornerShape(11.dp)).background(Palette.Brand),
                    contentAlignment = Alignment.Center,
                ) { Icon(Glyphs.Computer, null, tint = Color.White, modifier = Modifier.size(20.dp)) }
                Spacer(Modifier.width(12.dp))
                Column {
                    Text(stringResource(R.string.app_name), color = Palette.Ink, fontSize = 16.sp, fontWeight = FontWeight.SemiBold)
                    Text(stringResource(R.string.tagline), color = Palette.Faint, fontSize = 12.sp)
                }
            }
            Spacer(Modifier.height(4.dp))
            content()
        }
    }
}

@Composable
private fun Heading(text: String, sub: String? = null) {
    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        Text(text, color = Palette.Ink, fontSize = 26.sp, fontWeight = FontWeight.SemiBold)
        if (sub != null) Text(sub, color = Palette.Muted, fontSize = 14.sp, lineHeight = 20.sp)
    }
}

/** One choice in a list: an icon, two lines and a chevron. */
@Composable
private fun ChoiceRow(icon: ImageVector, tint: Color, title: String, detail: String, onClick: () -> Unit) {
    Row(
        Modifier
            .fillMaxWidth()
            .clip(CardShape)
            .background(Palette.CardFace)
            .border(1.dp, Palette.Bevel, CardShape)
            .clickable(onClick = onClick)
            .padding(horizontal = 16.dp, vertical = 14.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Box(Modifier.size(40.dp).clip(CircleShape).background(tint.copy(alpha = 0.15f)), contentAlignment = Alignment.Center) {
            Icon(icon, null, tint = tint, modifier = Modifier.size(20.dp))
        }
        Spacer(Modifier.width(14.dp))
        Column(Modifier.weight(1f)) {
            Text(title, color = Palette.Ink, fontSize = 16.sp, fontWeight = FontWeight.SemiBold)
            Text(detail, color = Palette.Muted, fontSize = 13.sp)
        }
        Icon(Glyphs.Chevron, null, tint = Palette.Faint, modifier = Modifier.size(20.dp))
    }
}

@Composable
private fun SmallSpinner() = CircularProgressIndicator(Modifier.size(14.dp), strokeWidth = 2.dp, color = Palette.Accent)

@Composable
private fun SectionLabel(text: String) {
    val ascii = text.isAscii()
    Text(
        text.sectionHeading(),
        color = Palette.Faint,
        fontSize = if (ascii) 11.sp else 12.sp,
        fontWeight = FontWeight.SemiBold,
        letterSpacing = if (ascii) 1.sp else 0.sp,
        modifier = Modifier.padding(top = 6.dp),
    )
}

@Composable
fun PickerScreen(
    found: List<PcTarget>,
    bondedBluetooth: List<PcTarget> = emptyList(),
    onPick: (PcTarget) -> Unit,
    onUsb: () -> Unit,
    onTyped: (String) -> Boolean,
) {
    var address by rememberSaveable { mutableStateOf("") }
    var bad by rememberSaveable { mutableStateOf(false) }
    Page {
        Heading(stringResource(R.string.pick_title), stringResource(R.string.pick_subtitle))
        Row(
            Modifier.clip(RoundedCornerShape(50)).background(Palette.TileHigh).padding(horizontal = 12.dp, vertical = 6.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            SmallSpinner()
            Spacer(Modifier.width(8.dp))
            Text(stringResource(R.string.searching), color = Palette.Muted, fontSize = 12.sp)
        }
        SectionLabel(stringResource(R.string.on_this_network))
        if (found.isEmpty()) Text(stringResource(R.string.no_pcs), color = Palette.Muted, fontSize = 13.sp)
        found.forEach { pc ->
            val (icon, tint, detail) = when (pc.via) {
                Via.Usb -> Triple(Glyphs.Usb, Palette.Gpu, stringResource(R.string.via_usb) + " · 127.0.0.1:${pc.port}")
                Via.Bluetooth -> Triple(
                    Glyphs.Bluetooth,
                    Palette.Memory,
                    stringResource(R.string.via_bluetooth) + " · " + BluetoothTunnel.macFromHost(pc.host),
                )
                Via.Wifi -> Triple(Glyphs.Wifi, Palette.Accent, "${stringResource(R.string.via_wifi)} · ${pc.host}:${pc.port}")
            }
            ChoiceRow(icon, tint, pc.name, detail) { onPick(pc) }
        }
        SectionLabel(stringResource(R.string.other_ways))
        ChoiceRow(Glyphs.Usb, Palette.Gpu, stringResource(R.string.usb_title), stringResource(R.string.usb_detail), onUsb)
        val undiscoveredBt = bondedBluetooth.filter { bt -> found.none { it.host.equals(bt.host, ignoreCase = true) } }
        undiscoveredBt.forEach { bt ->
            ChoiceRow(
                Glyphs.Bluetooth,
                Palette.Memory,
                bt.name,
                stringResource(R.string.bluetooth_detail, BluetoothTunnel.macFromHost(bt.host)),
            ) { onPick(bt) }
        }
        OutlinedTextField(
            value = address,
            onValueChange = { address = it; bad = false },
            label = { Text(stringResource(R.string.manual_title)) },
            placeholder = { Text(stringResource(R.string.manual_hint)) },
            leadingIcon = { Icon(Glyphs.Link, null, modifier = Modifier.size(18.dp)) },
            singleLine = true,
            isError = bad,
            shape = CardShape,
            colors = OutlinedTextFieldDefaults.colors(unfocusedBorderColor = Palette.Outline, focusedBorderColor = Palette.Accent),
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri, imeAction = ImeAction.Go),
            keyboardActions = KeyboardActions(onGo = { if (address.isNotBlank()) bad = !onTyped(address) }),
            modifier = Modifier.fillMaxWidth(),
        )
        Button(onClick = { bad = !onTyped(address) }, enabled = address.isNotBlank(), modifier = Modifier.fillMaxWidth().height(48.dp)) {
            Text(stringResource(R.string.connect), fontWeight = FontWeight.SemiBold)
        }
    }
}

@Composable
fun BusyScreen(message: String, onChoosePc: () -> Unit) {
    Page {
        Row(
            Modifier.fillMaxWidth().clip(CardShape).background(Palette.CardFace).border(1.dp, Palette.Bevel, CardShape).padding(18.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            CircularProgressIndicator(Modifier.size(22.dp), strokeWidth = 2.dp, color = Palette.Accent)
            Spacer(Modifier.width(14.dp))
            Text(message, color = Palette.Ink, fontSize = 16.sp)
        }
        OutlinedButton(onClick = onChoosePc, modifier = Modifier.fillMaxWidth().height(48.dp)) { Text(stringResource(R.string.choose_pc)) }
    }
}

/** Six boxes that fill as digits are typed; one hidden text field behind them, auto-focused on entry. */
@Composable
private fun CodeBoxes(code: String, onChange: (String) -> Unit) {
    val focusRequester = remember { FocusRequester() }
    val keyboard = LocalSoftwareKeyboardController.current
    LaunchedEffect(Unit) {
        focusRequester.requestFocus()
        keyboard?.show()
    }
    BasicTextField(
        value = code,
        onValueChange = { onChange(it.filter(Char::isDigit).take(6)) },
        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.NumberPassword, imeAction = ImeAction.Done),
        singleLine = true,
        modifier = Modifier.focusRequester(focusRequester),
        decorationBox = {
            Row(
                horizontalArrangement = Arrangement.spacedBy(10.dp),
                modifier = Modifier
                    .fillMaxWidth()
                    .clickable {
                        focusRequester.requestFocus()
                        keyboard?.show()
                    },
            ) {
                repeat(6) { i ->
                    val filled = i < code.length
                    val active = i == code.length
                    Box(
                        Modifier
                            .weight(1f)
                            .height(58.dp)
                            .clip(RoundedCornerShape(12.dp))
                            .background(Palette.CardFace)
                            .border(if (active) 2.dp else 1.dp, if (active) SolidColor(Palette.Accent) else Palette.Bevel, RoundedCornerShape(12.dp)),
                        contentAlignment = Alignment.Center,
                    ) {
                        Text(if (filled) code[i].toString() else "", color = Palette.Ink, fontSize = 26.sp, fontWeight = FontWeight.SemiBold)
                    }
                }
            }
        },
    )
}

@Composable
private fun CheckCodeCard(check: String) {
    Row(
        Modifier.fillMaxWidth().clip(CardShape).background(Palette.CardFace).border(1.dp, Palette.Bevel, CardShape).padding(16.dp),
        verticalAlignment = Alignment.Top,
    ) {
        Icon(Glyphs.Shield, null, tint = Palette.Memory, modifier = Modifier.size(22.dp))
        Spacer(Modifier.width(12.dp))
        Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
            Text(stringResource(R.string.check_code_title), color = Palette.Muted, fontSize = 12.sp, fontWeight = FontWeight.SemiBold)
            Text(check, color = Palette.Ink, fontSize = 20.sp, fontFamily = FontFamily.Monospace, letterSpacing = 1.sp)
            Text(stringResource(R.string.check_code_hint), color = Palette.Muted, fontSize = 12.sp, lineHeight = 17.sp)
        }
    }
}

@Composable
fun PairScreen(pcName: String, check: String, enterCode: Boolean, attemptsLeft: Int?, wrong: Boolean, onCode: (String) -> Unit, onChoosePc: () -> Unit) {
    var code by rememberSaveable { mutableStateOf("") }
    Page {
        Heading(stringResource(R.string.pair_title), stringResource(if (enterCode) R.string.enter_code else R.string.waiting_owner, pcName))
        if (!enterCode) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                SmallSpinner()
                Spacer(Modifier.width(10.dp))
                Text(stringResource(R.string.waiting_short), color = Palette.Muted, fontSize = 13.sp)
            }
        } else {
            CodeBoxes(code) { next ->
                if (next.length == 6 && code.length < 6) {
                    code = ""
                    onCode(next)
                } else {
                    code = next
                }
            }
            if (wrong) Text(stringResource(R.string.wrong_code, attemptsLeft ?: 0), color = Palette.Amber, fontSize = 14.sp)
            Button(
                onClick = { onCode(code); code = "" }, enabled = code.length == 6,
                modifier = Modifier.fillMaxWidth().height(48.dp),
                colors = ButtonDefaults.buttonColors(containerColor = Palette.Accent),
            ) { Text(stringResource(R.string.pair), fontWeight = FontWeight.SemiBold) }
        }
        CheckCodeCard(check)
        OutlinedButton(onClick = onChoosePc, modifier = Modifier.fillMaxWidth().height(48.dp)) { Text(stringResource(R.string.choose_pc)) }
    }
}

@Composable
fun FailedScreen(reason: FailReason, onRetry: () -> Unit, onChoosePc: () -> Unit, onForget: () -> Unit) {
    Page {
        Row(
            Modifier.fillMaxWidth().clip(CardShape).background(Palette.AmberBack).border(1.dp, Palette.Amber.copy(alpha = 0.35f), CardShape).padding(16.dp),
            verticalAlignment = Alignment.Top,
        ) {
            Icon(Glyphs.Warning, null, tint = Palette.Amber, modifier = Modifier.size(22.dp))
            Spacer(Modifier.width(12.dp))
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
                color = Palette.Ink, fontSize = 15.sp, lineHeight = 21.sp,
            )
        }
        Button(onClick = onRetry, modifier = Modifier.fillMaxWidth().height(48.dp)) { Text(stringResource(R.string.try_again), fontWeight = FontWeight.SemiBold) }
        OutlinedButton(onClick = onChoosePc, modifier = Modifier.fillMaxWidth().height(48.dp)) { Text(stringResource(R.string.choose_pc)) }
        if (reason == FailReason.IdentityChanged) {
            Text(stringResource(R.string.forget_warning), color = Palette.Amber, fontSize = 13.sp, lineHeight = 18.sp)
            OutlinedButton(onClick = onForget, modifier = Modifier.fillMaxWidth().height(48.dp)) { Text(stringResource(R.string.forget_pc)) }
        }
    }
}
