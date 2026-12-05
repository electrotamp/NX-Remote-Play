package com.nxremoteplay.punchclient.ui

import android.os.Build
import android.view.Gravity
import android.view.ViewGroup
import android.view.WindowManager
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.focusable
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.input.key.KeyEventType
import androidx.compose.ui.input.key.key
import androidx.compose.ui.input.key.onKeyEvent
import androidx.compose.ui.input.key.onPreviewKeyEvent
import androidx.compose.ui.input.key.type
import androidx.compose.ui.input.key.utf16CodePoint
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.compose.ui.window.DialogWindowProvider
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.input.InputMode
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.layout.positionInWindow
import androidx.compose.ui.platform.LocalInputModeManager
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.text.TextRange
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.TextFieldValue
import kotlin.math.roundToInt

// Text boxes. A tap opens Android's own keyboard; a controller (A, or Enter on a focused box)
// opens the app's keyboard below, which the D-pad can drive. A focused box also takes typing from
// a physical keyboard. While either keyboard is up the page moves up so the box stays in sight.
//   Code    : letters + digits, always capitals (Session ID / Password).
//   Address : letters, digits and the symbols used in web addresses (server name / IP[:port]).
//   Text    : letters in either case, digits, space and common punctuation (names).
// App keyboard by gamepad: D-pad moves, A types, X = delete, Y = shift, Start = done, B = close.

enum class KbKind {
    Code,
    Address,
    Text
}

// Which keyboard a box is being typed with.
enum class KbMode {
    Pad,
    System
}

// Lets one box hand typing on to the next (Session ID -> Password) with the same keyboard.
class FieldLink {
    internal var open: (KbMode?) -> Unit = {}
}

// Moves the page up so the box being typed in stays above whichever keyboard covers it.
@Stable
class KeyboardLift {
    // Bottom of the active box in window pixels as if the page were not moved; 0 = none.
    var fieldBottom by mutableIntStateOf(0)
    // Height of the app's own keyboard while it is open.
    var padHeight by mutableIntStateOf(0)
    // How far the page is moved up right now.
    var offset by mutableIntStateOf(0)
}

val LocalKeyboardLift = compositionLocalOf<KeyboardLift?> { null }

private const val AddressSymbols = ".:/-_?=&#@%+~"
private const val TextLeftSymbols = " .-_'"
private const val TextRightSymbols = "!?&()"

private fun accept(c: Char, kind: KbKind): Char? =
    when {
        kind == KbKind.Text -> if (!c.isISOControl()) c else null
        c.code > 127 -> null
        kind == KbKind.Code -> if (c.isLetterOrDigit()) c.uppercaseChar() else null
        else -> if (c.isLetterOrDigit() || c in AddressSymbols) c else null
    }

private fun filter(text: String, kind: KbKind, maxLen: Int): String =
    text.mapNotNull { accept(it, kind) }.joinToString("").take(maxLen)

private val ActivateKeys = listOf(Key.ButtonA, Key.Enter, Key.NumPadEnter, Key.DirectionCenter)

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun ControllerField(
    value: String,
    onValueChange: (String) -> Unit,
    title: String,
    kind: KbKind,
    maxLen: Int,
    modifier: Modifier = Modifier,
    centered: Boolean = true,
    placeholder: String = "",
    // A keyboard comes up as soon as the box appears (a dialog that is only a text box): Android's
    // after a touch, the app's after a controller.
    openOnStart: Boolean = false,
    // Keyboard closed: true = Done/Start, false = B / dismissed.
    onClosed: ((accepted: Boolean) -> Unit)? = null,
    // Move the page so the box stays above the keyboard (off inside dialogs, which Android moves).
    keepVisible: Boolean = true,
    link: FieldLink? = null,
    // The box was typed full: the keyboard closes here and this decides what comes next.
    onFull: ((KbMode?) -> Unit)? = null,
) {
    val inputMode = LocalInputModeManager.current
    var padOpen by remember { mutableStateOf(false) }
    var systemActive by remember { mutableStateOf(false) }
    val boxFocus = remember { FocusRequester() }
    val textFocus = remember { FocusRequester() }
    val softKeyboard = LocalSoftwareKeyboardController.current
    val scope = rememberCoroutineScope()
    var textFocused by remember { mutableStateOf(false) }
    val lift = if (keepVisible) LocalKeyboardLift.current else null
    // Keys can arrive faster than the caller redraws with the new value; keep our own latest copy
    // so a quick burst of typing or deleting never works from stale text.
    val latest = remember { TextHolder(value) }
    latest.text = value
    var fieldValue by remember { mutableStateOf(TextFieldValue(value, TextRange(value.length))) }
    if (fieldValue.text != value) fieldValue = TextFieldValue(value, TextRange(value.length))

    fun mode(): KbMode? = if (padOpen) KbMode.Pad else if (systemActive) KbMode.System else null
    fun open(mode: KbMode?) {
        when (mode) {
            KbMode.Pad -> padOpen = true
            KbMode.System -> systemActive = true
            null -> runCatching { boxFocus.requestFocus() }
        }
    }
    link?.open = ::open
    fun change(next: String) {
        val wasFull = latest.text.length >= maxLen
        latest.text = next
        onValueChange(next)
        if (onFull != null && !wasFull && next.length >= maxLen) {
            val mode = mode()
            padOpen = false
            // After the keyboard has closed: closing it hands focus back to this box, which would
            // undo whatever the next step focuses.
            scope.launch {
                delay(150)
                onFull(mode)
            }
        }
    }

    LaunchedEffect(Unit) {
        if (!openOnStart) return@LaunchedEffect
        if (inputMode.inputMode == InputMode.Touch) systemActive = true else padOpen = true
    }
    // Android's keyboard: focus the text field once it can take focus (a dialog's window needs a
    // moment), then show the keyboard.
    LaunchedEffect(systemActive) {
        if (!systemActive) return@LaunchedEffect
        for (attempt in 1..20) {
            delay(50)
            runCatching { textFocus.requestFocus() }
            if (textFocused) break
        }
        softKeyboard?.show()
    }
    // Swiping Android's keyboard away (or Back) ends typing in this box; focus stays on the box
    // unless something else already took it.
    val imeVisible = WindowInsets.isImeVisible
    var imeSeen by remember { mutableStateOf(false) }
    LaunchedEffect(imeVisible, systemActive) {
        if (!systemActive) imeSeen = false
        else if (imeVisible) imeSeen = true
        else if (imeSeen) {
            systemActive = false
            if (textFocused) runCatching { boxFocus.requestFocus() }
        }
    }
    val typing = padOpen || systemActive
    val boxBottom = remember { IntArray(1) }
    DisposableEffect(typing, lift) {
        if (typing && lift != null) lift.fieldBottom = boxBottom[0]
        onDispose { if (typing && lift != null && lift.fieldBottom == boxBottom[0]) lift.fieldBottom = 0 }
    }

    val shape = RoundedCornerShape(12f.cv)
    Box(
        modifier
            .fillMaxWidth()
            .heightIn(min = 60f.cv)
            .clip(shape)
            .background(RemoteLinkColors.SettingsRowBg)
            .border(1f.cv, RemoteLinkColors.PanelBorder, shape)
            .onGloballyPositioned { coords ->
                boxBottom[0] =
                    (coords.positionInWindow().y + coords.size.height).roundToInt() +
                        (lift?.offset ?: 0)
                if (lift != null && typing) lift.fieldBottom = boxBottom[0]
            }
            .focusRequester(boxFocus)
            .onKeyEvent { e ->
                // A controller (or Enter) opens the app's keyboard.
                if (e.key in ActivateKeys) {
                    if (e.type == KeyEventType.KeyUp) padOpen = true
                    return@onKeyEvent true
                }
                // Physical keyboard typing straight into the focused box.
                if (e.type != KeyEventType.KeyDown) return@onKeyEvent false
                if (e.key == Key.Backspace) {
                    if (latest.text.isNotEmpty()) change(latest.text.dropLast(1))
                    return@onKeyEvent true
                }
                val typed = accept(e.utf16CodePoint.toChar(), kind)
                if (typed != null && (e.utf16CodePoint > 32 || (kind == KbKind.Text && typed == ' '))) {
                    if (latest.text.length < maxLen) change(latest.text + typed)
                    true
                } else false
            }
            .focusRing(shape)
            .focusable()
            // A touch opens Android's keyboard.
            .pointerInput(Unit) { detectTapGestures(onTap = { systemActive = true }) }
            .padding(horizontal = 16f.cv, vertical = 8f.cv),
        contentAlignment = if (centered) Alignment.Center else Alignment.CenterStart,
    ) {
        val textStyle =
            TextStyle(
                color = RemoteLinkColors.TextPrimary,
                fontFamily = Baloo2,
                fontWeight = FontWeight.ExtraBold,
                fontSize = 30f.cvSp,
                textAlign = if (centered) TextAlign.Center else TextAlign.Start)
        if (systemActive) {
            BasicTextField(
                value = fieldValue,
                onValueChange = { edited ->
                    val text = filter(edited.text, kind, maxLen)
                    fieldValue = TextFieldValue(text, TextRange(text.length))
                    if (text != latest.text) change(text)
                },
                modifier =
                    Modifier.fillMaxWidth().focusRequester(textFocus).onFocusChanged {
                        // Only a box that had focus and lost it is left (the first report is
                        // "not focused" before the focus request lands).
                        val left = textFocused && !it.isFocused
                        textFocused = it.isFocused
                        if (left) systemActive = false
                    },
                textStyle = textStyle,
                singleLine = true,
                cursorBrush = SolidColor(Color.White),
                keyboardOptions =
                    KeyboardOptions(
                        capitalization =
                            when (kind) {
                                KbKind.Code -> KeyboardCapitalization.Characters
                                KbKind.Address -> KeyboardCapitalization.None
                                KbKind.Text -> KeyboardCapitalization.Sentences
                            },
                        autoCorrect = false,
                        keyboardType =
                            when (kind) {
                                KbKind.Code -> KeyboardType.Ascii
                                KbKind.Address -> KeyboardType.Uri
                                KbKind.Text -> KeyboardType.Text
                            },
                        imeAction = if (onFull != null) ImeAction.Next else ImeAction.Done),
                keyboardActions =
                    KeyboardActions(
                        onAny = {
                            systemActive = false
                            softKeyboard?.hide()
                            runCatching { boxFocus.requestFocus() }
                            onClosed?.invoke(true)
                        }),
            )
        } else {
            val empty = value.isEmpty()
            Text(
                if (empty) placeholder.ifEmpty { " " } else value,
                style = textStyle,
                color = if (empty) RemoteLinkColors.TextMuted else RemoteLinkColors.TextPrimary,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
        }
    }
    if (padOpen)
        GamepadKeyboard(
            title,
            value,
            kind,
            maxLen,
            onChange = ::change,
            onHeight = { if (lift != null) lift.padHeight = it }) { accepted ->
                padOpen = false
                lift?.padHeight = 0
                runCatching { boxFocus.requestFocus() }
                onClosed?.invoke(accepted)
            }
}

private class TextHolder(var text: String)

@Composable
private fun GamepadKeyboard(
    title: String,
    value: String,
    kind: KbKind,
    maxLen: Int,
    onChange: (String) -> Unit,
    onHeight: (Int) -> Unit,
    onClose: (accepted: Boolean) -> Unit
) {
    DisposableEffect(Unit) { onDispose { onHeight(0) } }
    var shift by remember { mutableStateOf(false) }
    val latest = remember { TextHolder(value) }
    latest.text = value
    val first = remember { FocusRequester() }
    // The key is attached a moment after composition; asking too early throws (it crashed when
    // opened straight from a dialog).
    LaunchedEffect(Unit) {
        delay(80)
        runCatching { first.requestFocus() }
    }

    fun type(c: Char) {
        val shown = if (kind != KbKind.Code && !shift && c.isLetter()) c.lowercaseChar() else c
        val typed = accept(shown, kind) ?: return
        if (latest.text.length < maxLen) {
            latest.text += typed
            onChange(latest.text)
        }
    }
    fun delete() {
        if (latest.text.isEmpty()) return
        latest.text = latest.text.dropLast(1)
        onChange(latest.text)
    }

    // Holding delete repeats like a computer's backspace: one delete at once, then after a pause a
    // steady, not-too-fast repeat.
    val scope = rememberCoroutineScope()
    var repeater by remember { mutableStateOf<Job?>(null) }
    fun startDelete() {
        if (repeater?.isActive == true) return
        repeater = scope.launch {
            delete()
            delay(450)
            while (true) {
                delete()
                delay(90)
            }
        }
    }
    fun stopDelete() {
        repeater?.cancel()
        repeater = null
    }

    // Its own window, full screen width, stuck to the bottom: the panel is centred on the screen
    // whatever the app's insets.
    Dialog(
        onDismissRequest = { onClose(false) },
        properties =
            DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
            val view = LocalView.current
            // Hidden until the window has been moved to the bottom and resized, so it never jumps
            // or animates in.
            var ready by remember { mutableStateOf(false) }
            SideEffect {
                if (ready) return@SideEffect
                (view.parent as? DialogWindowProvider)?.window?.let { w ->
                    w.setGravity(Gravity.BOTTOM)
                    w.setLayout(
                        ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
                    w.setDimAmount(0f)
                    w.setWindowAnimations(0)
                    w.addFlags(WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS)
                    if (Build.VERSION.SDK_INT >= 28)
                        w.attributes =
                            w.attributes.also {
                                it.layoutInDisplayCutoutMode =
                                    WindowManager.LayoutParams
                                        .LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
                            }
                    WindowCompat.setDecorFitsSystemWindows(w, false)
                    // Bars stay hidden until a swipe from the edge; a plain touch near the bottom
                    // must not start the system gesture.
                    WindowInsetsControllerCompat(w, view).let {
                        it.systemBarsBehavior =
                            WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
                        it.hide(WindowInsetsCompat.Type.systemBars())
                    }
                }
                ready = true
            }
            Box(
                Modifier.fillMaxWidth().alpha(if (ready) 1f else 0f),
                contentAlignment = Alignment.BottomCenter) {
                    // Full screen width at the bottom, like a system keyboard.
                    Column(
                        Modifier.fillMaxWidth()
                            .onSizeChanged { onHeight(it.height) }
                            .clip(RoundedCornerShape(topStart = 16f.cv, topEnd = 16f.cv))
                            .background(Color(0xFA0E1530))
                            .border(
                                1.5f.cv,
                                RemoteLinkColors.PanelBorder,
                                RoundedCornerShape(topStart = 16f.cv, topEnd = 16f.cv))
                            .onPreviewKeyEvent { e ->
                                // A physical keyboard types straight in while this is open.
                                if (e.type == KeyEventType.KeyDown) {
                                    if (e.key == Key.Backspace) {
                                        delete()
                                        return@onPreviewKeyEvent true
                                    }
                                    val c = e.utf16CodePoint
                                    if (c > 32 || (c == 32 && kind == KbKind.Text)) {
                                        val typed = accept(c.toChar(), kind)
                                        if (typed != null && latest.text.length < maxLen) {
                                            latest.text += typed
                                            onChange(latest.text)
                                        }
                                        if (typed != null) return@onPreviewKeyEvent true
                                    }
                                }
                                if (e.key == Key.ButtonX) { // held X = held backspace
                                    if (e.type == KeyEventType.KeyDown) startDelete()
                                    else if (e.type == KeyEventType.KeyUp) stopDelete()
                                    return@onPreviewKeyEvent true
                                }
                                if (e.type != KeyEventType.KeyUp)
                                    return@onPreviewKeyEvent e.key in
                                        listOf(Key.ButtonB, Key.ButtonY, Key.ButtonStart)
                                when (e.key) {
                                    Key.ButtonB -> {
                                        onClose(false)
                                        true
                                    }
                                    Key.ButtonStart -> {
                                        onClose(true)
                                        true
                                    }
                                    Key.ButtonY -> {
                                        if (kind != KbKind.Code) shift = !shift
                                        true
                                    }
                                    else -> false
                                }
                            }
                            .padding(
                                start = 12f.cv,
                                end = 12f.cv,
                                top = 8f.cv,
                                bottom = 26f.cv), // bottom: keep the keys out of the system-gesture
                        // strip
                        verticalArrangement = Arrangement.spacedBy(6f.cv),
                    ) {
                        // Split layout, like a foldable's keyboard: a half under each thumb, with
                        // the echo of what has been typed
                        // (the keyboard covers the field itself) and Done in the gap between them.
                        val leftRows = buildList {
                            add("12345")
                            add("QWERT")
                            add("ASDFG")
                            add("ZXCV")
                            if (kind == KbKind.Address) add(".:/-_")
                            if (kind == KbKind.Text) add(TextLeftSymbols)
                        }
                        val rightRows = buildList {
                            add("67890")
                            add("YUIOP")
                            add("HJKL")
                            add("BNM")
                            if (kind == KbKind.Address) add("?=&#@")
                            if (kind == KbKind.Text) add(TextRightSymbols)
                        }

                        @Composable
                        fun half(rows: List<String>, left: Boolean, modifier: Modifier) {
                            Column(modifier, verticalArrangement = Arrangement.spacedBy(6f.cv)) {
                                rows.forEachIndexed { r, chars ->
                                    Row(
                                        Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.spacedBy(6f.cv)) {
                                            var used = 0
                                            if (left && r == 3) {
                                                if (kind != KbKind.Code)
                                                    KbKey(
                                                        "Shift",
                                                        Modifier.weight(1f),
                                                        highlighted = shift) {
                                                            shift = !shift
                                                        }
                                                else Spacer(Modifier.weight(1f))
                                                used++
                                            }
                                            chars.forEachIndexed { i, ch ->
                                                val label =
                                                    if (kind != KbKind.Code &&
                                                        !shift &&
                                                        ch.isLetter())
                                                        ch.lowercaseChar()
                                                    else ch
                                                KbKey(
                                                    if (ch == ' ') "Space" else label.toString(),
                                                    Modifier.weight(1f)
                                                        .then(
                                                            if (left && r == 0 && i == 0)
                                                                Modifier.focusRequester(first)
                                                            else Modifier)) {
                                                        type(ch)
                                                    }
                                                used++
                                            }
                                            if (!left && r == 3) {
                                                HoldKey(
                                                    "Delete",
                                                    Modifier.weight(1f),
                                                    onStart = ::startDelete,
                                                    onStop = ::stopDelete)
                                                KbKey("Done", Modifier.weight(1f), accent = true) {
                                                    onClose(true)
                                                }
                                                used += 2
                                            }
                                            repeat(5 - used) { Spacer(Modifier.weight(1f)) }
                                        }
                                }
                            }
                        }

                        val gridHeight = (leftRows.size * 48f + (leftRows.size - 1) * 6f).cv
                        Row(
                            Modifier.fillMaxWidth().height(gridHeight),
                            horizontalArrangement = Arrangement.spacedBy(14f.cv)) {
                                half(leftRows, true, Modifier.weight(1f))
                                // The gap between the halves: a display of what has been typed, and
                                // the button hints.
                                Column(
                                    Modifier.weight(.62f).fillMaxHeight(),
                                    verticalArrangement = Arrangement.spacedBy(8f.cv)) {
                                        Box(
                                            Modifier.weight(1f)
                                                .fillMaxWidth()
                                                .clip(RoundedCornerShape(12f.cv))
                                                .background(RemoteLinkColors.SettingsRowBg)
                                                .border(
                                                    1f.cv,
                                                    RemoteLinkColors.PanelBorder,
                                                    RoundedCornerShape(12f.cv))
                                                .padding(horizontal = 12f.cv, vertical = 8f.cv),
                                        ) {
                                            Row(
                                                Modifier.align(Alignment.TopStart).fillMaxWidth(),
                                                horizontalArrangement = Arrangement.SpaceBetween) {
                                                    Text(
                                                        title,
                                                        color = RemoteLinkColors.TextMuted,
                                                        fontFamily = Baloo2,
                                                        fontWeight = FontWeight.ExtraBold,
                                                        fontSize = 20f.cvSp,
                                                        maxLines = 1)
                                                    Text(
                                                        "${value.length}/$maxLen",
                                                        color = RemoteLinkColors.TextMuted,
                                                        fontFamily = Baloo2,
                                                        fontWeight = FontWeight.SemiBold,
                                                        fontSize = 18f.cvSp,
                                                        maxLines = 1)
                                                }
                                            Text(
                                                value + "_",
                                                color = Color.White,
                                                fontFamily = Baloo2,
                                                fontWeight = FontWeight.ExtraBold,
                                                fontSize = 38f.cvSp,
                                                textAlign = TextAlign.Center,
                                                maxLines = 2,
                                                overflow = TextOverflow.Ellipsis,
                                                modifier =
                                                    Modifier.align(Alignment.Center)
                                                        .padding(top = 14f.cv))
                                        }
                                        Row(
                                            Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.SpaceEvenly) {
                                                PadHint(PadButton.South, "type", big = true)
                                                PadHint(PadButton.West, "delete", big = true)
                                            }
                                        Row(
                                            Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.SpaceEvenly) {
                                                if (kind != KbKind.Code)
                                                    PadHint(PadButton.North, "shift", big = true)
                                                PadHint(PadButton.East, "close", big = true)
                                            }
                                    }
                                half(rightRows, false, Modifier.weight(1f))
                            }
                    }
                }
        }
}

@Composable
private fun KbKey(
    label: String,
    modifier: Modifier,
    highlighted: Boolean = false,
    accent: Boolean = false,
    onClick: () -> Unit
) {
    val shape = RoundedCornerShape(10f.cv)
    Box(
        modifier
            .height(48f.cv)
            .clip(shape)
            .background(
                if (accent) RemoteLinkColors.ButtonBlue
                else if (highlighted) Color(0xFF2E5FC4) else Color(0xFF1B2547))
            .navClickable(shape, onClick = onClick),
        contentAlignment = Alignment.Center,
    ) {
        Text(
            label,
            color = Color.White,
            fontFamily = Baloo2,
            fontWeight = FontWeight.ExtraBold,
            fontSize = 22f.cvSp,
            maxLines = 1)
    }
}

// A key that acts when pressed and keeps acting while held (touch, or A / Enter on a focused key).
@Composable
private fun HoldKey(label: String, modifier: Modifier, onStart: () -> Unit, onStop: () -> Unit) {
    val shape = RoundedCornerShape(10f.cv)
    var held by remember { mutableStateOf(false) }
    Box(
        modifier
            .height(48f.cv)
            .clip(shape)
            .background(Color(0xFF1B2547))
            .onKeyEvent { e ->
                if (e.key !in listOf(Key.ButtonA, Key.Enter, Key.NumPadEnter, Key.DirectionCenter))
                    return@onKeyEvent false
                if (e.type == KeyEventType.KeyDown && !held) {
                    held = true
                    onStart()
                } else if (e.type == KeyEventType.KeyUp) {
                    held = false
                    onStop()
                }
                true
            }
            .focusRing(shape)
            .focusable()
            .pointerInput(Unit) {
                detectTapGestures(
                    onPress = {
                        onStart()
                        tryAwaitRelease()
                        onStop()
                    })
            },
        contentAlignment = Alignment.Center,
    ) {
        Text(
            label,
            color = Color.White,
            fontFamily = Baloo2,
            fontWeight = FontWeight.ExtraBold,
            fontSize = 22f.cvSp,
            maxLines = 1)
    }
}
