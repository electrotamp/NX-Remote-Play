using NxRemotePlay.Client.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using static SDL2.SDL;

namespace NxRemotePlay.Client.Upscaling
{
    // Picture upscaling on the graphics card. The Switch sends 1280x720 or 1920x1080; when the picture is shown larger than that, the normal path
    // stretches it with plain bilinear filtering, which looks soft. With the OpenGL renderer this draws the picture itself:
    //   1. the decoded planes become RGB at the picture's own size,
    //   2. the chosen method (Methods/) enlarges it to the size it is shown at,
    //   3. the result is copied into the window.
    // Nothing is added to the stream and nothing changes on the Switch. Any problem drops to the normal stretch for the rest of the
    // session, and a method the card cannot run fast enough is replaced by a lighter one. The whole module lives in this folder; the
    // places that call it are listed in Upscaling/README.md.
    internal static unsafe class UpscaleEngine
    {
        const string PlanesToRgb = """
            #version 400 compatibility
            uniform sampler2D ty;
            uniform sampler2D tu;
            uniform sampler2D tv;
            uniform vec2 size;
            out vec4 o;
            void main() {
                vec2 q = gl_FragCoord.xy / size;
                float y = (texture(ty, q).r - 16.0 / 255.0) * (255.0 / 219.0);
                float u = (texture(tu, q).r - 128.0 / 255.0) * (255.0 / 224.0);
                float v = (texture(tv, q).r - 128.0 / 255.0) * (255.0 / 224.0);
                o = vec4(clamp(vec3(y + 1.5748 * v, y - 0.1873 * u - 0.4681 * v, y + 1.8556 * u), 0.0, 1.0), 1.0);
            }
            """;

        // copies the finished picture into the window rectangle (window rows count from the bottom, the picture from the top)
        const string Present = """
            #version 400 compatibility
            uniform sampler2D picture;
            uniform ivec4 place;   // x, y (from the top), window height
            out vec4 o;
            void main() {
                ivec2 p = ivec2(gl_FragCoord.x, place.z - 1 - gl_FragCoord.y) - place.xy;
                o = vec4(texelFetch(picture, p, 0).rgb, 1.0);
            }
            """;

        // Steps down when the average cost of a frame stays above this (a 60 fps frame is 16.7 ms, the rest of the app needs room).
        const double BudgetMilliseconds = 9.0;
        const int SampleEvery = 60, SamplesBeforeStepDown = 3;
        // pictures that really changed on screen (after interpolation and after a network that runs beside the picture)
        static readonly Stopwatch shownClock = new();
        static long shownKey = long.MinValue;
        static int shownSinceTick;
        static double shownRate;
        static (int W, int H) viewerSize;

        static readonly UpscaleMethod[] methods = { new LanczosMethod(), new Fsr1Method(), new Sgsr1Method(), new NisMethod(), new RtxVideoMethod(),
            new Anime4kMethod(UpscaleMethodId.Anime4kFast, "Anime4K Fast", "Anime4K's small networks (restore, then double): for cartoon and anime pictures. Medium load.", UpscaleCost.Medium, "Anime4K_Restore_CNN_S", "Anime4K_Upscale_CNN_x2_S"),
            new Anime4kMethod(UpscaleMethodId.Anime4kBalanced, "Anime4K Balanced", "Anime4K's medium networks: cleaner lines than Fast. For cartoon and anime pictures. Heavy load.", UpscaleCost.Heavy, "Anime4K_Restore_CNN_M", "Anime4K_Upscale_CNN_x2_M"),
            new Anime4kMethod(UpscaleMethodId.Anime4kQuality, "Anime4K Quality", "Anime4K's large upscale network after the medium restore: the best of the family and the heaviest. For cartoon and anime pictures.", UpscaleCost.Heavy, "Anime4K_Restore_CNN_M", "Anime4K_Upscale_CNN_x2_L"),
            new NeuralMethod(UpscaleMethodId.NeuralAnimeVideo, "Neural: Real-ESRGAN anime video", "Real-ESRGAN's compact video network (BSD-3): for cartoons and anime, tolerant of video compression. Runs beside the picture; the rate is what your card can keep up with.", "realesr_animevideov3_x2_fp16.onnx"),
            new NeuralMethod(UpscaleMethodId.NeuralNomosUni, "Neural: NomosUni compact", "A compact general-purpose 2x network (CC BY 4.0, Philip Hofmann), trained on JPEG-style damage: for ordinary pictures. Runs beside the picture; the rate is what your card can keep up with.", "nomosuni_compact_multijpg_x2_fp16.onnx"),
            new NeuralMethod(UpscaleMethodId.NeuralHfa2kAvc, "Neural: HFA2k AVC compact", "A compact 2x anime network trained on h264 damage (CC BY 4.0, Philip Hofmann). Runs beside the picture; the rate is what your card can keep up with.", "hfa2k_avc_compact_x2_fp16.onnx"),
            new NeuralMethod(UpscaleMethodId.NeuralFast, "Neural: Fast (made for this app)", "A small network trained for this app to imitate NomosUni at a fraction of the cost (CC BY 4.0). Built to keep up with a 60 fps stream; a little softer than the full networks.", "distilled_fast_u8_x2.onnx", bytes: true),
            new NeuralMethod(UpscaleMethodId.NeuralBalanced, "Neural: Balanced (made for this app)", "A mid-size network trained for this app to imitate NomosUni (CC BY 4.0): closer to the full networks than Fast, a little slower.", "distilled_balanced_u8_x2.onnx", bytes: true),
            new NeuralMethod(UpscaleMethodId.NeuralGameFast, "Neural: Game Fast (made for this app)", "A small network trained for this app on recorded gameplay to imitate Real-ESRGAN, including on compressed stream pictures. Built to keep up with a 60 fps stream.", "game_fast_u8_x2.onnx", bytes: true),
            new NeuralMethod(UpscaleMethodId.NeuralGameBalanced, "Neural: Game Balanced (made for this app)", "A mid-size network trained for this app on recorded gameplay to imitate Real-ESRGAN, including on compressed stream pictures: closer to it than Game Fast, a little slower.", "game_balanced_u8_x2.onnx", bytes: true),
            new NeuralMethod(UpscaleMethodId.NeuralGameLite, "Neural: Game Lite (made for this app)", "A lighter network trained for this app on the same gameplay as Game Fast: softer, built to keep up at 60 fps or at higher output sizes on more graphics cards.", "game_lite_u8_x2.onnx", bytes: true),
            new NeuralMethod(UpscaleMethodId.NeuralGameTiny, "Neural: Game Tiny (made for this app)", "The lightest network trained for this app on gameplay: the fastest and softest, for slower graphics cards or 4K output.", "game_tiny_u8_x2.onnx", bytes: true),
            // the in-between sizes: each step of the game ladder about 1.5-2x the work of the one below
            new NeuralMethod(UpscaleMethodId.NeuralGame12x4, "Neural: Game 12x4 (made for this app)", "The smallest game network, for integrated graphics.", "game_12x4_u8_x2.onnx", bytes: true),
            new NeuralMethod(UpscaleMethodId.NeuralGame20x6, "Neural: Game 20x6 (made for this app)", "A game network between Tiny and Lite.", "game_20x6_u8_x2.onnx", bytes: true),
            new NeuralMethod(UpscaleMethodId.NeuralGame28x7, "Neural: Game 28x7 (made for this app)", "A game network between Lite and Fast.", "game_28x7_u8_x2.onnx", bytes: true),
            new NeuralMethod(UpscaleMethodId.NeuralGame40x8, "Neural: Game 40x8 (made for this app)", "A game network between Fast and Balanced.", "game_40x8_u8_x2.onnx", bytes: true),
            new NeuralMethod(UpscaleMethodId.NeuralGame56x10, "Neural: Game 56x10 (made for this app)", "The largest game network, above Balanced.", "game_56x10_u8_x2.onnx", bytes: true),
            new NeuralAutoMethod() };
        static readonly GlApi.Target rgb = new(), enlarged = new(), fitted = new();
        static readonly LanczosMethod fitter = new();   // fits a picture drawn at a chosen output resolution to the window
        static bool fitterReady;
        static long fittedPicture = long.MinValue;
        static readonly TemporalDenoise denoise = new();
        static bool denoiseReady, denoiseBroken, denoiseSuspended;
        static readonly HashSet<UpscaleMethodId> usable = new(), broken = new();
        static readonly Stopwatch clock = new();

        static GpuInfo gpu = GpuInfo.DetectAdapters();
        static nint lastRenderer;
        static bool ready, failed;
        static uint framebuffer, planesProgram, presentProgram;
        static int locTy, locTu, locTv, locSize, locPicture, locPlace;
        static long lastDrawn;
        static int frames, slowSamples;
        // What the enlarged picture currently holds, so a redraw of the same stream picture (a monitor faster than the stream) only presents it again.
        static long drawnFrame = -1, rgbFrame = long.MinValue, shownPicture;
        static readonly FrameInterpolator interpolator = new();
        static bool interpolating;
        static UpscaleMethod? drawnMethod;
        static (int SrcW, int SrcH, int W, int H, float Sharpness, int Denoise) drawnWith;
        static double averageMilliseconds;
        static UpscaleMethod? active;
        static string note = "";
        static UpscaleCost? ceiling;
        static UpscaleMethodId lastWanted;
        // the choices of Options.UpscaleOutputHeight, in menu order: 0 = the window's size (a network: double the stream's picture)
        public static readonly int[] OutputHeights = { 0, 1080, 1440, 2160 };
        public static string OutputLabel(int height) => height switch { 0 => "Auto", 2160 => "4K", _ => height + "p" };
        static readonly UpscaleMethodId[] AutoOrder = { UpscaleMethodId.Fsr1, UpscaleMethodId.Sgsr1, UpscaleMethodId.Lanczos };

        public static bool WantsOpenGlRenderer => Program.Options.UpscaleMethod != UpscaleMethodId.Off && !Program.Options.ForceSoftwareRenderer;
        public static bool Working => ready && !failed;
        public static GpuInfo Gpu => gpu;
        public static IReadOnlyList<UpscaleMethod> Methods => methods;
        public static UpscaleMethodId? ActiveMethod => active?.Id;

        // The rate the picture on screen changes at while a method that runs beside the picture is drawing; null otherwise
        // (also once the upscaler has not drawn for a second: the picture stopped being enlarged, or the stream ended).
        public static double? PictureRate =>
            !Working || Stopwatch.GetTimestamp() - Volatile.Read(ref lastDrawn) >= Stopwatch.Frequency ? null :
            interpolating && interpolator.ShownPerSecond > 0 ? interpolator.ShownPerSecond : active?.PictureRate;

        // Distinct pictures put on screen per second by the upscaler, counted at the last step; null while it is not drawing.
        public static double? ShownRate =>
            !Working || Stopwatch.GetTimestamp() - Volatile.Read(ref lastDrawn) >= Stopwatch.Frequency || shownRate <= 0 ? null : shownRate;
        // the size of the final picture: a network's output, the chosen output resolution, or the window's size
        public static (int W, int H) ViewerSize => viewerSize;

        // true while frame interpolation adds pictures (the shown rate can then be above the stream's)
        public static bool Interpolating => interpolating && Working;
        internal static bool ShowingInBetween => interpolating && interpolator.ShowingBetween;

        // One line for desktop-video.log, or null while the upscaler is not drawing.
        public static string? LogLine =>
            Program.Options.UpscaleMethod == UpscaleMethodId.Off || Stopwatch.GetTimestamp() - Volatile.Read(ref lastDrawn) >= Stopwatch.Frequency ? null : "upscaler: " + Status;

        public static string Status =>
            failed ? "off (a problem was logged)" :
            !ready ? "waiting for the first frame" :
            active is null ? "no method in use" :
            active.Name + (Program.Options.UpscaleDenoise > 0 ? (denoiseSuspended ? " + noise reduction (switched off: too slow here)" : denoiseBroken ? " (noise reduction failed)" : " + noise reduction") : "") + (averageMilliseconds > 0 ? $" ({averageMilliseconds:F1} ms per frame)" : "") + (active.StatusNote.Length > 0 ? ", " + active.StatusNote : "") + (note.Length > 0 ? ", " + note : "") + (interpolating ? "; " + interpolator.Status : "");

        // The plain name of a choice (UpscaleLadder), with a reason when this card cannot run it.
        public static string Label(UpscaleMethodId id)
        {
            if (id is UpscaleMethodId.Off or UpscaleMethodId.Auto) return UpscaleLadder.Name(id);
            return gpu.HasOpenGl && WhyUnavailable(id) is { } why ? UpscaleLadder.Name(id) + " (unavailable: " + why + ")" : UpscaleLadder.Name(id);
        }

        // Null when this card can run the method (or it is not known yet), otherwise why not.
        public static string? WhyUnavailable(UpscaleMethodId id) =>
            !gpu.HasOpenGl || id is UpscaleMethodId.Off or UpscaleMethodId.Auto ? null : methods.First(m => m.Id == id).WhyUnavailable(gpu);

        // The next choice from the lightest to the strongest (UpscaleLadder), skipping methods this card is known not to run.
        public static UpscaleMethodId Cycle(UpscaleMethodId current, int direction)
        {
            var all = new List<UpscaleMethodId> { UpscaleMethodId.Off, UpscaleMethodId.Auto };
            all.AddRange(UpscaleLadder.Order);
            int index = all.IndexOf(current);
            for (int step = 0; step < all.Count; step++)
            {
                index = (index + direction + all.Count) % all.Count;
                var next = all[index];
                if (next is UpscaleMethodId.Off or UpscaleMethodId.Auto) return next;
                if (!gpu.HasOpenGl || methods.First(m => m.Id == next).WhyUnavailable(gpu) is null) return next;
            }
            return UpscaleMethodId.Off;
        }

        // What the settings page and the support report show: the card and what each method can do on it.
        public static string Describe()
        {
            var sb = new StringBuilder();
            if (gpu.Adapters.Count > 0) sb.Append("Graphics: ").Append(string.Join("; ", gpu.Adapters.Select(a => $"{a.Name} ({a.DedicatedMegabytes} MB)"))).Append(". ");
            if (gpu.HasOpenGl) sb.Append("OpenGL: ").Append(gpu.Describe()).Append(". ");
            foreach (var m in methods)
                sb.Append(m.Name).Append(": ").Append(!gpu.HasOpenGl ? "checked when the stream starts" : m.WhyUnavailable(gpu) is { } why ? "unavailable (" + why + ")" : broken.Contains(m.Id) ? "failed to start" : "available").Append(". ");
            return sb.ToString().TrimEnd();
        }

        static void Fail(string why)
        {
            failed = true;
            Program.LogError("upscaler", why + " - upscaling is off for this session, the normal picture path is used");
            Console.WriteLine("Upscaler off: " + why);
        }

        // Called just before the renderer is destroyed, while its OpenGL context is still current: everything made in it is released
        // there (RTX Video's Direct3D sharing must be undone in the context it was opened in; the driver crashed or left errors
        // when that was done later in the next context).
        public static void RendererEnding()
        {
            if (lastRenderer == 0 || !ready) { lastRenderer = 0; return; }
            try { ResetGl(); } catch (Exception ex) { Program.LogError("upscaler", "release before the renderer closed: " + ex.Message); }
            lastRenderer = 0;
        }

        static void ResetGl()
        {
            foreach (var m in methods) m.Dispose();
            denoise.Dispose();
            denoiseReady = denoiseBroken = denoiseSuspended = false;
            GlApi.Release(rgb); GlApi.Release(enlarged); GlApi.Release(fitted);
            fitter.Dispose(); fitterReady = false; fittedPicture = long.MinValue;
            interpolator.Dispose(); interpolating = false; rgbFrame = long.MinValue;
            usable.Clear(); broken.Clear();
            ready = failed = false;
            active = null;
            framebuffer = planesProgram = presentProgram = 0;   // belonged to the old context
            frames = slowSamples = shownSinceTick = 0; averageMilliseconds = 0; ceiling = null; shownRate = 0;
            drawnFrame = -1; drawnMethod = null;
        }

        static void Initialize()
        {
            GlApi.Load();
            gpu = GpuInfo.Detect();
            planesProgram = GlApi.Link(GlApi.PassThroughVertex, PlanesToRgb, "planes to RGB");
            locTy = GlApi.Loc(planesProgram, "ty"); locTu = GlApi.Loc(planesProgram, "tu"); locTv = GlApi.Loc(planesProgram, "tv"); locSize = GlApi.Loc(planesProgram, "size");
            presentProgram = GlApi.Link(GlApi.PassThroughVertex, Present, "present");
            locPicture = GlApi.Loc(presentProgram, "picture"); locPlace = GlApi.Loc(presentProgram, "place");
            framebuffer = GlApi.NewFramebuffer();
            GlApi.ClearErrors();
            Console.WriteLine("Upscaler on: " + gpu.Describe());
            Console.WriteLine("Upscaler methods: " + Describe());
        }

        static bool EnsureUsable(UpscaleMethod m)
        {
            if (usable.Contains(m.Id)) return true;
            if (broken.Contains(m.Id) || m.WhyUnavailable(gpu) is not null) return false;
            try { m.Initialize(); GlApi.ClearErrors(); usable.Add(m.Id); return true; }
            catch (Exception ex)
            {
                broken.Add(m.Id);
                Program.LogError("upscaler", m.Name + " could not be set up: " + ex.Message);
                return false;
            }
        }

        // The method to draw with: the chosen one, or (Auto, or when the chosen one cannot run) the best available one.
        static UpscaleMethod? Choose(UpscaleMethodId wanted, int inW, int inH, int outW, int outH)
        {
            note = "";
            bool Fits(UpscaleMethod m) => (ceiling is null || m.Cost <= ceiling) && m.WhyNotNow(inW, inH, outW, outH) is null && EnsureUsable(m);
            if (wanted != UpscaleMethodId.Auto)
            {
                var m = methods.First(x => x.Id == wanted);
                if (Fits(m)) return m;
                note = m.WhyNotNow(inW, inH, outW, outH) is { } reason ? m.Name + ": " + reason :
                    ceiling is null ? m.Name + " is not available on this graphics card" : "stepped down from " + m.Name + " (too slow here)";
            }
            // Auto prefers FSR 1 (the best all-round quality), then the others, plain Lanczos last
            foreach (var id in AutoOrder)
            {
                var m = methods.First(x => x.Id == id);
                if (Fits(m)) return m;
            }
            return null;
        }

        // Draws the video planes of `texture` (an IYUV SDL texture of srcW x srcH) into `dst` (window units; dpi = pixels per unit).
        // False = nothing was drawn, the caller uses the normal path (also for the cases where upscaling does not apply).
        public static bool TryDraw(nint renderer, nint texture, SDL_Rect dst, Vector2 dpi, int srcW, int srcH, long frameId = -1)
        {
            var wanted = Program.Options.UpscaleMethod;
            bool interpolate = Program.Options.UpscaleFrames > 1 && interpolator.Failure is null;
            if (wanted == UpscaleMethodId.Off && !interpolate) return false;
            if (wanted == UpscaleMethodId.Off) wanted = UpscaleMethodId.Lanczos;   // interpolation alone: the picture is fitted with Lanczos
            if (renderer != lastRenderer) { if (lastRenderer != 0) ResetGl(); lastRenderer = renderer; }
            if (failed) return false;
            if (wanted != lastWanted) { lastWanted = wanted; ceiling = null; slowSamples = 0; averageMilliseconds = 0; denoiseSuspended = false; }
            float sx = dpi.X > 0 ? dpi.X : 1, sy = dpi.Y > 0 ? dpi.Y : 1;
            int px = (int)MathF.Round(dst.x * sx), py = (int)MathF.Round(dst.y * sy), dw = (int)MathF.Round(dst.w * sx), dh = (int)MathF.Round(dst.h * sy);
            int outputHeight = Array.IndexOf(OutputHeights, Program.Options.UpscaleOutputHeight) > 0 ? Program.Options.UpscaleOutputHeight : 0;
            if (!interpolate && outputHeight == 0 && (dw < srcW * 1.05f || dh < srcH * 1.05f)) return false;   // not enlarging: nothing to improve
            try
            {
                SDL_GetRendererInfo(renderer, out var info);
                if (Marshal.PtrToStringAnsi(info.name) != "opengl") { if (!ready) Fail("the renderer is " + Marshal.PtrToStringAnsi(info.name) + ", not OpenGL"); return false; }
                SDL_RenderFlush(renderer);
                if (!ready)
                {
                    if (SDL_GL_BindTexture(texture, out _, out _) != 0) { Fail("SDL_GL_BindTexture: " + SDL_GetError()); return false; }
                    try { Initialize(); ready = true; }
                    finally { SDL_GL_UnbindTexture(texture); }
                }
                SDL_GetRendererOutputSize(renderer, out int pw, out int ph);
                bool timed = ++frames % SampleEvery == 0;
                if (timed) { GlApi.Finish(); clock.Restart(); }
                // the size the method draws at: the chosen output resolution (the window's shape), fitted to the window afterwards, or
                // the window's size; a network makes its own output size (NeuralMethod) and fits it itself
                var (tw, th) = outputHeight > 0 ? (Math.Max(2, (int)Math.Round((double)outputHeight * dw / dh)) & ~1, outputHeight) : (dw, dh);
                var method = Choose(wanted, srcW, srcH, tw, th);
                if (method is null) { Fail("no upscaling method could run on " + gpu.Describe()); return false; }
                if (method.Cost == UpscaleCost.Neural) (tw, th) = (dw, dh);
                active = method;
                int denoiseStrength = Math.Clamp(Program.Options.UpscaleDenoise, 0, 100);
                float sharpness = Math.Clamp(Program.Options.UpscaleStrength, 0, 100) / 100f;
                var with = (srcW, srcH, tw, th, sharpness, denoiseStrength);
                GlApi.PushAll();
                int previousProgram = GlApi.GetInt(GlApi.CurrentProgram), previousFramebuffer = GlApi.GetInt(GlApi.FramebufferBinding);
                if (SDL_GL_BindTexture(texture, out _, out _) != 0) { GlApi.PopAll(); Fail("SDL_GL_BindTexture: " + SDL_GetError()); return false; }
                GlApi.DisableFixedFunction();
                string problem = "";
                try
                {
                    // the stream picture as RGB, once per stream picture
                    if (frameId < 0 || frameId != rgbFrame || rgb.Width != srcW || rgb.Height != srcH)
                    {
                        GlApi.Ensure(rgb, srcW, srcH);
                        SDL_GL_BindTexture(texture, out _, out _);   // Ensure used unit 0: put the video planes back
                        GlApi.RenderInto(framebuffer, rgb);
                        GlApi.UseProgram(planesProgram);
                        GlApi.Uniform(locTy, 0); GlApi.Uniform(locTu, 1); GlApi.Uniform(locTv, 2);
                        GlApi.Uniform(locSize, srcW, srcH);
                        GlApi.FullScreenQuad();
                        rgbFrame = frameId;
                    }
                    // a neural method works beside the picture and must be asked on every draw for a finished result
                    bool reuse = frameId >= 0 && frameId == drawnFrame && method == drawnMethod && with == drawnWith && method.Cost != UpscaleCost.Neural;
                    if (reuse) timed = false;
                    if (!reuse)
                    {
                        GlApi.Ensure(enlarged, tw, th);
                        var source = rgb;
                        if (denoiseStrength > 0 && !denoiseSuspended && !denoiseBroken && gpu.AtLeastGl(4, 0))
                        {
                            try
                            {
                                if (!denoiseReady) { denoise.Initialize(); denoiseReady = true; }
                                source = denoise.Process(rgb, frameId, denoiseStrength / 100f, framebuffer);
                            }
                            catch (Exception ex) { denoiseBroken = true; Program.LogError("upscaler", "noise reduction could not run: " + ex.Message); }
                        }
                        method.Run(new UpscaleFrame(source, enlarged, framebuffer, sharpness, frameId));
                    }
                    drawnFrame = frameId;
                    // which picture the enlarged one is: a network's newest result, or the stream picture
                    long version = method.ShownVersion;
                    shownPicture = version >= 0 ? long.MaxValue - version : frameId;
                    // frame interpolation, last, on the finished picture: the one to show now may be made between two of them, so it
                    // works the same with every method and a network only has to keep up with the stream's own rate
                    var final = enlarged;
                    interpolating = interpolate;
                    if (interpolate)
                    {
                        try { final = interpolator.Process(enlarged, shownPicture, framebuffer, out shownPicture); }
                        catch (Exception ex) { interpolating = false; Program.LogError("upscaler", "frame interpolation could not run: " + ex.Message); interpolator.Dispose(); }
                    }
                    // drawn at a chosen output resolution: fitted to the window, once per picture
                    if (final.Width != dw || final.Height != dh)
                    {
                        if (fitted.Width != dw || fitted.Height != dh) fittedPicture = long.MinValue;
                        GlApi.Ensure(fitted, dw, dh);
                        if (!fitterReady) { fitter.Initialize(); fitterReady = true; }
                        if (shownPicture != fittedPicture || shownPicture < 0) fitter.Run(new UpscaleFrame(final, fitted, framebuffer, sharpness, shownPicture));
                        fittedPicture = shownPicture;
                        final = fitted;
                    }
                    GlApi.BindFramebuffer((uint)previousFramebuffer);
                    GlApi.Viewport(0, 0, pw, ph);
                    GlApi.UseProgram(presentProgram);
                    GlApi.BindTexture(0, final.Texture);
                    GlApi.Uniform(locPicture, 0);
                    GlApi.Uniform(locPlace, px, py, ph, 0);
                    GlApi.Quad(px / (float)pw * 2f - 1f, 1f - py / (float)ph * 2f, (px + dw) / (float)pw * 2f - 1f, 1f - (py + dh) / (float)ph * 2f);
                }
                catch (Exception ex) { problem = ex.Message; }
                GlApi.BindFramebuffer((uint)previousFramebuffer);
                GlApi.UseProgram((uint)previousProgram);
                SDL_GL_UnbindTexture(texture);
                uint err = GlApi.GetError();
                GlApi.PopAll();
                if (problem.Length > 0 || err != 0)
                {
                    drawnFrame = -1;
                    broken.Add(method.Id); usable.Remove(method.Id);
                    Program.LogError("upscaler", method.Name + " stopped (" + (problem.Length > 0 ? problem : "OpenGL error 0x" + err.ToString("X")) + "), another method is used");
                    return false;
                }
                drawnMethod = method; drawnWith = with;
                if (timed) Sample(method);
                CountShown(method, shownPicture, tw, th);
                Volatile.Write(ref lastDrawn, Stopwatch.GetTimestamp());
                return true;
            }
            catch (Exception ex)
            {
                Fail(ex.Message);
                return false;
            }
        }

        // key: changes whenever a different picture goes on screen
        static void CountShown(UpscaleMethod method, long key, int w, int h)
        {
            viewerSize = method.OutputSize ?? (w, h);
            if (key != shownKey) { shownKey = key; shownSinceTick++; }
            if (!shownClock.IsRunning) { shownClock.Start(); return; }
            double seconds = shownClock.Elapsed.TotalSeconds;
            if (seconds < 1) return;
            shownRate = shownSinceTick / seconds;
            shownSinceTick = 0;
            shownClock.Restart();
        }

        // Called after a timed frame: keeps a running average and steps down to a lighter method when the card cannot keep up.
        static void Sample(UpscaleMethod method)
        {
            GlApi.Finish();
            double ms = clock.Elapsed.TotalMilliseconds;
            averageMilliseconds = averageMilliseconds == 0 ? ms : averageMilliseconds * 0.7 + ms * 0.3;
            slowSamples = averageMilliseconds > BudgetMilliseconds ? slowSamples + 1 : 0;
            if (slowSamples < SamplesBeforeStepDown) return;
            slowSamples = 0;
            if (denoiseReady && !denoiseSuspended && Program.Options.UpscaleDenoise > 0)
            {
                denoiseSuspended = true;   // the optional step goes first, the chosen method stays
                Program.LogError("upscaler", $"{averageMilliseconds:F1} ms per frame here, noise reduction is switched off for this session");
                averageMilliseconds = 0;
                return;
            }
            if (method.Cost == UpscaleCost.Light)
            {
                Fail($"even {method.Name} needs {averageMilliseconds:F1} ms per frame on {gpu.Describe()}");
                return;
            }
            ceiling = method.Cost - 1;
            Program.LogError("upscaler", $"{method.Name} needs {averageMilliseconds:F1} ms per frame here, stepping down to a lighter method");
            averageMilliseconds = 0;
        }
    }
}
