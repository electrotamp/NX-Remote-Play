using ImGuiNET;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace NxRemotePlay.Client.GUI;

// Text entry. A controller works like the Android app (ui/GamepadKeyboard.kt): A on a text box opens the app's own keyboard, at the
// bottom of the window in two halves with the text typed so far between them. A keyboard and mouse type straight into the box: click
// it (its text is selected, so the first character replaces it), type, Backspace, Ctrl+V pastes, Esc leaves it.
//   controller: D-pad moves, A types, X deletes (hold repeats), Y = shift, Start = done, B = close
// Every change is applied at once. A box that fills up passes on to the next box (Join: Session ID, then Password, then Join).
// Sizes are on the 1280x720 design grid. The Android app has the Code and Address kinds; Text, Number and Path are the desktop
// settings' extra kinds (a nickname, a port, a file path) on the same layout.
internal enum KbKind { Code, Address, Text, Number, Path }

// What each kind of text box accepts.
internal static class TextEntry
{
    const string AddressSymbols = ".:/-_?=&#@%+~";

    internal static char? Accept(char c, KbKind kind) => kind switch
    {
        KbKind.Code => c < 128 && char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : null,
        KbKind.Address => c < 128 && (char.IsLetterOrDigit(c) || AddressSymbols.Contains(c)) ? c : null,
        KbKind.Number => c is >= '0' and <= '9' ? c : null,
        _ => c >= 32 && !char.IsControl(c) ? c : null,   // text and paths: any printable character from a keyboard
    };

    // The value with the accepted characters of `text` added, up to `max` characters.
    internal static string Typed(string text, string value, KbKind kind, int max)
    {
        var result = new StringBuilder(value);
        foreach (char c in text)
            if (Accept(c, kind) is { } accepted && result.Length < max) result.Append(accepted);
        return result.ToString();
    }
}

internal sealed partial class DesktopView
{
    // One text box's value and rules, shared by the box, the keyboard and the next box in line.
    sealed class FieldSpec
    {
        internal required string Id, Title;
        internal required Func<string> Get;            // always the live value
        internal required Action<string> Set;
        internal required KbKind Kind;
        internal required int Max;
        internal Func<bool> Masked = () => false;
        internal Action? Next;                          // when the box fills up
    }

    FieldSpec kbSpec = new() { Id = "", Title = "", Get = () => "", Set = _ => { }, Kind = KbKind.Code, Max = 0 };
    bool kbOpenRequest, kbCloseRequest, kbShift, kbShown, kbSelectAll;
    Action<bool>? kbClosed;                   // true = Done / Start, false = closed without it
    bool kbDeleteWasHeld;                     // delete repeats while held: once at once, then after a pause a steady repeat
    double kbDeleteNext;
    string activeField = "";                  // the box a keyboard and mouse are typing into
    bool activeSelectAll, joinHighlight, padMode;   // padMode: the last thing used was a controller
    bool kbBackRequest, editShown, padYWas, padStartWas;
    double lastPadSeen;

    // The Android palette: boxes, keys and the keyboard panel.
    static readonly uint FieldFill = Color(.071f, .110f, .220f, .96f), FieldBorder = Color(.400f, .478f, .671f, .45f),
        KeyboardFill = Color(.055f, .082f, .188f, .98f), KeyFill = Color(.106f, .145f, .278f), KeyShifted = Color(.180f, .373f, .769f),
        KeyAccent = Color(.078f, .431f, .961f), TextMuted = Color(.549f, .600f, .698f), TextSubtle = Color(.722f, .780f, .922f),
        JoinPanelFill = Color(.098f, .122f, .231f, .94f), FocusRing = Color(.42f, .76f, 1f);

    void OpenKeyboard(FieldSpec spec, Action<bool>? closed = null, bool selectAll = false)
    {
        (kbSpec, kbClosed, kbShift, kbSelectAll, kbOpenRequest) = (spec, closed, false, selectAll, true);
    }

    // Hides the keyboard if it is showing (the next Osk() call, which is inside its popup, closes it).
    void CloseKeyboard() => kbCloseRequest = true;

    // Moves on to a box: the keyboard follows if it is up, otherwise the box starts taking typing. Its text is selected so the first
    // character replaces it.
    void GoTo(FieldSpec spec)
    {
        joinHighlight = false;
        bool selectAll = spec.Get().Length > 0;
        if (kbShown) (kbSpec, kbShift, kbSelectAll) = (spec, false, selectAll);
        else if (!padMode) (activeField, activeSelectAll) = (spec.Id, selectAll);
    }

    // What a physical keyboard did this frame: the characters typed (or pasted with Ctrl+V) and whether Backspace was pressed.
    (string Text, bool Backspace) ReadPhysicalKeyboard()
    {
        if (physicalReadFrame == drawFrame) return ("", false);   // a character goes to one box only: the next box must not get it too
        var queue = ImGui.GetIO().InputQueueCharacters;
        var typed = new StringBuilder();
        for (int i = 0; i < queue.Size; i++) typed.Append((char)queue[i]);
        if (ImGui.IsKeyDown(ImGuiKey.ModCtrl) && ImGui.IsKeyPressed(ImGuiKey.V, false)) typed.Append(ImGui.GetClipboardText() ?? "");
        bool backspace = ImGui.IsKeyPressed(ImGuiKey.Backspace);
        if (typed.Length > 0 || backspace) physicalReadFrame = drawFrame;
        return (typed.ToString(), backspace);
    }
    int physicalReadFrame = -1;

    // One edit to a box. With the whole text selected, the first character (or Backspace) replaces it. A box that has just filled
    // up moves on to the next one.
    void ApplyEdit(FieldSpec spec, string typed, bool backspace, ref bool selectAll)
    {
        string before = spec.Get(), value = before;
        if (selectAll && (backspace || TextEntry.Typed(typed, "", spec.Kind, spec.Max).Length > 0)) { value = ""; selectAll = false; }
        else if (backspace && value.Length > 0) value = value[..^1];
        if (!backspace) value = TextEntry.Typed(typed, value, spec.Kind, spec.Max);
        if (value != before) spec.Set(value);
        if (!backspace && value != before && value.Length == spec.Max) spec.Next?.Invoke();
    }

    // The end of the text that fits the width: a long value shows the part being typed.
    string TailThatFits(string text, float size, bool bold, float width)
    {
        while (text.Length > 1 && Measure(text, size, bold).X > width) text = text[1..];
        return text;
    }

    // Whether a controller or a keyboard and mouse is being used right now (it decides if a text box opens the on-screen keyboard).
    // The controller reaches the interface as arrow, Space and Enter keys, so only its own handler can tell it from a keyboard.
    bool padModeStarted;
    void UpdatePadMode()
    {
        // moving the focus on from Join (D-pad, stick, arrows, Tab) hands the highlight to whatever the focus lands on
        if (joinHighlight && (ImGui.IsKeyPressed(ImGuiKey.UpArrow, false) || ImGui.IsKeyPressed(ImGuiKey.DownArrow, false)
            || ImGui.IsKeyPressed(ImGuiKey.LeftArrow, false) || ImGui.IsKeyPressed(ImGuiKey.RightArrow, false) || ImGui.IsKeyPressed(ImGuiKey.Tab, false)))
            joinHighlight = false;
        if (!padModeStarted)
        {
            padModeStarted = true;
            padMode = Program.Options.ControllerInput && Owner.Pads is { ActiveName.Length: > 0 };
        }
        if (activeField.Length > 0 && (ImGui.IsKeyPressed(ImGuiKey.Tab, false) || ImGui.IsKeyPressed(ImGuiKey.UpArrow, false) || ImGui.IsKeyPressed(ImGuiKey.DownArrow, false)))
            activeField = "";   // moving the focus on: only one box may look selected
        if (Owner.Pads is { } pads && pads.LastAction > lastPadSeen) { lastPadSeen = pads.LastAction; padMode = true; return; }
        var io = ImGui.GetIO();
        if (io.MouseDelta != Vector2.Zero || ImGui.IsMouseClicked(ImGuiMouseButton.Left) || io.InputQueueCharacters.Size > 0
            || ImGui.IsKeyPressed(ImGuiKey.Escape, false) || ImGui.IsKeyPressed(ImGuiKey.Tab, false))
            padMode = false;
    }

    // One text box (design coordinates, 60 high). A controller's A opens the keyboard; a click lets the keyboard type into it.
    void InputField(FieldSpec spec, float x, float y, float width, bool centered = true, string placeholder = "", bool focusFirst = false)
    {
        const float height = 60, padding = 16;
        ImGui.SetCursorScreenPos(At(x, y));
        TakeFocusIfPending(focusFirst);
        bool pressed = ImGui.InvisibleButton("##" + spec.Id, new Vector2(width, height) * scale);
        pressed |= PadPressed(ImGui.IsItemFocused());
        if (focusFirst) ImGui.SetItemDefaultFocus();
        bool focused = ImGui.IsItemFocused(), hovered = ImGui.IsItemHovered();
        bool keyboardUp = kbShown, active = activeField == spec.Id && !keyboardUp;
        if (pressed)
        {
            joinHighlight = false;
            if (padMode && !ImGui.IsMouseReleased(ImGuiMouseButton.Left)) OpenKeyboard(spec);   // A on the box
            else if (!active) (activeField, activeSelectAll, active) = (spec.Id, spec.Get().Length > 0, true);
        }
        if (!keyboardUp && (active || focused && ImGui.GetIO().NavVisible && !padMode))
        {
            var (text, backspace) = ReadPhysicalKeyboard();
            if (text.Length > 0 || backspace)
            {
                if (!active) (activeField, activeSelectAll, active) = (spec.Id, spec.Get().Length > 0, true);
                joinHighlight = false;
                ApplyEdit(spec, text, backspace, ref activeSelectAll);
            }
        }
        if (active && (ImGui.IsKeyPressed(ImGuiKey.Escape, false) || ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !hovered)) { activeField = ""; active = false; }
        if (active && !pressed && (ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false)) && spec.Get().Length == spec.Max) spec.Next?.Invoke();

        string value = spec.Get();
        bool ring = active || focused && FocusRingOn && activeField.Length == 0 && !joinHighlight;
        draw.AddRectFilled(At(x, y), At(x + width, y + height), Highlighted(hovered, ring) || active ? Color(.095f, .140f, .260f, .98f) : FieldFill, 12 * scale);
        draw.AddRect(At(x, y), At(x + width, y + height), FieldBorder, 12 * scale, ImDrawFlags.RoundCornersAll, 1 * scale);
        if (ring) draw.AddRect(At(x - 2, y - 2), At(x + width + 2, y + height + 2), FocusRing, 14 * scale, ImDrawFlags.RoundCornersAll, 2.4f * scale);
        bool empty = value.Length == 0;
        string shown = empty ? placeholder : spec.Masked() ? new string('•', value.Length) : value;
        shown = TailThatFits(shown, 30, true, width - 2 * padding);
        var measured = Measure(shown, 30, true);
        float textX = centered ? x + (width - measured.X) / 2 : x + padding, textY = y + (height - measured.Y) / 2;
        if (active && activeSelectAll && !empty) draw.AddRectFilled(At(textX - 6, textY), At(textX + measured.X + 6, textY + measured.Y), Color(.12f, .50f, .95f, .55f), 6 * scale);
        Text(shown, textX, textY, 30, true, empty ? TextMuted : White);
        if (active && !activeSelectAll && ((int)(ImGui.GetTime() * 2) & 1) == 0)
        {
            float caret = textX + (empty ? 0 : measured.X) + 3;
            draw.AddRectFilled(At(caret, y + 12), At(caret + 2.5f, y + height - 12), White);
        }
    }

    void Field(string label, FieldSpec spec, float x, float y, float width, bool focusFirst = false)
    {
        CenterText(label.ToUpperInvariant(), x, y, width, 28, true, TextMuted);
        InputField(spec, x, y + Measure("Ag", 28, true).Y + 8, width, focusFirst: focusFirst);
    }

    // ---- settings edit card: a title, the text box, Save and Cancel. The keyboard comes up with it; Done saves, B closes both. ----
    string editPlaceholder = "";
    KbKind editKind = KbKind.Address;
    int editMax = 64;
    bool editKeyboardPending, editSave, editClose;

    void EditPopup()
    {
        var size = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowPos(Vector2.Zero); ImGui.SetNextWindowSize(size);
        ImGui.PushStyleColor(ImGuiCol.PopupBg, new Vector4(0, 0, 0, 0));
        ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 0); ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        bool open = ImGui.BeginPopupModal("Edit setting", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoScrollbar);
        ImGui.PopStyleVar(2); ImGui.PopStyleColor();
        if (!open) { editShown = false; Osk(); return; }
        editShown = true;
        var saved = draw; draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(Vector2.Zero, size, Color(0, 0, 0, .45f));   // the dialog's own scrim: the keyboard above it dims nothing
        draw.AddRectFilled(At(240, 60), At(1040, 350), Color(.06f, .09f, .17f, .985f), 30 * scale);
        draw.AddRect(At(240, 60), At(1040, 350), Color(.30f, .45f, .72f, .7f), 30 * scale, ImDrawFlags.RoundCornersAll, 2 * scale);
        Text(editLabel, 282, 88, 30, true);
        var spec = new FieldSpec { Id = "edit", Title = editLabel, Get = () => editValue, Set = value => editValue = value, Kind = editKind, Max = editMax };
        if (editKeyboardPending)
        {
            // With a controller the keyboard comes up with the dialog (Done saves, B closes both); with a keyboard and mouse the box takes typing.
            editKeyboardPending = false;
            if (padMode) OpenKeyboard(spec, accepted => { if (accepted) editSave = true; else editClose = true; });
            else (activeField, activeSelectAll) = (spec.Id, editValue.Length > 0);
        }
        InputField(spec, 282, 146, 716, centered: false, placeholder: editPlaceholder);
        if (error.StartsWith("Invalid setting", StringComparison.Ordinal)) Text(error, 282, 220, 21, false, Color(1, .65f, .59f));
        bool keyboardOpen = kbShown;
        bool typing = activeField == spec.Id && !keyboardOpen;
        if (Button("Save", 282, 262, 220, 62, 30, true, primary: padMode) || editSave || typing && (ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false)))
        {
            editSave = false;
            try { applyEdit?.Invoke(editValue); SaveSettings(); error = ""; editClose = true; }
            catch (Exception ex) { error = "Invalid setting: " + ex.Message; }
        }
        if (Button("Cancel", 522, 262, 200, 62, 30)) editClose = true;
        if (!keyboardOpen && !typing && ImGui.IsKeyPressed(ImGuiKey.Escape)) editClose = true;
        Osk();
        if (editClose) { editClose = false; error = ""; ImGui.CloseCurrentPopup(); }
        draw = saved;
        ImGui.EndPopup();
    }

    // ---- the keyboard ----
    const float KeyHeight = 48, KeyLabelSize = 44, KeyGap = 6, KeyboardSideGap = 12, HalfGap = 14, MiddleWeight = .62f;

    bool Shiftable => kbSpec.Kind is KbKind.Address or KbKind.Text or KbKind.Path;

    static string[] Keys(string characters)
    {
        var keys = new string[characters.Length];
        for (int i = 0; i < keys.Length; i++) keys[i] = characters[i].ToString();
        return keys;
    }

    void KeyboardRows(out List<string[]> left, out List<string[]> right)
    {
        left = new() { Keys("12345"), Keys("QWERT"), Keys("ASDFG"), Keys("ZXCV") };
        right = new() { Keys("67890"), Keys("YUIOP"), Keys("HJKL"), Keys("BNM") };
        switch (kbSpec.Kind)
        {
            case KbKind.Address: left.Add(Keys(".:/-_")); right.Add(Keys("?=&#@")); break;
            case KbKind.Text: left.Add(new[] { ".", "-", "_", "'", "Space" }); right.Add(Keys("?!&@#")); break;
            case KbKind.Path: left.Add(new[] { ".", ":", "/", "\\", "-" }); right.Add(new[] { "_", "(", ")", "~", "Space" }); break;
            case KbKind.Number: left = new() { Keys("12345") }; right = new() { Keys("67890") }; break;
        }
    }

    void KeyboardType(string key) => ApplyEdit(kbSpec, key == "Space" ? " " : key, false, ref kbSelectAll);

    void KeyboardDelete() => ApplyEdit(kbSpec, "", true, ref kbSelectAll);

    void KeyboardClose(bool accepted)
    {
        kbShown = false;
        ImGui.CloseCurrentPopup();
        var callback = kbClosed; kbClosed = null;
        callback?.Invoke(accepted);
    }

    bool KeyboardKey(string label, float x, float y, float width, bool shifted = false, bool accent = false, bool first = false)
    {
        ImGui.SetCursorScreenPos(At(x, y));
        bool pressed = ImGui.InvisibleButton(label + "##kb" + x + "," + y, new Vector2(width, KeyHeight) * scale);
        pressed |= PadPressed(ImGui.IsItemFocused());
        if (first) ImGui.SetItemDefaultFocus();
        bool hot = ImGui.IsItemHovered(), focused = ImGui.IsItemFocused();
        var fill = accent ? KeyAccent : shifted ? KeyShifted : KeyFill;
        var rect = (At(x, y), At(x + width, y + KeyHeight));
        draw.AddRectFilled(rect.Item1, rect.Item2, fill, 10 * scale);
        if (hot) draw.AddRectFilled(rect.Item1, rect.Item2, Color(1, 1, 1, .10f), 10 * scale);
        if (focused) draw.AddRect(rect.Item1 - new Vector2(2 * scale), rect.Item2 + new Vector2(2 * scale), FocusRing, 12 * scale, ImDrawFlags.RoundCornersAll, 2.4f * scale);
        KeyLabel(label, x, y, width);
        return pressed;
    }

    // A key's label: twice the Android size for a letter or digit; a word (Shift, Delete, Space, Done) shrinks until it fits the key.
    void KeyLabel(string label, float x, float y, float width)
    {
        float size = FitSize(label, KeyLabelSize, width - 14);
        CenterText(label, x, y + (KeyHeight - Measure(label, size, true).Y) / 2, width, size, true);
    }

    // A key that acts when pressed and keeps acting while it is held: once at once, then after a pause a steady repeat.
    bool HoldKey(string label, float x, float y, float width)
    {
        ImGui.SetCursorScreenPos(At(x, y));
        ImGui.InvisibleButton(label + "##kb" + x + "," + y, new Vector2(width, KeyHeight) * scale);
        bool held = ImGui.IsItemActive(), focused = ImGui.IsItemFocused(), hot = ImGui.IsItemHovered();
        var from = At(x, y); var to = At(x + width, y + KeyHeight);
        draw.AddRectFilled(from, to, KeyFill, 10 * scale);
        if (hot || held) draw.AddRectFilled(from, to, Color(1, 1, 1, .10f), 10 * scale);
        if (focused) draw.AddRect(from - new Vector2(2 * scale), to + new Vector2(2 * scale), FocusRing, 12 * scale, ImDrawFlags.RoundCornersAll, 2.4f * scale);
        KeyLabel(label, x, y, width);
        return held;
    }

    void RepeatDelete(bool held)
    {
        double now = ImGui.GetTime();
        if (held && !kbDeleteWasHeld) { KeyboardDelete(); kbDeleteNext = now + .45; }
        else if (held && now >= kbDeleteNext) { KeyboardDelete(); kbDeleteNext = now + .09; }
        kbDeleteWasHeld = held;
    }

    void PadHint(PadButton button, string text, float x, float y)
    {
        PadGlyph(button, At(x + 14, y + 14), 28 * scale);
        Text(text, x + 14 + 22, y + 14 - Measure(text, 22).Y / 2, 22, false, TextMuted);
    }

    void Osk()
    {
        if (kbOpenRequest) { ImGui.OpenPopup("OnScreenKeyboard"); kbOpenRequest = false; }
        var size = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowPos(Vector2.Zero); ImGui.SetNextWindowSize(size);
        ImGui.PushStyleColor(ImGuiCol.PopupBg, new Vector4(0, 0, 0, 0));
        ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 0); ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        bool open = ImGui.BeginPopupModal("OnScreenKeyboard", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoScrollbar);
        ImGui.PopStyleVar(2); ImGui.PopStyleColor();
        if (!open)
        {
            if (kbShown) { kbShown = false; var callback = kbClosed; kbClosed = null; callback?.Invoke(false); }   // ImGui closed it (Esc, controller B)
            return;
        }
        kbShown = true;
        var saved = draw; draw = ImGui.GetWindowDrawList();

        KeyboardRows(out var leftRows, out var rightRows);
        bool numeric = kbSpec.Kind == KbKind.Number;
        int rows = numeric ? 2 : Math.Max(leftRows.Count, rightRows.Count), actionRow = numeric ? 1 : 3;
        float gridHeight = rows * KeyHeight + (rows - 1) * KeyGap;
        float bottom = (size.Y - origin.Y) / scale, panelTop = bottom - gridHeight - 8 - 26;
        float windowLeft = -origin.X / scale, windowRight = (size.X - origin.X) / scale;
        var topLeft = At(windowLeft, panelTop); var bottomRight = At(windowRight, bottom + 40);
        draw.AddRectFilled(topLeft, bottomRight, KeyboardFill, 16 * scale, ImDrawFlags.RoundCornersTop);
        draw.AddRect(topLeft, bottomRight, FieldBorder, 16 * scale, ImDrawFlags.RoundCornersTop, 1.5f * scale);

        // keys: two halves of five, the text typed so far between them
        float inner = 1280 - 2 * KeyboardSideGap, unit = (inner - 2 * HalfGap) / (2 + MiddleWeight);
        float halfWidth = unit, middleWidth = unit * MiddleWeight, keyWidth = (halfWidth - 4 * KeyGap) / 5;
        float leftX = KeyboardSideGap, middleX = leftX + halfWidth + HalfGap, rightX = middleX + middleWidth + HalfGap, top = panelTop + 8;
        bool upper = kbSpec.Kind is KbKind.Code or KbKind.Number || kbShift;
        bool firstKey = true, deleteHeld = false;
        for (int r = 0; r < rows; r++)
        {
            float y = top + r * (KeyHeight + KeyGap);
            for (int half = 0; half < 2; half++)
            {
                var keys = (half == 0 ? leftRows : rightRows) is { } list && r < list.Count ? list[r] : Array.Empty<string>();
                float x0 = half == 0 ? leftX : rightX;
                int slot = 0;
                if (half == 0 && r == 3 && !numeric)
                {
                    if (Shiftable && KeyboardKey("Shift", x0, y, keyWidth, kbShift)) kbShift = !kbShift;
                    slot++;
                }
                foreach (string key in keys)
                {
                    string label = key.Length == 1 && char.IsLetter(key[0]) && !upper ? key.ToLowerInvariant() : key;
                    if (KeyboardKey(label, x0 + slot * (keyWidth + KeyGap), y, keyWidth, first: firstKey && half == 0 && r == 0)) KeyboardType(label);
                    firstKey = false; slot++;
                }
                if (half == 1 && r == actionRow)
                {
                    slot = numeric ? 3 : Math.Max(slot, 3);
                    deleteHeld |= HoldKey("Delete", x0 + slot * (keyWidth + KeyGap), y, keyWidth);
                    if (KeyboardKey("Done", x0 + (slot + 1) * (keyWidth + KeyGap), y, keyWidth, accent: true)) KeyboardClose(true);
                }
            }
        }

        // between the halves: the text typed so far (the keyboard covers the box itself), then the controller buttons
        float hintRows = gridHeight >= 190 ? 76 : 0;
        float echoHeight = gridHeight - hintRows;
        draw.AddRectFilled(At(middleX, top), At(middleX + middleWidth, top + echoHeight), FieldFill, 12 * scale);
        draw.AddRect(At(middleX, top), At(middleX + middleWidth, top + echoHeight), FieldBorder, 12 * scale, ImDrawFlags.RoundCornersAll, 1 * scale);
        string value = kbSpec.Get();
        string count = value.Length + "/" + kbSpec.Max;
        Text(kbSpec.Title, middleX + 12, top + 8, 20, true, TextMuted);
        Text(count, middleX + middleWidth - 12 - Measure(count, 18).X, top + 10, 18, false, TextMuted);
        string echo = (kbSpec.Masked() ? new string('•', value.Length) : value) + "_";
        var lines = EchoLines(echo, 38, middleWidth - 24, 2);
        float lineHeight = Measure("Ag", 38, true).Y, textTop = top + 14 + (echoHeight - 14 - lines.Count * lineHeight) / 2;
        if (kbSelectAll && value.Length > 0)   // the whole text is selected: the first character typed replaces it
            draw.AddRectFilled(At(middleX + 8, textTop), At(middleX + middleWidth - 8, textTop + lines.Count * lineHeight), Color(.12f, .50f, .95f, .55f), 6 * scale);
        for (int i = 0; i < lines.Count; i++) CenterText(lines[i], middleX, textTop + i * lineHeight, middleWidth, 38, true);
        if (hintRows > 0)
        {
            float hintY = top + echoHeight + 8;
            PadHint(PadButton.South, "type", middleX + 12, hintY); PadHint(PadButton.West, "delete", middleX + middleWidth / 2 + 4, hintY);
            if (Shiftable) PadHint(PadButton.North, "shift", middleX + 12, hintY + 34);
            PadHint(PadButton.East, "close", middleX + middleWidth / 2 + 4, hintY + 34);
        }

        // keyboard and controller shortcuts, and a click above the keyboard closes it
        var (physicalText, physicalBackspace) = ReadPhysicalKeyboard();
        if (physicalText.Length > 0 || physicalBackspace) ApplyEdit(kbSpec, physicalText, physicalBackspace, ref kbSelectAll);
        var pad = Owner.Pads;
        bool padX = pad?.ButtonX == true, padY = pad?.ButtonY == true, padStart = pad?.ButtonStart == true;
        if (kbCloseRequest) { kbCloseRequest = false; KeyboardClose(true); }
        else
        {
            if (Shiftable && padY && !padYWas) kbShift = !kbShift;
            RepeatDelete(deleteHeld || padX);
            // A is Enter as far as the interface can tell, so with a controller only Start is Done; with a keyboard Enter is
            bool enter = !padMode && (ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false));
            if (enter || padStart && !padStartWas) KeyboardClose(true);
            else if (kbBackRequest || ImGui.IsKeyPressed(ImGuiKey.Escape, false)
                || ImGui.IsMouseClicked(ImGuiMouseButton.Left) && ImGui.GetIO().MousePos.Y < topLeft.Y) KeyboardClose(false);
        }
        (kbBackRequest, padYWas, padStartWas) = (false, padY, padStart);
        draw = saved;
        ImGui.EndPopup();
    }

    // The echo text on at most `maxLines` lines, broken by characters; a longer text shows its end.
    List<string> EchoLines(string text, float size, float width, int maxLines)
    {
        var lines = new List<string>();
        var current = new StringBuilder();
        foreach (char c in text)
        {
            if (current.Length > 0 && Measure(current.ToString() + c, size, true).X > width) { lines.Add(current.ToString()); current.Clear(); }
            current.Append(c);
        }
        lines.Add(current.ToString());
        return lines.Count <= maxLines ? lines : lines.GetRange(lines.Count - maxLines, maxLines);
    }
}
