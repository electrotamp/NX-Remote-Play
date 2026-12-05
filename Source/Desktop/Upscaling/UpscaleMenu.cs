using ImGuiNET;
using NxRemotePlay.Client.Upscaling;
using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using static SDL2.SDL;

namespace NxRemotePlay.Client.GUI
{
    // The in-stream menu for picture upscaling: a top-bar button opens a card with the choices from the lightest to the strongest
    // (UpscaleLadder), the chosen family's levels, and the settings that apply to all of them. Everything changes live, so the picture
    // can be compared while choosing; every row has a hint with what it does and what actually runs. Part of the Upscaling module.
    internal sealed partial class DesktopView
    {
        bool upscaleOpen;
        Vector2 upscaleMin, upscaleMax;   // the button's rectangle, so a click on it is not also "a click outside the card"
        float upscaleCardH, upscaleRowsH;   // last frame's card height and the part of it the choice rows took

        // The U key and the controller panel's "Next upscaling": the next choice, applied at once, with the result shown.
        void CycleUpscaling()
        {
            var o = Program.Options;
            o.UpscaleMethod = UpscaleEngine.Cycle(o.UpscaleMethod, 1);
            SaveSettings();
            Notify("Upscaling: " + UpscaleEngine.Label(o.UpscaleMethod), o.UpscaleMethod == UpscaleMethodId.Off ? "" : "Press U for the next one", AccentBlue, group: "upscale");
        }

        bool MouseIn(float x, float y, float w, float h)
        {
            var m = ImGui.GetIO().MousePos;
            return m.X >= x && m.X < x + w && m.Y >= y && m.Y < y + h;
        }

        void UpscaleCard(float W, float topH)
        {
            var o = Program.Options;
            var chosenFamily = UpscaleLadder.Find(o.UpscaleMethod)?.Family;
            bool neural = UpscaleEngine.Methods.FirstOrDefault(m => m.Id == o.UpscaleMethod)?.Cost == UpscaleCost.Neural;
            bool offerTensorRt = neural && o.UpscaleNeuralEngine == NeuralEngine.TensorRtRtx && (NeuralEngines.Installing || NeuralEngines.InstallStatus.Length > 0 || NeuralEngines.WhyNoTensorRt() == "not installed");
            bool openGl = false;
            try { SDL_GetRendererInfo(Program.SdlCtx.RendererHandle, out var info); openGl = Marshal.PtrToStringAnsi(info.name) == "opengl"; } catch (Exception) { }

            float pad = 18 * u, headH = 46 * u, stepH = 42 * u, levelH = 40 * u;
            float w = Math.Min(W - 24 * u, 470 * u), inner = w - pad * 2;
            string now = o.UpscaleMethod == UpscaleMethodId.Off && o.UpscaleFrames <= 1 ? "Now: plain stretch" :
                "Now: " + (UpscaleEngine.ActiveMethod is { } running ? UpscaleLadder.Name(running) : UpscaleLadder.Name(o.UpscaleMethod)) +
                (UpscaleEngine.Interpolating ? " with extra frames" : "") + (UpscaleEngine.ShownRate is { } rate ? $", {rate:F0} pictures a second" : "");
            var nowLines = Wrap(now, 15, true, inner);
            string summary = o.UpscaleMethod is UpscaleMethodId.Off ? "The picture is stretched to the window with plain smoothing." :
                o.UpscaleMethod is UpscaleMethodId.Auto ? "Picks a sharpening method your graphics card runs easily." : chosenFamily?.Plain ?? "";
            var summaryLines = Wrap(summary, 14, false, inner);
            string restart = !openGl && (o.UpscaleMethod != UpscaleMethodId.Off || o.UpscaleFrames > 1) ? "Needs the OpenGL graphics mode: restart the app to turn it on." : "";
            var restartLines = restart.Length > 0 ? Wrap(restart, 14, true, inner) : new System.Collections.Generic.List<string>();
            float textH = (nowLines.Count + summaryLines.Count + restartLines.Count) * LineHeight(15) + 16 * u;
            int rowCount = 2 + UpscaleLadder.Families.Length;
            bool showLevels = chosenFamily is { Levels.Length: > 1 };
            float fixedH = headH + (showLevels ? levelH : 0) + (neural ? 5 : 4) * stepH + (offerTensorRt ? stepH : 0) + 22 * u + textH + pad;
            float available = ImGui.GetIO().DisplaySize.Y - topH - 24 * u;
            if (upscaleCardH > 0) fixedH = upscaleCardH - upscaleRowsH;   // everything but the choice rows, as measured last frame
            float rowH = Math.Clamp((available - fixedH) / rowCount, 26 * u, 40 * u);
            float h = fixedH + rowCount * rowH;
            float x = Math.Max(12 * u, upscaleMax.X - w), y = topH + 8 * u;
            draw.AddRectFilled(new Vector2(x, y), new Vector2(x + w, y + h), Color(.05f, .075f, .15f), 16 * u);   // opaque: the picture behind must not show through
            Card(x, y, w, h);
            Tx("Picture upscaling", x + pad, y + 10 * u, 20, true);
            Tx("lightest at the top, strongest at the bottom", x + pad + Tw("Picture upscaling", 20, true) + 12 * u, y + 15 * u, 13, false, Dim);

            float ry = y + headH;
            // one row per family; the chosen family's levels sit right under it
            void Row(string id, string name, string tag, string hint, bool chosen, string? unavailable, Action choose)
            {
                string label = name + (unavailable is not null ? "  (not on this card)" : "");
                if (Ui("up_" + id, x + pad, ry + 2 * u, inner, rowH - 4 * u, label, chosen ? "gauge" : "", tag, active: chosen, fs: 17) && unavailable is null && !chosen) choose();
                if (ImGui.IsItemHovered()) Hint(hint + (unavailable is not null ? " Not available here: " + unavailable + "." : ""));
                ry += rowH;
            }
            Row("off", "Off", "", "No upscaling: the picture is stretched to the window with plain smoothing, as without this menu.", o.UpscaleMethod == UpscaleMethodId.Off, null, () => { o.UpscaleMethod = UpscaleMethodId.Off; SaveSettings(); });
            Row("auto", "Auto", "", "Lets the app choose: the best sharpening method your graphics card runs easily (FSR 1 where it can run, then SGSR 1, then Lanczos).", o.UpscaleMethod == UpscaleMethodId.Auto, null, () => { o.UpscaleMethod = UpscaleMethodId.Auto; SaveSettings(); });
            foreach (var family in UpscaleLadder.Families)
            {
                bool chosen = ReferenceEquals(family, chosenFamily);
                var runnable = family.Levels.Where(l => UpscaleEngine.WhyUnavailable(l.Id) is null).ToArray();
                string? unavailable = runnable.Length == 0 ? UpscaleEngine.WhyUnavailable(family.Levels[0].Id) : null;
                var auto = runnable.FirstOrDefault(l => l.Name == "Auto");
                int numbered = family.Levels.Count(l => l.Name != "Auto");
                string tag = family.Levels.Length > 1 ? (auto is not null || family.Levels.Any(l => l.Name == "Auto") ? "Auto + " : "") + numbered + " levels" : "";
                string hint = family.Plain + " What runs: " + family.Technical;
                // choosing a family starts at Auto where it has one, else its middle level (the lighter one of two), so the first pick is
                // a fair sample
                var start = auto ?? (runnable.Length > 0 ? runnable[(runnable.Length - 1) / 2] : family.Levels[0]);
                Row(family.Name.Replace(' ', '_'), family.Name, tag, hint, chosen, unavailable, () => { o.UpscaleMethod = start.Id; SaveSettings(); });
                if (chosen && showLevels)
                {
                    // the levels, light to max, as one segmented bar
                    // a word (Auto, Light, Max) gets the room it needs; numbered levels share the rest
                    float span = inner - 8 * u, sy = ry + 2 * u;
                    bool digits = family.Levels.Any(l => char.IsDigit(l.Name[0]));
                    float wordsW = digits ? family.Levels.Where(l => !char.IsDigit(l.Name[0])).Sum(l => Tw(l.Name, 15, true) + 50 * u) : 0;
                    int digitCount = family.Levels.Count(l => char.IsDigit(l.Name[0]));
                    float digitW = digits ? (span - wordsW) / Math.Max(1, digitCount) : span / family.Levels.Length;
                    float sx = x + pad + 8 * u;
                    for (int i = 0; i < family.Levels.Length; i++)
                    {
                        var level = family.Levels[i];
                        float segW = digits && !char.IsDigit(level.Name[0]) ? Tw(level.Name, 15, true) + 50 * u : digitW;
                        string? why = UpscaleEngine.WhyUnavailable(level.Id);
                        bool on = o.UpscaleMethod == level.Id;
                        float cellX = sx; sx += segW;
                        if (Ui("uplevel_" + level.Id, cellX, sy, segW - 4 * u, levelH - 6 * u, level.Name, "", "", active: on, fs: 15) && why is null && !on)
                        {
                            o.UpscaleMethod = level.Id;
                            SaveSettings();
                        }
                        if (ImGui.IsItemHovered()) Hint($"{family.Name}, {UpscaleLadder.LevelName(family, level)}: {level.Technical}." + (why is not null ? " Not available here: " + why + "." : ""));
                    }
                    ry += levelH;
                }
            }

            draw.AddLine(new Vector2(x + pad, ry + 6 * u), new Vector2(x + w - pad, ry + 6 * u), EdgeLine, 1.2f * u);
            ry += 14 * u;

            // a setting row: label on the left, - value + on the right; the hint covers the whole row
            bool Setting(string id, string label, string value, string hint, out int direction)
            {
                float cy = ry + stepH / 2, bh = 34 * u, bw = 38 * u, bx = x + w - pad;
                if (MouseIn(x + pad, ry, inner, stepH)) Hint(hint);
                TxC(label, x + pad, cy, 16, false, Dim);
                bx -= bw; bool plus = Ui("upset_plus_" + id, bx, cy - bh / 2, bw, bh, "+", fs: 21);
                float valueW = Math.Max(120 * u, Tw(value, 16, true) + 16 * u);
                bx -= valueW; TxC(value, bx + valueW / 2 - Tw(value, 16, true) / 2, cy, 16, true);
                bx -= bw; bool minus = Ui("upset_minus_" + id, bx, cy - bh / 2, bw, bh, "-", fs: 21);
                ry += stepH;
                direction = plus ? 1 : minus ? -1 : 0;
                return direction != 0;
            }

            int outIndex = Math.Max(0, Array.IndexOf(UpscaleEngine.OutputHeights, o.UpscaleOutputHeight));
            if (Setting("output", "Output resolution", UpscaleEngine.OutputLabel(UpscaleEngine.OutputHeights[outIndex]),
                "The size the picture is made at before it is fitted to your window. Auto: the window's own size (the AI choices double the Switch's picture). 1080p, 1440p or 4K: always made at that size; a smaller size is lighter on the graphics card, a larger one can look finer on a big screen.", out int d)
                && outIndex + d >= 0 && outIndex + d < UpscaleEngine.OutputHeights.Length)
            {
                o.UpscaleOutputHeight = UpscaleEngine.OutputHeights[outIndex + d];
                SaveSettings();
            }
            bool doubled = o.UpscaleFrames > 1;
            if (Setting("frames", "Extra frames", doubled ? "2x (smoother)" : "Off",
                "Adds a made-up picture between every two from the Switch, so motion looks smoother: 30 fps games show at 60, 60 fps games at 120 (on a screen that fast). Everything is shown one frame later, so controls feel slightly slower. Works with every choice above, and on its own. What runs: RIFE 4.25 lite works out the motion on a small copy, then the full pictures are moved along it and blended.", out d)
                && (d > 0) != doubled)
            {
                o.UpscaleFrames = doubled ? 0 : 2;
                SaveSettings();
            }
            // AI choices: what runs the networks (Auto, DirectML, NVIDIA TensorRT when its files are installed)
            if (neural)
            {
                var engines = Enum.GetValues<NeuralEngine>();
                int index = Math.Max(0, Array.IndexOf(engines, o.UpscaleNeuralEngine));
                string? missing = NeuralEngines.WhyNoTensorRt();
                string value = NeuralEngines.Label(engines[index]) + (engines[index] == NeuralEngine.TensorRtRtx && missing is not null ? " (" + missing + ")" : "");
                if (Setting("engine", "AI engine", value,
                    "What runs the AI networks. Auto uses NVIDIA TensorRT when it is installed and the card is an RTX 30 series or newer, otherwise DirectML. DirectML works on any DirectX 12 card (AMD, Intel, NVIDIA). TensorRT is NVIDIA's own and can be faster on RTX cards; it is a separate download under NVIDIA's licence.", out d)
                    && index + d >= 0 && index + d < engines.Length)
                {
                    o.UpscaleNeuralEngine = engines[index + d];
                    SaveSettings();
                }
            }
            // TensorRT chosen but not installed: NVIDIA's package is fetched only when asked
            if (offerTensorRt)
            {
                float cy = ry + stepH / 2, bh = 34 * u;
                string state = NeuralEngines.InstallStatus;
                if (NeuralEngines.Installing || state == "installed")
                    TxC("NVIDIA TensorRT: " + state, x + pad, cy, 15, true, Soft);
                else if (Ui("up_get_tensorrt", x + pad, cy - bh / 2, inner, bh, "Download NVIDIA TensorRT (" + NeuralEngines.DownloadSize + ", NVIDIA licence)" + (state.Length > 0 ? " - " + state : ""), "", "", fs: 15))
                    NeuralEngines.StartInstall();
                ry += stepH;
            }
            if (Setting("sharpness", "Sharpness", o.UpscaleStrength.ToString(),
                "How strong the final sharpening is, from 0 (softest) to 100. 75 is a good start; higher looks crisper but can draw outlines around bright text.", out d))
            {
                o.UpscaleStrength = Math.Clamp(o.UpscaleStrength + d * 5, 0, 100);
                SaveSettings();
            }
            if (Setting("denoise", "Noise reduction", o.UpscaleDenoise == 0 ? "Off" : o.UpscaleDenoise.ToString(),
                "Calms the flicker and blocky shimmer that video compression leaves in still areas, by comparing each picture with the one before (moving parts are not smeared). 0 is off. Adds a little graphics-card work; the app switches it off by itself if the card cannot keep up.", out d))
            {
                o.UpscaleDenoise = Math.Clamp(o.UpscaleDenoise + d * 5, 0, 100);
                SaveSettings();
            }

            draw.AddLine(new Vector2(x + pad, ry + 4 * u), new Vector2(x + w - pad, ry + 4 * u), EdgeLine, 1.2f * u);
            ry += 10 * u;
            float nowTop = ry;
            ry += TxWrap(nowLines, x + pad, ry, 15, true, Soft);
            if (MouseIn(x + pad, nowTop, inner, ry - nowTop)) Hint("What is running in detail: " + (o.UpscaleMethod == UpscaleMethodId.Off && o.UpscaleFrames <= 1 ? "plain stretch" : UpscaleEngine.Status));
            ry += TxWrap(summaryLines, x + pad, ry, 14, false, Dim);
            if (restartLines.Count > 0) ry += TxWrap(restartLines, x + pad, ry, 14, true, Warn);
            upscaleCardH = ry - y + pad; upscaleRowsH = rowCount * rowH;

            // a click away from the card, or Esc, puts it away
            var mouse = ImGui.GetIO().MousePos;
            bool onCard = mouse.X >= x && mouse.X <= x + w && mouse.Y >= y && mouse.Y <= y + h;
            bool onButton = mouse.X >= upscaleMin.X && mouse.X <= upscaleMax.X && mouse.Y >= upscaleMin.Y && mouse.Y <= upscaleMax.Y;
            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false) || ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !onCard && !onButton) upscaleOpen = false;
        }
    }
}
