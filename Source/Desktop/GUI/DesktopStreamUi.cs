using ImGuiNET;
using NxRemotePlay.Client.Bridge;
using NxRemotePlay.Client.Core;
using NxRemotePlay.Client.Platform;
using NxRemotePlay.Client.Platform.Specific.Win;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;

namespace NxRemotePlay.Client.GUI;

// The stream screen: top bar, framed viewport that fills the remaining space, session panel, and a bottom bar that carries
// the local/public addresses and the live stream numbers. Laid out in window pixels (not the 1280x720 design grid) so the
// viewport grows and shrinks with the window; `u` scales type and controls to the window size. Hide UI leaves only a
// semi-transparent, movable button that brings the interface back.
internal sealed partial class DesktopView
{
    float u = 1;
    bool showPanel = true;
    bool streamSettings;                          // Settings drawn over the stream (Back returns to the stream)
    Vector2 floatPos = new(-1, -1), floatStart;
    bool floatMoved;
    readonly List<Toast> toasts = new();
    readonly record struct Toast(string Text, string Detail, uint Accent, double Until, string? Group = null);
    double recordingStart;
    string recordingPath = "";
    Task<string?>? folderPick;
    Action<string>? folderApply;
    bool panelVisible;                            // the session panel is on screen this frame (screenshot / recording notices go there)
    (string Text, string Detail, uint Accent, double Until) sidebarNotice;   // the card under Disconnect
    (string Text, string Detail, uint Accent, double Until, string? Group) topNotice;   // USB events while streaming: the space in the top bar

    static readonly uint BgDark = Color(.030f, .045f, .105f), PanelFill = Color(.065f, .095f, .175f, .98f),
        EdgeLine = Color(.30f, .40f, .62f, .55f), AccentBlue = Color(.12f, .62f, .98f), Soft = Color(.88f, .92f, 1f),
        Good = Color(.20f, .85f, .40f), Warn = Color(1f, .72f, .25f), Bad = Color(1f, .35f, .38f), Dim = Color(.62f, .69f, .84f);

    // ---- text helpers (window pixels) ----
    // Sizes passed in are readable-pixel sizes; this font's letters are about half its nominal size, so scale up.
    const float TextScale = 1.34f;
    void Tx(string s, float x, float y, float size, bool bold = false, uint? col = null)
    {
        if (string.IsNullOrEmpty(s)) return;
        draw.AddText(bold ? Owner.DesktopBold : Owner.DesktopFont, size * u * TextScale, new Vector2(x, y), col ?? White, s);
    }
    float Tw(string s, float size, bool bold = false) => Measure(s, size, bold).X * u * TextScale;
    // Vertically centred on cy.
    void TxC(string s, float x, float cy, float size, bool bold = false, uint? col = null) => Tx(s, x, cy - size * u * TextScale * .5f, size, bold, col);
    // Text is never cut or abbreviated: it wraps at spaces, and a word wider than the line is broken between characters.
    List<string> Wrap(string s, float size, bool bold, float maxPx)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(s)) return lines;
        string line = "";
        foreach (var word in s.Split(' '))
        {
            string tryLine = line.Length == 0 ? word : line + " " + word;
            if (line.Length == 0 || Tw(tryLine, size, bold) <= maxPx) { line = tryLine; }
            else { lines.Add(line); line = word; }
            while (line.Length > 1 && Tw(line, size, bold) > maxPx)
            {
                int n = line.Length - 1;
                while (n > 1 && Tw(line[..n], size, bold) > maxPx) n--;
                lines.Add(line[..n]);
                line = line[n..];
            }
        }
        lines.Add(line);
        return lines;
    }
    float LineHeight(float size) => size * u * TextScale * 1.1f;
    // Draws the wrapped text from y downwards and returns its height.
    float TxWrap(IReadOnlyList<string> lines, float x, float y, float size, bool bold = false, uint? col = null)
    {
        for (int i = 0; i < lines.Count; i++) Tx(lines[i], x, y + i * LineHeight(size), size, bold, col);
        return lines.Count * LineHeight(size);
    }
    string Sens(string s) => Program.Options.StreamerMode && !string.IsNullOrEmpty(s) ? "••••••" : s;
    string Hidden(string s)
    {
        if (!Program.Options.StreamerMode || string.IsNullOrEmpty(s)) return s;
        if (usbSource?.SessionId is { Length: > 0 } id) s = s.Replace(id, "••••••");
        return s;
    }

    // ---- small vector glyphs ----
    void Glyph(string kind, Vector2 c, float s, uint col)
    {
        float r = s / 2, t = Math.Max(1.6f, s * .09f);
        Vector2 P(float x, float y) => c + new Vector2(x, y) * r;
        switch (kind)
        {
            case "full":
                foreach (var (sx, sy) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
                {
                    draw.PathLineTo(P(sx * .85f, sy * .35f)); draw.PathLineTo(P(sx * .85f, sy * .85f)); draw.PathLineTo(P(sx * .35f, sy * .85f));
                    draw.PathStroke(col, ImDrawFlags.None, t);
                }
                break;
            case "cam":
                draw.AddRect(P(-.9f, -.5f), P(.9f, .7f), col, r * .25f, ImDrawFlags.RoundCornersAll, t);
                draw.AddRectFilled(P(-.35f, -.78f), P(.35f, -.5f), col, r * .08f);
                draw.AddCircle(P(0, .1f), r * .38f, col, 20, t);
                break;
            case "rec":
                draw.AddCircle(c, r * .88f, col, 28, t);
                draw.AddCircleFilled(c, r * .52f, col, 24);
                break;
            case "recfill": draw.AddCircleFilled(c, r * .8f, col, 24); break;
            case "stop":
                draw.AddCircle(c, r * .88f, col, 28, t);
                draw.AddRectFilled(P(-.4f, -.4f), P(.4f, .4f), col, r * .08f);
                break;
            case "rot":
                draw.PathArcTo(c, r * .72f, -MathF.PI * .1f, MathF.PI * 1.45f, 28); draw.PathStroke(col, ImDrawFlags.None, t);
                draw.AddTriangleFilled(P(.95f, -.18f), P(.45f, -.28f), P(.82f, -.72f), col);
                break;
            case "home":
                draw.PathLineTo(P(-.85f, -.05f)); draw.PathLineTo(P(0, -.85f)); draw.PathLineTo(P(.85f, -.05f)); draw.PathStroke(col, ImDrawFlags.None, t);
                draw.PathLineTo(P(-.6f, -.15f)); draw.PathLineTo(P(-.6f, .8f)); draw.PathLineTo(P(.6f, .8f)); draw.PathLineTo(P(.6f, -.15f)); draw.PathStroke(col, ImDrawFlags.None, t);
                break;
            case "power":
                draw.PathArcTo(c, r * .72f, -MathF.PI * .32f, MathF.PI * 1.32f, 28); draw.PathStroke(col, ImDrawFlags.None, t);
                draw.AddLine(P(0, -.95f), P(0, -.1f), col, t);
                break;
            case "eye":
            case "eyeoff":
                draw.PathLineTo(P(-.95f, 0)); draw.PathBezierCubicCurveTo(P(-.5f, -.75f), P(.5f, -.75f), P(.95f, 0), 16);
                draw.PathBezierCubicCurveTo(P(.5f, .75f), P(-.5f, .75f), P(-.95f, 0), 16); draw.PathStroke(col, ImDrawFlags.Closed, t);
                draw.AddCircleFilled(c, r * .28f, col, 16);
                if (kind == "eyeoff") draw.AddLine(P(-.8f, .8f), P(.8f, -.8f), col, t * 1.2f);
                break;
            case "info":
                draw.AddCircle(c, r * .9f, col, 28, t);
                draw.AddCircleFilled(P(0, -.42f), r * .09f, col, 10);
                draw.AddLine(P(0, -.12f), P(0, .5f), col, t * 1.2f);
                break;
            case "live":
                draw.AddCircleFilled(c, r * .28f, col, 16);
                draw.PathArcTo(c, r * .62f, -MathF.PI * .3f, MathF.PI * .3f, 10); draw.PathStroke(col, ImDrawFlags.None, t);
                draw.PathArcTo(c, r * .62f, MathF.PI * .7f, MathF.PI * 1.3f, 10); draw.PathStroke(col, ImDrawFlags.None, t);
                draw.PathArcTo(c, r * 1.0f, -MathF.PI * .3f, MathF.PI * .3f, 12); draw.PathStroke(col, ImDrawFlags.None, t);
                draw.PathArcTo(c, r * 1.0f, MathF.PI * .7f, MathF.PI * 1.3f, 12); draw.PathStroke(col, ImDrawFlags.None, t);
                break;
            case "qr":
                foreach (var (qx, qy) in new[] { (-.9f, -.9f), (.1f, -.9f), (-.9f, .1f) })
                {
                    draw.AddRect(P(qx, qy), P(qx + .8f, qy + .8f), col, 0, ImDrawFlags.None, t);
                    draw.AddRectFilled(P(qx + .26f, qy + .26f), P(qx + .54f, qy + .54f), col);
                }
                draw.AddRectFilled(P(.18f, .18f), P(.42f, .42f), col); draw.AddRectFilled(P(.62f, .18f), P(.9f, .42f), col);
                draw.AddRectFilled(P(.18f, .62f), P(.42f, .9f), col); draw.AddRectFilled(P(.62f, .62f), P(.9f, .9f), col);
                break;
            case "gear":
                for (int i = 0; i < 8; i++)
                {
                    float a = i * MathF.PI / 4;
                    draw.AddLine(c + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r * .62f, c + new Vector2(MathF.Cos(a), MathF.Sin(a)) * r * .92f, col, t * 1.5f);
                }
                draw.AddCircle(c, r * .6f, col, 24, t); draw.AddCircle(c, r * .24f, col, 16, t);
                break;
            case "menu":
                for (int i = -1; i <= 1; i++) draw.AddLine(P(-.8f, i * .55f), P(.8f, i * .55f), col, t * 1.2f);
                break;
            case "copy":
                draw.AddRect(P(-.35f, -.35f), P(.8f, .8f), col, r * .15f, ImDrawFlags.RoundCornersAll, t);
                draw.PathLineTo(P(-.35f, .35f)); draw.PathLineTo(P(-.8f, .35f)); draw.PathLineTo(P(-.8f, -.8f)); draw.PathLineTo(P(.35f, -.8f)); draw.PathLineTo(P(.35f, -.35f));
                draw.PathStroke(col, ImDrawFlags.None, t);
                break;
            case "video":
                draw.AddRect(P(-.9f, -.5f), P(.3f, .5f), col, r * .2f, ImDrawFlags.RoundCornersAll, t);
                draw.AddTriangleFilled(P(.45f, -.05f), P(.95f, -.5f), P(.95f, .5f), col);
                break;
            case "gauge":
                draw.PathArcTo(c + new Vector2(0, r * .2f), r * .82f, MathF.PI, MathF.PI * 2, 24); draw.PathStroke(col, ImDrawFlags.None, t);
                draw.AddLine(P(0, .2f), P(.5f, -.35f), col, t);
                draw.AddCircleFilled(P(0, .2f), r * .12f, col, 12);
                break;
            case "vol":
                draw.AddTriangleFilled(P(-.2f, -.5f), P(-.2f, .5f), P(-.85f, 0), col);
                draw.AddRectFilled(P(-.85f, -.3f), P(-.4f, .3f), col);
                draw.PathArcTo(P(-.05f, 0), r * .55f, -MathF.PI * .28f, MathF.PI * .28f, 10); draw.PathStroke(col, ImDrawFlags.None, t);
                draw.PathArcTo(P(-.05f, 0), r * .95f, -MathF.PI * .28f, MathF.PI * .28f, 12); draw.PathStroke(col, ImDrawFlags.None, t);
                break;
            case "sparkle":
                draw.AddQuadFilled(P(0, -.95f), P(.22f, 0), P(0, .95f), P(-.22f, 0), col);
                draw.AddQuadFilled(P(-.95f, 0), P(0, -.22f), P(.95f, 0), P(0, .22f), col);
                draw.AddQuadFilled(P(.5f, -.8f), P(.62f, -.62f), P(.5f, -.44f), P(.38f, -.62f), col);
                break;
            case "usb":
                draw.AddLine(P(-.9f, 0), P(.7f, 0), col, t);
                draw.AddCircleFilled(P(-.9f, 0), r * .18f, col, 12);
                draw.AddTriangleFilled(P(.65f, -.22f), P(.65f, .22f), P(.98f, 0), col);
                draw.PathLineTo(P(-.3f, 0)); draw.PathLineTo(P(0, -.55f)); draw.PathLineTo(P(.3f, -.55f)); draw.PathStroke(col, ImDrawFlags.None, t);
                draw.PathLineTo(P(-.1f, 0)); draw.PathLineTo(P(.15f, .5f)); draw.PathLineTo(P(.4f, .5f)); draw.PathStroke(col, ImDrawFlags.None, t);
                break;
            default:
                Icon(draw, kind, c, s, col);
                break;
        }
    }

    // ---- button / pill ----
    bool Ui(string id, float x, float y, float w, float h, string label, string glyph = "", string hint = "",
            bool active = false, bool danger = false, float fs = 19, bool iconOnly = false, uint? glyphColor = null, uint? fill = null)
    {
        ImGui.SetCursorScreenPos(new Vector2(x, y));
        bool pressed = ImGui.InvisibleButton(id, new Vector2(w, h));
        bool hot = ImGui.IsItemHovered(), focused = ImGui.IsItemFocused();
        uint back = fill ?? (danger ? (hot ? Color(.42f, .12f, .17f) : Color(.30f, .10f, .14f))
            : active ? (hot ? Color(.14f, .50f, .95f) : Color(.11f, .42f, .86f))
            : hot ? Color(.17f, .24f, .40f) : Color(.105f, .15f, .27f));
        float round = Math.Min(h * .30f, 13 * u);
        var min = new Vector2(x, y); var max = new Vector2(x + w, y + h);
        draw.AddRectFilled(min, max, back, round);
        draw.AddRect(min, max, danger ? Color(.85f, .30f, .36f, .8f) : active ? Color(.45f, .78f, 1f, .9f) : EdgeLine, round, ImDrawFlags.RoundCornersAll, 1.3f * u);
        if (focused) draw.AddRect(min - new Vector2(2 * u), max + new Vector2(2 * u), Color(.42f, .76f, 1), round + 2 * u, ImDrawFlags.RoundCornersAll, 2.4f * u);
        uint ink = glyphColor ?? (danger ? Color(1f, .62f, .64f) : White);
        float cy = y + h / 2, gs = Math.Min(h * .5f, 24 * u);
        if (iconOnly && glyph.Length > 0) { Glyph(glyph, new Vector2(x + w / 2, cy), gs, ink); return pressed; }
        float tx = x + 14 * u;
        if (glyph.Length > 0) { Glyph(glyph, new Vector2(tx + gs / 2, cy), gs, ink); tx += gs + 10 * u; }
        float hintW = hint.Length > 0 ? Tw(hint, fs - 3) + 12 * u : 0;
        var labelLines = Wrap(label, fs, true, w - (tx - x) - hintW - 12 * u);
        float labelTop = cy - labelLines.Count * LineHeight(fs) / 2 + (LineHeight(fs) - fs * u * TextScale) / 2;
        TxWrap(labelLines, tx, labelTop, fs, true, danger ? Color(1f, .78f, .8f) : White);
        if (hint.Length > 0) TxC(hint, x + w - 14 * u - Tw(hint, fs - 3), cy, fs - 3, false, Dim);
        return pressed;
    }

    // ---- notices ----
    // One look for every notice: the pop-ups, the card under Disconnect (screenshot / recording) and the error cards: a dark rounded card with an
    // accent ring and dot, a bold line and a dim detail line.
    // sidebar: the card under Disconnect when the session panel is showing (screenshot / recording); otherwise a pop-up so it is never missed.
    // group: one notice per kind of event; a new one replaces the older one instead of stacking beside it.
    // top: while the stream screen is up, show it in the top bar (between the title and the buttons) instead of as a pop-up.
    void Notify(string text, string detail = "", uint? accent = null, double seconds = 4, bool sidebar = false, string? group = null, bool top = false)
    {
        double now = ImGui.GetTime();
        uint col = accent ?? AccentBlue;
        if (sidebar && panelVisible) { sidebarNotice = (text, detail, col, now + 12); return; }
        if (group is not null)
        {
            toasts.RemoveAll(t => t.Group == group);
            if (topNotice.Group == group) topNotice = default;
        }
        if (top && player is not null && !streamSettings && !hideText) { topNotice = (text, detail, col, now + seconds, group); return; }
        toasts.RemoveAll(t => t.Text == text && t.Detail == detail);
        toasts.Add(new Toast(text, detail, col, now + seconds, group));
        if (toasts.Count > 3) toasts.RemoveAt(0);
    }
    (float W, float H) NoticeSize(string text, string detail, float maxW, float title = 23, float sub = 15, float minW = 320)
    {
        float k = title / 23f;
        string d = Hidden(detail);
        float w = Math.Min(maxW, Math.Max(Math.Max(Tw(Hidden(text), title, true), Tw(d, sub)) + 70 * u * k, minW * u));
        return (w, NoticeHeight(Hidden(text), d, w, title, sub));
    }
    // 50 / 66 px at the usual size; every extra wrapped line adds its own height so nothing is cut off.
    float NoticeHeight(string text, string detail, float w, float title, float sub)
    {
        float k = title / 23f, textW = w - 70 * u * k;
        float h = (detail.Length > 0 ? 66 : 50) * u * k;
        h += (Wrap(text, title, true, textW).Count - 1) * LineHeight(title);
        if (detail.Length > 0) h += (Wrap(detail, sub, false, textW).Count - 1) * LineHeight(sub);
        return h;
    }
    void DrawNotice(float x, float y, float w, float h, string text, string detail, uint accent, float fade = 1, float title = 23, float sub = 15)
    {
        float k = title / 23f, textW = w - 70 * u * k;
        var t = Wrap(Hidden(text), title, true, textW);
        var d = Wrap(Hidden(detail), sub, false, textW);
        h = Math.Max(h, NoticeHeight(Hidden(text), Hidden(detail), w, title, sub));
        draw.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + h), Color(.05f, .08f, .16f, .95f * fade), 14 * u * k);
        draw.AddRect(new Vector2(x, y), new Vector2(x + w, y + h), (accent & 0x00FFFFFFu) | ((uint)(230 * fade) << 24), 14 * u * k, ImDrawFlags.RoundCornersAll, 2 * u);
        draw.AddCircleFilled(new Vector2(x + 26 * u * k, y + h / 2), 7 * u * k, accent, 20);
        float titleH = TxWrap(t, x + 46 * u * k, y + (d.Count > 0 ? 8 : 12) * u * k, title, true);
        TxWrap(d, x + 46 * u * k, y + (d.Count > 0 ? 8 : 12) * u * k + titleH + 2 * u * k, sub, false, Dim);
    }
    // "USB unavailable. Check the folder." -> ("USB unavailable", "Check the folder.")
    static (string, string) SplitNotice(string text)
    {
        foreach (var sep in new[] { ". ", ": " })
        {
            int i = text.IndexOf(sep, StringComparison.Ordinal);
            if (i >= 6 && i < text.Length - sep.Length) return (text[..i], text[(i + sep.Length)..]);
        }
        return (text.TrimEnd('.'), "");
    }
    void DrawToasts(Vector2 size, float top)
    {
        double now = ImGui.GetTime();
        toasts.RemoveAll(t => t.Until < now);
        float y = top + 12 * u;
        foreach (var t in toasts)
        {
            var (w, h) = NoticeSize(t.Text, t.Detail, size.X * .9f);
            double left = t.Until - now; float fade = (float)Math.Clamp(left / .4, 0, 1);
            DrawNotice((size.X - w) / 2, y, w, h, t.Text, t.Detail, t.Accent, fade);
            y += h + 8 * u;
        }
    }

    // ---- folder choice for the recordings / screenshots paths ----
    void PickFolder(string title, string? current, Action<string> apply)
    {
        if (folderPick is not null) return;
        folderApply = apply;
        folderPick = WinFolderDialog.Pick(title, current);
    }
    void PollFolderPick()
    {
        if (folderPick?.IsCompleted != true) return;
        var done = folderPick; folderPick = null;
        string? chosen = null;
        try { chosen = done.GetAwaiter().GetResult(); } catch (Exception) { }
        if (!string.IsNullOrEmpty(chosen))
        {
            folderApply?.Invoke(chosen);
            SaveSettings();
            Notify("Folder saved", chosen, Good);
        }
        folderApply = null;
    }
    static string PathLabel(string? p) => string.IsNullOrEmpty(p) ? "Not set" : p;

    // ---- controller button glyphs: drawn for the controller that is connected (same designs as the Android app) ----
    enum PadStyle { Xbox, PlayStation, Nintendo }
    enum PadButton { South, East, West, North }
    PadStyle CurrentPadStyle()
    {
        string name = (Owner.Pads?.ActiveName ?? "").ToLowerInvariant();
        ushort vendor = Owner.Pads?.ActiveVendor ?? 0;
        if (vendor == 0x054c || name.Contains("dualsense") || name.Contains("dualshock") || name.Contains("playstation")) return PadStyle.PlayStation;
        if (vendor == 0x057e || name.Contains("nintendo") || name.Contains("pro controller") || name.Contains("joy-con")) return PadStyle.Nintendo;
        return PadStyle.Xbox;
    }
    // Centre c and diameter d in window pixels. Buttons are named by position: South is the bottom one.
    void PadGlyph(PadButton button, Vector2 c, float d)
    {
        var style = CurrentPadStyle();
        float r = d / 2, t = Math.Max(1.5f, d * .085f);
        Vector2 P(float x, float y) => c + new Vector2(x, y) * r;
        if (style != PadStyle.PlayStation)
        {
            string letter = style == PadStyle.Nintendo
                ? button switch { PadButton.South => "B", PadButton.East => "A", PadButton.West => "Y", _ => "X" }
                : button switch { PadButton.South => "A", PadButton.East => "B", PadButton.West => "X", _ => "Y" };
            uint fill = style == PadStyle.Nintendo ? Color(.27f, .29f, .35f)
                : button switch { PadButton.South => Color(.26f, .63f, .28f), PadButton.East => Color(.90f, .22f, .21f), PadButton.West => Color(.12f, .53f, .90f), _ => Color(.99f, .85f, .21f) };
            uint ink = style == PadStyle.Xbox && button == PadButton.North ? Color(.20f, .17f, 0f) : White;
            draw.AddCircleFilled(c, r, fill, 28);
            float px = d * .74f;
            ImGui.PushFont(Owner.DesktopBold);
            var m = ImGui.CalcTextSize(letter) * (px / ImGui.GetFontSize());
            ImGui.PopFont();
            draw.AddText(Owner.DesktopBold, px, c - m / 2 + new Vector2(0, d * .03f), ink, letter);
            return;
        }
        draw.AddCircleFilled(c, r, Color(.165f, .188f, .259f), 28);
        switch (button)
        {
            case PadButton.South: { uint col = Color(.486f, .706f, 1f); draw.AddLine(P(-.42f, -.42f), P(.42f, .42f), col, t * 1.2f); draw.AddLine(P(.42f, -.42f), P(-.42f, .42f), col, t * 1.2f); break; }
            case PadButton.East: draw.AddCircle(c, r * .46f, Color(1f, .42f, .48f), 24, t * 1.2f); break;
            case PadButton.West: draw.AddRect(P(-.4f, -.4f), P(.4f, .4f), Color(.89f, .54f, .89f), 0, ImDrawFlags.None, t * 1.2f); break;
            default: draw.AddTriangle(P(0, -.5f), P(.48f, .36f), P(-.48f, .36f), Color(.30f, .84f, .64f), t * 1.2f); break;
        }
    }

    // ---- the screen ----
    void StreamScreen(Vector2 size)
    {
        float W = size.X, H = size.Y;
        // The whole interface scales with the window height, so narrowing the window never shrinks it (the picture gives way and the
        // bars drop details instead); only a window narrower than it is tall shrinks it, to keep the top bar usable.
        u = Math.Clamp(Math.Min(H / 720f, W / 560f), .5f, 1.6f);
        float designW = W / u;
        bool ui = !hideText;
        bool compact = designW < 1060;
        bool panelOn = ui && showPanel && designW >= 900;
        panelVisible = panelOn;
        // The side panel is never taller than the room between the bars: in a very short window it shrinks until it fits.
        float panelScale = Math.Clamp(Math.Min(u, (H - 82 * u) / panelDesignHeight), .3f, 1.6f);
        float topH = ui ? 58 * u : 0, m = ui ? 14 * u : 0, panelW = panelOn ? 292 * panelScale : 0;
        float vx = m, vy = topH + (ui ? 10 * u : 0), vw = W - m * 2 - (panelOn ? panelW + m : 0), vh = H - vy - m;
        if (!ui) { vx = 0; vy = 0; vw = W; vh = H; }
        if (player is null) return;
        if (ui) player.SetViewport((int)vx, (int)vy, (int)vw, (int)vh); else player.ClearViewport();
        var vmin = new Vector2(vx, vy); var vmax = new Vector2(vx + vw, vy + vh);

        // backgrounds around the viewport only (the picture itself is drawn beneath the interface)
        if (ui)
        {
            draw.AddRectFilled(Vector2.Zero, new Vector2(W, vy), BgDark);
            draw.AddRectFilled(new Vector2(0, vmax.Y), new Vector2(W, H), BgDark);
            draw.AddRectFilled(new Vector2(0, vy), new Vector2(vx, vmax.Y), BgDark);
            draw.AddRectFilled(new Vector2(vmax.X, vy), new Vector2(W, vmax.Y), BgDark);
        }
        if (!player.HasDecodedFrame)
        {
            draw.AddRectFilledMultiColor(vmin, vmax, Color(.035f, .025f, .085f), Color(.025f, .075f, .15f), Color(.015f, .025f, .065f), Color(.10f, .018f, .09f));
            if (ui) { string wait = player.Manager.HasVideo ? "Waiting for video..." : "Audio connected"; Tx(wait, vmin.X + (vw - Tw(wait, 32, true)) / 2, vmin.Y + vh / 2 - 18 * u, 32, true, Soft); }
        }
        if (ui)
        {
            draw.AddRect(vmin - new Vector2(1 * u), vmax + new Vector2(1 * u), Color(.30f, .40f, .62f, .35f), 2 * u, ImDrawFlags.RoundCornersAll, 1.2f * u);
            TopBar(W, topH, compact);
            if (panelOn)
            {
                float windowScale = u;
                u = panelScale;
                SidePanel(W - panelW - m, vy - 1 * u, panelW, vmax.Y - vy + 1 * u);
                u = windowScale;
            }
            // The Disconnect button ends the session in the middle of this frame; the bottom bar needs the player.
            if (player is null) return;
            if (infoOpen) StreamInfoCard(W, topH);
            if (upscaleOpen) UpscaleCard(W, topH);
        }
        else if (appControlOn) QuickSidebar(size);
        else if (!Program.SdlCtx.IsFullscreen) FloatingShow(size);   // full screen has no interface at all (H or the controller's Guide button bring it up)

        // shown frame rate over the picture (also with the interface hidden / fullscreen)
        if (Program.Options.ShowFpsOverlay)
        {
            string fps = $"{ShownFps():F0} FPS";
            float pw = Tw(fps, 20, true) + 50 * u;
            draw.AddRectFilled(vmin + new Vector2(10 * u), vmin + new Vector2(10 * u + pw, 10 * u + 34 * u), Color(.02f, .03f, .07f, .72f), 10 * u);
            Glyph("gauge", vmin + new Vector2(28 * u, 27 * u), 18 * u, Good);
            TxC(fps, vmin.X + 44 * u, vmin.Y + 27 * u, 20, true);
        }
        if (ui && error.Length > 0)
        {
            // Centred over the bottom of the picture, in the same card style as the pop-ups (quieter than the old red box).
            var (et, ed) = SplitNotice(error);
            var (ew, eh) = NoticeSize(et, ed, vw - 40 * u, 19, 14, 280);
            DrawNotice(vmin.X + (vw - ew) / 2, vmax.Y - eh - 16 * u, ew, eh, et, ed, Warn, 1, 19, 14);
        }
        if (Program.Options.StreamerMode || !ui) qrTag = null;
        if (qrTag is not null) QrCard(vmin, vmax);
        if (viewersOpen) ViewerList(vmin, vmax);
        else trustedOpen = false;
        DrawToasts(size, ui ? topH : 0);
    }

    // ---- the viewers of this host: who is connected, with Trust, Controls, HOME and Kick for each ----
    // A viewer that sent no name shows as "Web viewer" or "Viewer"; Kick ends its connection and keeps that address out for a minute.
    // Controls/HOME are remembered for the viewer's device key (else its name); Trust (only for a viewer that proved its device key)
    // means it is never limited. "Trusted devices" lists every trusted device, connected or not, with Remove.
    static string ViewerLabel(ViewerInfo viewer) => viewer.Name.Length > 0 ? viewer.Name : viewer.Kind == "Browser" ? "Web viewer" : "Viewer " + (viewer.Index + 1);
    void ViewerList(Vector2 vmin, Vector2 vmax)
    {
        if (trustedOpen) { TrustedList(vmin, vmax); return; }
        var viewers = bridge?.Viewers.Snapshot() ?? new List<ViewerInfo>();
        if (viewers.Count == 0) { viewersOpen = false; return; }
        float vw = vmax.X - vmin.X, pad = 16 * u, buttonH = 32 * u;
        float cw = Math.Min(560 * u, vw - 2 * pad), nameW = cw - 2 * pad;
        var rows = new List<(ViewerInfo Viewer, List<string> Name, string Detail, float Height)>();
        float total = 0;
        foreach (var viewer in viewers)
        {
            var name = Wrap(ViewerLabel(viewer), 18, true, nameW);
            string detail = (viewer.Kind == "Browser" ? "Web browser" : "App") + $" • joined {viewer.Joined:HH:mm}" + (viewer.Trusted ? " • Trusted device" : "");
            float height = name.Count * LineHeight(18) + LineHeight(13) + buttonH + 22 * u;
            rows.Add((viewer, name, detail, height));
            total += height + 6 * u;
        }
        float ch = 56 * u + total + 6 * u;
        float cx = vmax.X - cw - pad, cy = vmin.Y + pad;
        Card(cx, cy, cw, ch);
        Tx("Viewers", cx + pad, cy + 12 * u, 20, true);
        if (Ui("viewers_close", cx + cw - pad - 76 * u, cy + 10 * u, 76 * u, 30 * u, "Close", "", fs: 15)) viewersOpen = false;
        if (Ui("viewers_trusted", cx + cw - pad - 76 * u - 8 * u - 150 * u, cy + 10 * u, 150 * u, 30 * u, "Trusted devices", "", fs: 15)) trustedOpen = true;
        float ry = cy + 52 * u;
        foreach (var (viewer, name, detail, height) in rows)
        {
            draw.AddRectFilled(new Vector2(cx + pad / 2, ry), new Vector2(cx + cw - pad / 2, ry + height), Color(.07f, .105f, .19f, .8f), 10 * u);
            float top = ry + 8 * u;
            TxWrap(name, cx + pad, top, 18, true);
            Tx(detail, cx + pad, top + name.Count * LineHeight(18), 13, false, Dim);
            float by = ry + height - buttonH - 8 * u, bx = cx + cw - pad;
            string who = ViewerLabel(viewer);
            bx -= 76 * u;
            if (Ui("kick_" + viewer.Index, bx, by, 76 * u, buttonH, "Kick", "", danger: true, fs: 16))
                if (bridge?.Viewers.Kick(viewer.Index) == true) Notify("Removed " + who, "They cannot join again for a minute", Good, 5);
            if (!viewer.Trusted)
            {
                bx -= 116 * u + 8 * u;
                if (Ui("home_" + viewer.Index, bx, by, 116 * u, buttonH, viewer.NoHome ? "HOME Off" : "HOME On", "", active: !viewer.NoHome, fs: 16))
                    bridge?.Viewers.SetPermissions(viewer.Index, !viewer.NoControls, viewer.NoHome);
                bx -= 136 * u + 8 * u;
                if (Ui("controls_" + viewer.Index, bx, by, 136 * u, buttonH, viewer.NoControls ? "Controls Off" : "Controls On", "", active: !viewer.NoControls, fs: 16))
                    bridge?.Viewers.SetPermissions(viewer.Index, viewer.NoControls, !viewer.NoHome);
            }
            if (viewer.HasKey)
            {
                bx -= 100 * u + 8 * u;
                if (Ui("trust_" + viewer.Index, bx, by, 100 * u, buttonH, viewer.Trusted ? "Trusted" : "Trust", "", active: viewer.Trusted, fs: 16) &&
                    bridge?.Viewers.SetTrusted(viewer.Index, !viewer.Trusted) == true)
                    Notify(viewer.Trusted ? who + " is no longer trusted" : who + " is now trusted", viewer.Trusted ? "Controls and HOME switches apply again" : "It is never limited, even after it reconnects", Good, 5);
            }
            ry += height + 6 * u;
        }
    }

    bool trustedOpen;   // the trusted-devices page of the viewer list
    void TrustedList(Vector2 vmin, Vector2 vmax)
    {
        var trusted = ViewerTrust.Trusted();
        float vw = vmax.X - vmin.X, pad = 16 * u, rowH = 48 * u;
        float cw = Math.Min(560 * u, vw - 2 * pad);
        float ch = 56 * u + Math.Max(1, trusted.Count) * (rowH + 6 * u) + 6 * u;
        float cx = vmax.X - cw - pad, cy = vmin.Y + pad;
        Card(cx, cy, cw, ch);
        Tx("Trusted devices", cx + pad, cy + 12 * u, 20, true);
        if (Ui("trusted_back", cx + cw - pad - 76 * u, cy + 10 * u, 76 * u, 30 * u, "Back", "", fs: 15)) trustedOpen = false;
        float ry = cy + 52 * u;
        if (trusted.Count == 0) Tx("No trusted devices. Trust a viewer on the Viewers list.", cx + pad, ry + 12 * u, 15, false, Dim);
        foreach (var (keyId, name) in trusted)
        {
            draw.AddRectFilled(new Vector2(cx + pad / 2, ry), new Vector2(cx + cw - pad / 2, ry + rowH), Color(.07f, .105f, .19f, .8f), 10 * u);
            Tx(name.Length > 0 ? name : "Device", cx + pad, ry + 6 * u, 17, true);
            Tx("Key ..." + keyId[^8..], cx + pad, ry + 6 * u + LineHeight(17), 13, false, Dim);
            if (Ui("trusted_remove_" + keyId, cx + cw - pad - 96 * u, ry + (rowH - 32 * u) / 2, 96 * u, 32 * u, "Remove", "", danger: true, fs: 16))
            {
                if (bridge is not null) bridge.Viewers.ForgetTrusted(keyId); else ViewerTrust.SetTrusted(keyId, "", false);
                Notify((name.Length > 0 ? name : "Device") + " is no longer trusted", "", Good, 5);
            }
            ry += rowH + 6 * u;
        }
    }

    // ---- QR code for the browser address: a phone scans it instead of typing the IP ----
    // The code holds the session link (the same one Open/Copy use, with the join token), so scanning it joins this session without the
    // password: it is a credential. It is never drawn while streamer mode is on or the interface is hidden.
    string? qrTag;                       // "Local" / "Public" while the card is open
    float panelDesignHeight = 560;       // the side panel's height at scale 1, measured while it is drawn
    bool viewersOpen;                    // the host's viewer list (names and Kick) is showing over the picture
    string qrText = "";
    bool[][]? qrModules;
    static bool[][] QrMatrix(string text)
    {
        using var generator = new QRCoder.QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M);
        var matrix = data.ModuleMatrix;
        var rows = new bool[matrix.Count][];
        for (int y = 0; y < rows.Length; y++)
        {
            rows[y] = new bool[matrix[y].Count];
            for (int x = 0; x < rows[y].Length; x++) rows[y][x] = matrix[y][x];
        }
        return rows;
    }
    void QrCard(Vector2 vmin, Vector2 vmax)
    {
        bool pub = qrTag == "Public";
        var link = pub ? browser?.PublicLink : browser?.Link;
        if (link is null) { qrTag = null; return; }
        string text = (browser?.SessionLink(link) ?? link).ToString();
        if (qrModules is null || qrText != text) { qrModules = QrMatrix(text); qrText = text; }
        float vw = vmax.X - vmin.X, vh = vmax.Y - vmin.Y;
        float pad = 16 * u, side = Math.Min(Math.Min(300 * u, vw - 2 * pad - 24 * u), vh - 190 * u);
        if (side < 120 * u) side = Math.Max(side, 120 * u);
        float cw = side + 2 * pad;
        var heading = Wrap("Scan with your phone", 20, true, cw - 2 * pad);
        var caption = Wrap(pub ? "Joins this session from outside your network" : "Joins this session on the same Wi-Fi", 13, false, cw - 2 * pad);
        var address = Wrap(link.Authority, 16, true, cw - 2 * pad);
        float headingExtra = (heading.Count - 1) * LineHeight(20), captionExtra = (caption.Count - 1) * LineHeight(13), addressExtra = (address.Count - 1) * LineHeight(16);
        float ch = side + 2 * pad + 112 * u + headingExtra + captionExtra + addressExtra;
        float cx = vmin.X + (vw - cw) / 2, cy = vmin.Y + (vh - ch) / 2;
        Card(cx, cy, cw, ch);
        TxWrap(heading, cx + pad, cy + 12 * u, 20, true);
        TxWrap(caption, cx + pad, cy + 40 * u + headingExtra, 13, false, Dim);
        float qy = cy + 62 * u + headingExtra + captionExtra;
        var rows = qrModules;
        int n = rows.Length;
        float module = MathF.Floor(side / n);
        if (module < 1) module = 1;
        float qs = module * n, qx = cx + (cw - qs) / 2;
        draw.AddRectFilled(new Vector2(qx - 4 * u, qy - 4 * u), new Vector2(qx + qs + 4 * u, qy + qs + 4 * u), White, 6 * u);
        uint ink = Color(0, 0, 0);
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                if (rows[y][x]) draw.AddRectFilled(new Vector2(qx + x * module, qy + y * module), new Vector2(qx + (x + 1) * module, qy + (y + 1) * module), ink);
        TxWrap(address, cx + pad, qy + qs + 22 * u - 16 * u * TextScale * .5f, 16, true);
        if (Ui("qr_close", cx + pad, cy + ch - pad - 38 * u, cw - 2 * pad, 38 * u, "Close", "", fs: 17)) qrTag = null;
    }

    // Pictures that really change on screen per second: counted after frame interpolation and after a neural network, which
    // changes the picture only as fast as it runs. Without the upscaler, the decoded rate.
    float ShownFps() => Upscaling.UpscaleEngine.ShownRate is { } shown ? (float)shown : player?.DecodedFps ?? 0;

    // "1920x1080": the stream picture's size, and the size of the final picture: the upscaler's output, or the stream picture
    // itself without upscaling (the window only scales it for display)
    string InputResolution() => player?.Video is { } v && v.TargetTextureSize.w > 0 ? $"{v.TargetTextureSize.w}x{v.TargetTextureSize.h}" : "Not known yet";
    string ViewerResolution() =>
        Upscaling.UpscaleEngine.ShownRate is not null && Upscaling.UpscaleEngine.ViewerSize.W > 0 ? $"{Upscaling.UpscaleEngine.ViewerSize.W}x{Upscaling.UpscaleEngine.ViewerSize.H}" : InputResolution();

    void TopBar(float W, float h, bool compact)
    {
        draw.AddLine(new Vector2(0, h), new Vector2(W, h), Color(.30f, .40f, .62f, .40f), 1.5f * u);
        float lh = 40 * u, lw = lh * logo!.Width / logo.Height;
        draw.AddImage(logo.Texture, new Vector2(16 * u, (h - lh) / 2), new Vector2(16 * u + lw, (h + lh) / 2));
        float x = 16 * u + lw + 12 * u;
        TxC("NX Remote Play", x, h / 2, 25, true);
        x += Tw("NX Remote Play", 25, true) + 22 * u;
        draw.AddLine(new Vector2(x, h * .28f), new Vector2(x, h * .72f), EdgeLine, 1.5f * u);
        x += 18 * u;
        if (recorder is not null)
        {
            double secs = ImGui.GetTime() - recordingStart;
            string rec = $"REC {(int)(secs / 60):00}:{(int)(secs % 60):00}";
            float rw = Tw(rec, 18, true) + 44 * u;
            draw.AddRectFilled(new Vector2(x, h / 2 - 16 * u), new Vector2(x + rw, h / 2 + 16 * u), Color(.35f, .08f, .12f, .95f), 16 * u);
            if (((int)(ImGui.GetTime() * 2) & 1) == 0) draw.AddCircleFilled(new Vector2(x + 18 * u, h / 2), 6 * u, Bad, 14);
            TxC(rec, x + 32 * u, h / 2, 18, true, Color(1f, .85f, .85f));
            x += rw + 16 * u;
        }

        // right-hand buttons: Info, Streamer, Hide UI, Settings, Menu (labels drop away on narrow windows)
        float bh = 40 * u, by = (h - bh) / 2, gap = 10 * u, right = W - 16 * u;
        (string id, string label, string glyph, bool on)[] buttons =
        {
            ("menu", "Menu", "menu", showPanel),
            ("settings", "Settings", "gear", false),
            ("hide", "Hide UI", "eyeoff", false),
            ("streamer", "Streamer", "live", Program.Options.StreamerMode),
            ("info", "Info", "info", infoOpen),
            ("upscale", "Upscale", "sparkle", upscaleOpen),
        };
        float ButtonWidth(string label) => compact ? 44 * u : 20 * u + 24 * u + 8 * u + Tw(label, 19, true) + 8 * u;
        float buttonsLeft = right;
        foreach (var (_, label, _, _) in buttons) buttonsLeft -= ButtonWidth(label) + gap;
        // USB notice: whatever space is left between the title (or the recording pill) and the buttons. The announcement
        // banner uses the same space while no notice is showing.
        bool noticeShown = ImGui.GetTime() < topNotice.Until && topNotice.Text is not null;
        if (!noticeShown) Banner(x, buttonsLeft - 8 * u, h / 2, 17 * u * TextScale);
        if (noticeShown)
        {
            float room = buttonsLeft - 8 * u - x;
            if (room > 200 * u)
            {
                var (nw, nh) = NoticeSize(topNotice.Text, topNotice.Detail, room, 17, 12.5f, 200);
                float fade = (float)Math.Clamp((topNotice.Until - ImGui.GetTime()) / .4, 0, 1);
                DrawNotice(x, (h - nh) / 2, nw, nh, topNotice.Text, topNotice.Detail, topNotice.Accent, fade, 17, 12.5f);
            }
        }
        foreach (var (id, label, glyph, on) in buttons)
        {
            float bw = ButtonWidth(label);
            right -= bw;
            bool hit = Ui("top_" + id, right, by, bw, bh, label, glyph, active: on, fs: 19, iconOnly: compact);
            if (id == "upscale") { upscaleMin = new Vector2(right, by); upscaleMax = new Vector2(right + bw, by + bh); }
            if (id == "info")
            {
                // the button also carries the connection: green while the picture is coming, amber otherwise
                infoMin = new Vector2(right, by); infoMax = new Vector2(right + bw, by + bh);
                draw.AddCircleFilled(new Vector2(right + bw - 7 * u, by + 7 * u), 5 * u, LiveNumbers().StateColor, 14);
            }
            right -= gap;
            if (!hit) continue;
            switch (id)
            {
                case "menu": showPanel = !showPanel; break;
                case "settings": streamSettings = true; page = Page.Settings; break;
                case "hide": hideText = true; break;
                case "streamer": ToggleStreamer(); break;
                case "info": infoOpen = !infoOpen; upscaleOpen = false; break;
                case "upscale": upscaleOpen = !upscaleOpen; infoOpen = false; break;
            }
        }
    }

    // The server's announcements between left and right (window pixels), in their colours. Text that fits is centred and
    // still; longer text scrolls right to left. Drawn only while something is announced and there is room for a few words.
    string bannerSource = "";
    List<(string Text, uint Color)> bannerParts = new();
    void Banner(float left, float right, float centerY, float fontPx)
    {
        string text = ServerAnnouncements.Text;
        if (text.Length == 0 || right - left < fontPx * 8) return;
        if (!ReferenceEquals(text, bannerSource))
        {
            bannerSource = text;
            bannerParts = ServerAnnouncements.Segments(text)
                .Select(s => (s.Text, s.Rgb is { } rgb ? Color((rgb >> 16 & 255) / 255f, (rgb >> 8 & 255) / 255f, (rgb & 255) / 255f) : Color(.86f, .90f, .98f)))
                .ToList();
        }
        var font = Owner.DesktopFont;
        ImGui.PushFont(font);
        float k = fontPx / ImGui.GetFontSize();
        var widths = bannerParts.Select(p => ImGui.CalcTextSize(p.Text).X * k).ToArray();
        ImGui.PopFont();
        float width = widths.Sum(), room = right - left;
        void Line(float x)
        {
            for (int i = 0; i < bannerParts.Count; i++)
            {
                draw.AddText(font, fontPx, new Vector2(x, centerY - fontPx * .5f), bannerParts[i].Color, bannerParts[i].Text);
                x += widths[i];
            }
        }
        if (width <= room) { Line(left + (room - width) / 2); return; }
        float period = width + fontPx * 4, offset = (float)(ImGui.GetTime() * fontPx * 3 % period);   // about three letter heights per second
        draw.PushClipRect(new Vector2(left, centerY - fontPx), new Vector2(right, centerY + fontPx), true);
        for (float x = left - offset; x < right; x += period) Line(x);
        draw.PopClipRect();
    }

    void ToggleStreamer()
    {
        Program.Options.StreamerMode = !Program.Options.StreamerMode; SaveSettings();
        Notify(Program.Options.StreamerMode ? "Streamer mode on" : "Streamer mode off",
            Program.Options.StreamerMode ? "Session ID, addresses and links are hidden" : "", Program.Options.StreamerMode ? Good : AccentBlue);
    }
    // Left / right on the focused volume control (keyboard or controller) change it in 5% steps; a ring shows it has the focus.
    void VolumeByKeys(NxRemotePlay.Client.Targets.Player.BaseAudioPlayerTarget audio)
    {
        if (!ImGui.IsItemFocused()) return;
        draw.AddRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), Color(.42f, .76f, 1), 10 * u, ImDrawFlags.RoundCornersAll, 2 * u);
        if (ImGui.IsKeyPressed(ImGuiKey.LeftArrow)) audio.Volume = Math.Max(0f, audio.Volume - .05f);
        else if (ImGui.IsKeyPressed(ImGuiKey.RightArrow)) audio.Volume = Math.Min(1f, audio.Volume + .05f);
    }

    // The controller has been handed to the interface while the interface itself is hidden (full screen, or Hide UI): everything the
    // interface offers, as one side panel the controller can drive. It goes away when the controller goes back to the Switch.
    void QuickSidebar(Vector2 size)
    {
        float W = size.X, H = size.Y;
        u = Math.Clamp(Math.Min(W / 1280f, H / 720f), .72f, 1.6f);
        float pw = Math.Min(340 * u, W * .6f), x = W - pw - 12 * u, y = 12 * u, h = H - 24 * u, pad = 14 * u, bw = pw - pad * 2;
        Card(x, y, pw, h);
        float headerH = TxWrap(Wrap("Controller: moving the app", 19, true, bw), x + pad, y + 10 * u, 19, true);
        float hintH = TxWrap(Wrap("Press Guide to give it back to the Switch", 13, false, bw), x + pad, y + 10 * u + headerH + 3 * u, 13, false, Dim);

        var local = browser?.Link;
        var pub = browser?.PublicLink;
        var rows = new List<(string Id, string Label, string Glyph, string Hint, bool Active, bool Danger, Action Do)>
        {
            ("show", "Show interface", "eye", "H", false, false, () => hideText = false),
            ("streamer", "Streamer", "live", Program.Options.StreamerMode ? "On" : "Off", Program.Options.StreamerMode, false, ToggleStreamer),
            ("settings", "Settings", "gear", "", false, false, () => { streamSettings = true; page = Page.Settings; }),
            ("full", Program.SdlCtx.IsFullscreen ? "Exit Fullscreen" : "Fullscreen", "full", Program.SdlCtx.IsFullscreen ? "Esc" : "F", false, false, () => Program.SdlCtx.SetFullScreen(!Program.SdlCtx.IsFullscreen)),
            ("shot", "Screenshot", "cam", "S", false, false, Screenshot),
            ("rec", recorder is null ? "Record" : "Stop Recording", recorder is null ? "rec" : "stop", "R", false, recorder is not null, ToggleRecording),
            ("rot", "Rotate View", "rot", "T", false, false, Rotate),
            ("home", "Home", "home", "", false, false, () => controller?.TapHome(ImGui.GetTime())),
            ("fps", "FPS overlay", "gauge", Program.Options.ShowFpsOverlay ? "On" : "Off", Program.Options.ShowFpsOverlay, false, () => { Program.Options.ShowFpsOverlay = !Program.Options.ShowFpsOverlay; SaveSettings(); }),
            ("upscale", "Next upscaling", "sparkle", "U", false, false, CycleUpscaling),
            ("volume", "", "vol", "", false, false, () => { }),
        };
        if (usbSource?.SupportsVideoBitrate == true) rows.Add(("bitrate", "", "gauge", "", false, false, () => { }));
        if (local is not null)
        {
            rows.Add(("openlocal", "Open Local link", "ext", "", false, false, () => SystemUtil.OpenURL((browser?.SessionLink(local) ?? local).ToString())));
            rows.Add(("copylocal", "Copy Local link", "copy", "", false, false, () => { ImGui.SetClipboardText((browser?.SessionLink(local) ?? local).ToString()); Notify("Local link copied", "Joins without a password for this USB session", Good, 3); }));
        }
        if (pub is not null)
        {
            rows.Add(("openpublic", "Open Public link", "ext", "", false, false, () => SystemUtil.OpenURL((browser?.SessionLink(pub) ?? pub).ToString())));
            rows.Add(("copypublic", "Copy Public link", "copy", "", false, false, () => { ImGui.SetClipboardText((browser?.SessionLink(pub) ?? pub).ToString()); Notify("Public link copied", "Joins without a password for this USB session", Good, 3); }));
        }
        rows.Add(("disc", "Disconnect", "power", "", false, true, UserDisconnect));

        float top = y + 10 * u + headerH + 3 * u + hintH + 16 * u, footer = 34 * u, gap = 4 * u;
        float rowH = Math.Clamp((y + h - footer - top) / rows.Count - gap, 22 * u, 30 * u);
        float ry = top;
        foreach (var row in rows)
        {
            if (row.Id == "volume" && player!.Manager.AudioTarget is { } audio)
            {
                float cyv = ry + rowH / 2, sx = x + pad + 38 * u, sw = bw - 38 * u - 58 * u;
                Glyph("vol", new Vector2(x + pad + 12 * u, cyv), 22 * u, Soft);
                ImGui.SetCursorScreenPos(new Vector2(sx - 10 * u, ry));
                ImGui.InvisibleButton("##qvolume", new Vector2(sw + 20 * u, rowH));
                if (ImGui.IsItemActive()) audio.Volume = Math.Clamp((ImGui.GetIO().MousePos.X - sx) / sw, 0f, 1f);
                VolumeByKeys(audio);
                float level = Math.Clamp(audio.Volume, 0f, 1f);
                draw.AddRectFilled(new Vector2(sx, cyv - 3 * u), new Vector2(sx + sw, cyv + 3 * u), Color(.13f, .19f, .33f), 3 * u);
                draw.AddRectFilled(new Vector2(sx, cyv - 3 * u), new Vector2(sx + sw * level, cyv + 3 * u), AccentBlue, 3 * u);
                draw.AddCircleFilled(new Vector2(sx + sw * level, cyv), 8 * u, White, 20);
                string vtxt = (int)(level * 100) + "%";
                TxC(vtxt, x + pw - pad - Tw(vtxt, 16, true), cyv, 16, true, Soft);
                ry += rowH + gap;
                continue;
            }
            if (row.Id == "volume") continue;
            if (row.Id == "bitrate")
            {
                BitrateSlider("##qbitrate", x + pad, ry + rowH / 2, bw, rowH, x + pw - pad, 16);
                ry += rowH + gap;
                continue;
            }
            if (Ui("qs_" + row.Id, x + pad, ry, bw, rowH, row.Label, row.Glyph, row.Hint, active: row.Active, danger: row.Danger, fs: 17))
            {
                row.Do();
                if (player is null) return;   // Disconnect ended the session in the middle of the frame
            }
            ry += rowH + gap;
        }
        // state and live numbers
        string state = (player!.HasDecodedFrame ? "Connected" : "Connecting") + $"  \u2022  {ShownFps():F0} FPS";
        if (usbVideoMeter is not null) { var r = usbVideoMeter.Snapshot(); if (r.Seconds >= 1) state += $"  \u2022  {r.RecentMbps:F1} Mb/s"; }
        var stateLines = Wrap(state, 14, false, bw);
        TxWrap(stateLines, x + pad, y + h - 26 * u - (stateLines.Count - 1) * LineHeight(14), 14, false, Dim);
    }

    // USB bitrate: the far left is Auto (the console finds the highest rate that keeps every game frame), then
    // 5 to 40 Mb/s. The console applies a change between two frames; SyncUsbBitrate sends it.
    const int BitrateSteps = 36;   // 0 = Auto, n = n + 4 Mb/s
    // cy is the slider's centre line; the control takes rowH of height. Mouse drag, or Left/Right while it has the keyboard or
    // controller focus (1 Mb/s per press; Left from 5 goes to Auto).
    void BitrateSlider(string id, float x, float cy, float bw, float rowH, float right, float textSize)
    {
        float sx = x + 38 * u, sw = bw - 38 * u - 92 * u;
        Glyph("gauge", new Vector2(x + 12 * u, cy), 22 * u, Soft);
        int kbps = Program.Options.UsbBitrateKbps;
        int step = kbps <= 0 ? 0 : Math.Clamp(kbps / 1000 - 4, 1, BitrateSteps);
        ImGui.SetCursorScreenPos(new Vector2(sx - 10 * u, cy - rowH / 2));
        ImGui.InvisibleButton(id, new Vector2(sw + 20 * u, rowH));
        if (ImGui.IsItemHovered()) Hint("USB bitrate: how much picture detail the Switch sends each second. Auto picks the highest rate that still keeps every game frame. Higher fixed rates look sharper but can drop frames.");
        int chosen = step;
        if (ImGui.IsItemActive())
            chosen = (int)MathF.Round(Math.Clamp((ImGui.GetIO().MousePos.X - sx) / sw, 0f, 1f) * BitrateSteps);
        if (ImGui.IsItemFocused())
        {
            draw.AddRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), Color(.42f, .76f, 1), 10 * u, ImDrawFlags.RoundCornersAll, 2 * u);
            if (ImGui.IsKeyPressed(ImGuiKey.LeftArrow)) chosen = Math.Max(0, step - 1);
            else if (ImGui.IsKeyPressed(ImGuiKey.RightArrow)) chosen = Math.Min(BitrateSteps, step + 1);
        }
        if (chosen != step)
        {
            step = chosen;
            Program.Options.UsbBitrateKbps = step == 0 ? 0 : (step + 4) * 1000;
            if (!ImGui.IsItemActive()) SaveSettings();   // a key press; a drag saves when it ends
        }
        if (ImGui.IsItemDeactivated()) SaveSettings();
        float level = step / (float)BitrateSteps;
        draw.AddRectFilled(new Vector2(sx, cy - 3 * u), new Vector2(sx + sw, cy + 3 * u), Color(.13f, .19f, .33f), 3 * u);
        draw.AddRectFilled(new Vector2(sx, cy - 3 * u), new Vector2(sx + sw * level, cy + 3 * u), AccentBlue, 3 * u);
        draw.AddCircleFilled(new Vector2(sx + sw * level, cy), 9 * u, White, 20);
        draw.AddCircle(new Vector2(sx + sw * level, cy), 9 * u, AccentBlue, 20, 2.4f * u);
        string text = UsbBitrateText(false);
        TxC(text, right - Tw(text, textSize, true), cy, textSize, true, Soft);
    }

    // A hint for the control under the mouse: call while it is hovered; drawn last (DrawHoverHint) as a small card beside the mouse
    // with the text wrapped to a readable width, never one line across the window.
    string? hoverHint;
    void Hint(string text) => hoverHint = text;
    void DrawHoverHint()
    {
        string? text = hoverHint;
        hoverHint = null;
        var mouse = ImGui.GetIO().MousePos;
        if (string.IsNullOrEmpty(text)) return;
        var saved = draw;
        draw = ImGui.GetForegroundDrawList();
        var screen = ImGui.GetIO().DisplaySize;
        float pad = 12 * u, maxW = Math.Min(360 * u, screen.X - 32 * u);
        var lines = Wrap(text, 15, false, maxW - pad * 2);
        float w = Math.Min(maxW, System.Linq.Enumerable.Max(lines, l => Tw(l, 15)) + pad * 2), h = lines.Count * LineHeight(15) + pad * 2 - 4 * u;
        float x = Math.Clamp(mouse.X + 18 * u, 8 * u, screen.X - w - 8 * u);
        float y = mouse.Y + 22 * u + h > screen.Y - 8 * u ? mouse.Y - h - 12 * u : mouse.Y + 22 * u;
        draw.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + h), Color(.05f, .075f, .15f, .98f), 10 * u);
        draw.AddRect(new Vector2(x, y), new Vector2(x + w, y + h), EdgeLine, 10 * u, ImDrawFlags.RoundCornersAll, 1.2f * u);
        TxWrap(lines, x + pad, y + pad - 2 * u, 15, false, Soft);
        draw = saved;
    }

    void Card(float x, float y, float w, float h)
    {
        draw.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + h), PanelFill, 16 * u);
        draw.AddRect(new Vector2(x, y), new Vector2(x + w, y + h), EdgeLine, 16 * u, ImDrawFlags.RoundCornersAll, 1.3f * u);
    }

    void SidePanel(float x, float y, float w, float h)
    {
        float pad = 14 * u, gap = 10 * u;
        // connection card
        bool bridgeOnline = bridge?.Online == true;
        int viewerCount = bridge?.ViewerCount ?? 0;
        string bridgeId = usbSource?.SessionId ?? "", bridgePassword = usbSource?.SessionPassword ?? "";
        string title = usbSession ? (bridgeOnline ? "Bridge Mode" : "USB Viewer") : Hidden(status);
        string viewerHint = viewersOpen ? "Hide" : "Show";
        string line1 = bridgeOnline ? (viewerCount == 0 ? "Waiting for a viewer" : viewerCount == 1 ? $"1 viewer connected • {viewerHint}" : $"{viewerCount} viewers connected • {viewerHint}")
            : browser is not null && browser.HasBrowser ? "Browser connected • Controls allowed automatically"
            : bridgeStarting is not null || browserStarting is not null ? "Starting sharing..." : usbSession ? Hidden(status) : "Remote play";
        string pad1 = controller is null ? "No controller target" : !Program.Options.DesktopGamepad ? "Gamepad forwarding off" : appControlOn ? "Controller: moving the app" : (usbSession ? "USB • " : "") + controller.Name;
        float tx = x + pad + 44 * u + 8 * u, tw = w - (tx - x) - pad;
        var titleLines = Wrap(title, 21, true, tw);
        var detailLines = Wrap(line1, 15, false, tw);
        var padLines = Wrap(pad1, 17, false, w - pad * 2 - 40 * u);
        // The ID and password a viewer joins with, so the Switch app is not needed to read them.
        var loginLines = bridgeOnline ? Wrap($"ID: {Sens(bridgeId)}    PASS: {Sens(bridgePassword)}", 18, true, w - pad * 2) : new List<string>();
        float loginH = loginLines.Count == 0 ? 0 : loginLines.Count * LineHeight(18) + 8 * u;
        float titleExtra = (titleLines.Count - 1) * LineHeight(21), detailExtra = (detailLines.Count - 1) * LineHeight(15);
        float loginTop = y + 40 * u + titleExtra + detailExtra + 24 * u;
        float dividerY = y + 70 * u + titleExtra + detailExtra + loginH, padY = y + 94 * u + titleExtra + detailExtra + loginH;
        float cardH = 118 * u + titleExtra + detailExtra + loginH + (padLines.Count - 1) * LineHeight(17);
        Card(x, y, w, cardH);
        Glyph("plug", new Vector2(x + pad + 17 * u, y + 34 * u), 34 * u, Soft);
        TxWrap(titleLines, tx, y + 12 * u, 21, true);
        TxWrap(detailLines, tx, y + 40 * u + titleExtra, 15, false, bridgeOnline && viewerCount > 0 ? AccentBlue : Dim);
        if (bridgeOnline && viewerCount > 0)
        {
            ImGui.SetCursorScreenPos(new Vector2(tx, y + 38 * u + titleExtra));
            if (ImGui.InvisibleButton("##viewers", new Vector2(tw, detailLines.Count * LineHeight(15) + 4 * u))) viewersOpen = !viewersOpen;
        }
        TxWrap(loginLines, x + pad, loginTop, 18, true, White);
        draw.AddLine(new Vector2(x + pad, dividerY), new Vector2(x + w - pad, dividerY), EdgeLine, 1.2f * u);
        Glyph("pad", new Vector2(x + pad + 14 * u, padY), 24 * u, Good);
        TxWrap(padLines, x + pad + 36 * u, padY - 17 * u * TextScale * .5f, 17, false, Soft);

        // session controls
        float cy = y + cardH + gap;
        // Screenshot / recording notice: under Disconnect, in the pop-up style (it used to be one line of small text).
        string nTitle = "", nDetail = ""; uint nCol = AccentBlue;
        if (recorder is not null) { nTitle = "Recording"; nDetail = Path.GetFileName(recordingPath); nCol = Bad; }
        else if (ImGui.GetTime() < sidebarNotice.Until)
        {
            (nTitle, nDetail, nCol) = (sidebarNotice.Text, sidebarNotice.Detail, sidebarNotice.Accent);
            if (nDetail.Contains('\\') || nDetail.Contains('/')) nDetail = Path.GetFileName(nDetail);
        }
        float noticeH = nTitle.Length > 0 ? NoticeHeight(Hidden(nTitle), Hidden(nDetail), w - pad * 2, 18, 13) : 0;
        float footerH = 44 * u /*disconnect*/ + (noticeH > 0 ? 8 * u + noticeH /*screenshot / recording card*/ : 0) + gap * 2, sliderH = 44 * u;
        // The panel keeps its proportions at every window size: all sizes are fixed multiples of u, nothing stretches to the window height.
        float rowH = 30 * u, rowGap = 6 * u;
        bool bitrateSlider = usbSource?.SupportsVideoBitrate == true;
        float controlsH = 34 * u + 7 * (rowH + rowGap) + sliderH * (bitrateSlider ? 2 : 1) + footerH - gap;
        Card(x, cy, w, controlsH);
        panelDesignHeight = (cy + controlsH - y) / u + 4;
        Tx("Session Controls", x + pad, cy + 8 * u, 20, true);
        float ry = cy + 34 * u, bw = w - pad * 2;
        if (Ui("sc_full", x + pad, ry, bw, rowH, Program.SdlCtx.IsFullscreen ? "Exit Fullscreen" : "Fullscreen", "full", Program.SdlCtx.IsFullscreen ? "Esc" : "F", fs: 18)) Program.SdlCtx.SetFullScreen(!Program.SdlCtx.IsFullscreen); ry += rowH + rowGap;
        if (Ui("sc_shot", x + pad, ry, bw, rowH, "Screenshot", "cam", "S", fs: 18)) Screenshot(); ry += rowH + rowGap;
        if (Ui("sc_rec", x + pad, ry, bw, rowH, recorder is null ? "Record" : "Stop Recording", recorder is null ? "rec" : "stop", "R", fs: 18, glyphColor: Bad, active: false, danger: recorder is not null)) ToggleRecording(); ry += rowH + rowGap;
        if (Ui("sc_rot", x + pad, ry, bw, rowH, "Rotate View", "rot", "T", fs: 18)) Rotate(); ry += rowH + rowGap;
        if (Ui("sc_home", x + pad, ry, bw, rowH, "Home", "home", "", fs: 18)) controller?.TapHome(ImGui.GetTime()); ry += rowH + rowGap;
        if (Ui("sc_pad", x + pad, ry, bw, rowH, Program.Options.DesktopGamepad ? "Controller: On" : "Controller: Off", "pad", "", fs: 18, active: Program.Options.DesktopGamepad))
        { ToggleControllerForwarding(); }
        ry += rowH + rowGap;
        if (Ui("sc_fps", x + pad, ry, bw, rowH, "FPS overlay", "gauge", Program.Options.ShowFpsOverlay ? "On" : "Off", fs: 18, active: Program.Options.ShowFpsOverlay))
        { Program.Options.ShowFpsOverlay = !Program.Options.ShowFpsOverlay; SaveSettings(); }
        ry += rowH + rowGap;
        // volume
        if (player!.Manager.AudioTarget is { } audio)
        {
            float cyv = ry + sliderH / 2 - 3 * u, sx = x + pad + 38 * u, sw = bw - 38 * u - 58 * u;
            Glyph("vol", new Vector2(x + pad + 12 * u, cyv), 24 * u, Soft);
            ImGui.SetCursorScreenPos(new Vector2(sx - 10 * u, cyv - 16 * u));
            ImGui.InvisibleButton("##volume", new Vector2(sw + 20 * u, 32 * u));
            if (ImGui.IsItemActive()) audio.Volume = Math.Clamp((ImGui.GetIO().MousePos.X - sx) / sw, 0f, 1f);
            VolumeByKeys(audio);
            float level = Math.Clamp(audio.Volume, 0f, 1f);
            draw.AddRectFilled(new Vector2(sx, cyv - 3 * u), new Vector2(sx + sw, cyv + 3 * u), Color(.13f, .19f, .33f), 3 * u);
            draw.AddRectFilled(new Vector2(sx, cyv - 3 * u), new Vector2(sx + sw * level, cyv + 3 * u), AccentBlue, 3 * u);
            draw.AddCircleFilled(new Vector2(sx + sw * level, cyv), 9 * u, White, 20);
            draw.AddCircle(new Vector2(sx + sw * level, cyv), 9 * u, AccentBlue, 20, 2.4f * u);
            string vtxt = (int)(level * 100) + "%";
            TxC(vtxt, x + w - pad - Tw(vtxt, 17, true), cyv, 17, true, Soft);
        }
        ry += sliderH;
        if (bitrateSlider) { BitrateSlider("##usbbitrate", x + pad, ry + sliderH / 2 - 3 * u, bw, 32 * u, x + w - pad, 17); ry += sliderH; }
        if (Ui("sc_disc", x + pad, ry, bw, 44 * u, "Disconnect", "power", "", danger: true, fs: 19)) { UserDisconnect(); return; }
        if (nTitle.Length > 0) DrawNotice(x + pad, ry + 44 * u + 8 * u, bw, noticeH, nTitle, nDetail, nCol, 1, 18, 13);
    }

    // The live numbers shown in the Stream info card.
    (string Fps, string Received, string Rate, string RateAverage, string State, uint StateColor, string Codec) LiveNumbers()
    {
        string fpsText = $"{ShownFps():F0} FPS", received = "", rate = "", rateAverage = "";
        if (usbVideoMeter is not null)
        {
            var r = usbVideoMeter.Snapshot();
            received = $"{usbVideoMeter.ReceivedFps():F0} FPS";
            rate = r.Seconds < 1 ? "measuring…" : $"{r.RecentMbps:F1} Mb/s";
            if (r.Seconds >= 1) rateAverage = $"  (avg {r.AverageMbps:F1})";
        }
        bool reconnecting = status.Contains("reconnecting", StringComparison.OrdinalIgnoreCase);
        string state = reconnecting ? "Reconnecting" : player!.HasDecodedFrame ? "Connected" : "Connecting";
        return (fpsText, received, rate, rateAverage, state, reconnecting || !player.HasDecodedFrame ? Warn : Good, player.Manager.HasVideo ? "H.264" : "Audio only");
    }

    // ---- Stream info: the connection state, numbers and browser links, opened from the top bar ----
    bool infoOpen;
    Vector2 infoMin, infoMax;   // the button's rectangle, so a click on it is not also "a click outside the card"
    void StreamInfoCard(float W, float topH)
    {
        var (fps, received, rate, average, state, stateColor, codec) = LiveNumbers();
        var local = browser?.Link;
        var pub = browser?.PublicLink;
        string averageText = average.Trim().TrimStart('(').TrimEnd(')').Replace("avg ", "");
        var rows = new List<(string Label, string Value, uint Color)>
        {
            ("Connection", state, stateColor), ("Frame rate shown", fps, White),
        };
        if (received.Length > 0) rows.Add(("From the console", received, White));
        rows.Add(("Input resolution", InputResolution(), White));
        rows.Add(("Viewer resolution", ViewerResolution(), White));
        rows.Add(("Bit rate", rate.Length > 0 ? rate : "Not measured", White));
        if (averageText.Length > 0) rows.Add(("Average bit rate", averageText + " Mb/s", White));
        if (usbSource?.SupportsVideoBitrate == true) rows.Add(("USB bitrate setting", UsbBitrateText(true), White));
        rows.Add(("Video", codec, White));
        float pad = 18 * u, rowH = 34 * u, linkH = 58 * u, headH = 44 * u;
        int links = (local is not null ? 1 : 0) + (pub is not null ? 1 : 0);
        string noLinks = browserStarting is not null ? "Starting browser sharing..." : "Browser sharing is off";
        float w = Math.Min(W - 24 * u, 470 * u);
        float h = headH + rows.Count * rowH + 14 * u + (links > 0 ? links * linkH : rowH) + pad;
        float x = Math.Max(12 * u, infoMax.X - w), y = topH + 8 * u;
        draw.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + h), Color(.05f, .075f, .15f), 16 * u);   // opaque: the panel behind must not show through
        Card(x, y, w, h);
        Tx("Stream info", x + pad, y + 10 * u, 20, true);
        float ry = y + headH;
        foreach (var (label, value, color) in rows)
        {
            TxC(label, x + pad, ry + rowH / 2, 16, false, Dim);
            TxC(value, x + w - pad - Tw(value, 18, true), ry + rowH / 2, 18, true, color);
            ry += rowH;
        }
        draw.AddLine(new Vector2(x + pad, ry + 6 * u), new Vector2(x + w - pad, ry + 6 * u), EdgeLine, 1.2f * u);
        ry += 14 * u;
        void LinkRow(string tag, string glyph, Uri link)
        {
            float cy = ry + linkH / 2, bh = 38 * u, bx = x + w - pad;
            Glyph(glyph, new Vector2(x + pad + 11 * u, cy), 22 * u, Soft);
            Tx(tag, x + pad + 30 * u, cy - 17 * u, 13, false, Dim);
            Tx(Sens(link.Authority), x + pad + 30 * u, cy - 2 * u, 18, true);
            if (!Program.Options.StreamerMode) { bx -= 38 * u; if (Ui("info_qr_" + tag, bx, cy - bh / 2, 38 * u, bh, "QR code", "qr", iconOnly: true, active: qrTag == tag)) qrTag = qrTag == tag ? null : tag; bx -= 6 * u; }
            bx -= 38 * u; if (Ui("info_copy_" + tag, bx, cy - bh / 2, 38 * u, bh, "Copy", "copy", iconOnly: true)) { ImGui.SetClipboardText((browser?.SessionLink(link) ?? link).ToString()); Notify(tag + " link copied", "Joins without a password for this USB session", Good, 3); }
            bx -= 6 * u;
            bx -= 38 * u; if (Ui("info_open_" + tag, bx, cy - bh / 2, 38 * u, bh, "Open", "ext", iconOnly: true)) SystemUtil.OpenURL((browser?.SessionLink(link) ?? link).ToString());
            ry += linkH;
        }
        if (local is not null) LinkRow("Local", "wifi", local);
        if (pub is not null) LinkRow("Public", "globe", pub);
        if (links == 0) TxC(noLinks, x + pad, ry + rowH / 2, 17, false, Dim);
        // a click away from the card, or Esc, puts it away
        var mouse = ImGui.GetIO().MousePos;
        bool onCard = mouse.X >= x && mouse.X <= x + w && mouse.Y >= y && mouse.Y <= y + h;
        bool onButton = mouse.X >= infoMin.X && mouse.X <= infoMax.X && mouse.Y >= infoMin.Y && mouse.Y <= infoMax.Y;
        if (ImGui.IsKeyPressed(ImGuiKey.Escape, false) || ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !onCard && !onButton) infoOpen = false;
    }

    // The "show UI" button while the interface is hidden: semi-transparent, draggable, a click brings the UI back.
    void FloatingShow(Vector2 size)
    {
        float d = 54 * u;
        if (floatPos.X < 0) floatPos = new Vector2(size.X - d - 24 * u, 22 * u);
        floatPos = Vector2.Clamp(floatPos, Vector2.Zero, Vector2.Max(Vector2.Zero, size - new Vector2(d)));
        ImGui.SetCursorScreenPos(floatPos);
        ImGui.InvisibleButton("##showui", new Vector2(d));
        bool hot = ImGui.IsItemHovered(), active = ImGui.IsItemActive();
        if (ImGui.IsItemActivated()) { floatStart = ImGui.GetIO().MousePos; floatMoved = false; }
        if (active)
        {
            if ((ImGui.GetIO().MousePos - floatStart).Length() > 6 * u) floatMoved = true;
            if (floatMoved) floatPos += ImGui.GetIO().MouseDelta;
        }
        bool clicked = ImGui.IsItemDeactivated() && !floatMoved && hot;
        float a = hot || active ? .92f : .42f;
        var c = floatPos + new Vector2(d / 2);
        draw.AddCircleFilled(c, d / 2, Color(.05f, .08f, .16f, a * .9f), 36);
        draw.AddCircle(c, d / 2, Color(.12f, .62f, .98f, a), 36, 2.4f * u);
        float ls = d * .56f, lw = ls * logo!.Width / logo.Height;
        draw.AddImage(logo.Texture, c - new Vector2(lw, ls) / 2, c + new Vector2(lw, ls) / 2, Vector2.Zero, Vector2.One, ImGui.ColorConvertFloat4ToU32(new Vector4(1, 1, 1, Math.Min(1, a + .1f))));
        if (hot && !active) { string tip = "Show UI (H) • drag to move"; float tw = Tw(tip, 15); Tx(tip, Math.Clamp(floatPos.X + d / 2 - tw / 2, 6, size.X - tw - 6), floatPos.Y + d + 6 * u, 15, false, Soft); }
        if (clicked) hideText = false;
    }
}
