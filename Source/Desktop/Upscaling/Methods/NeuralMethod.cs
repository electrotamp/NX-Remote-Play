using System;
using System.Diagnostics;
using System.IO;

namespace NxRemotePlay.Client.Upscaling
{
    // A neural network that doubles a picture (ONNX Runtime + DirectML, ThirdParty/models). By default it doubles the stream's own
    // picture (720p into 1440p, 1080p into 4K); with an output size chosen (Options.UpscaleOutputHeight) the picture is first
    // resampled to half that size, so 1440p output from a 1080p stream feeds the network 720p, and 4K output from a 720p stream feeds
    // it 1080p. The network runs beside the interface (NeuralRunner): every new picture is left for it, the newest finished result
    // is what gets shown, and a Lanczos pass fits that result to the window. Until the first result exists (the model is still loading) and
    // for the pictures between results, the plain picture is fitted instead. So the picture rate of this method is the rate the
    // network can keep up with, and the result is shown a little late; that is why it is a choice, never picked by Auto.
    internal sealed unsafe class NeuralMethod : UpscaleMethod
    {
        readonly UpscaleMethodId id;
        readonly string name, summary, modelFile;
        readonly bool bytes;   // the model takes and returns bytes (0..255) instead of FP16: half the data to copy
        readonly LanczosMethod fit = new();
        readonly GlApi.Target planarIn = new(), planarOut = new(), enlarged = new();
        readonly Stopwatch rateClock = new();
        NeuralRunner? runner;
        ICardRunner? onCard;   // TensorRT or DirectML with the pictures kept on the card; null when the plain runner is in use
        string? onCardFailed;         // why the pictures could not stay on the card (then the plain runner, for the session)
        byte[]? model;
        uint packProgram, unpackProgram;
        int locPackSrc, locPackSize, locPackSrcSize, locUnpackPlanes, locUnpackSize;
        long lastSubmittedFrame = long.MinValue;
        int resultsSinceTick;
        double resultsPerSecond;
        bool haveResult;
        string? tensorRtFailed;
        double packMilliseconds, unpackMilliseconds;   // the draw thread's copies: picture to main memory, result back to the card
        readonly Stopwatch copyClock = new();

        public NeuralMethod(UpscaleMethodId id, string name, string summary, string modelFile, bool bytes = false)
        {
            this.bytes = bytes; this.id = id; this.name = name; this.summary = summary; this.modelFile = modelFile;
        }

        public override UpscaleMethodId Id => id;
        public override string Name => name;
        public override string Summary => summary;
        public override UpscaleCost Cost => UpscaleCost.Neural;

        public override string? WhyUnavailable(GpuInfo gpu) =>
            !OperatingSystem.IsWindows() ? "needs Windows (DirectML)" :
            !gpu.AtLeastGl(4, 0) ? "needs OpenGL 4.0" :
            gpu.Active is null ? "no graphics adapter found" :
            gpu.DedicatedMegabytes < 2000 ? "needs a graphics card with 2 GB or more of its own memory" : null;

        // The network's input size for this picture: the picture itself, or half the chosen output size (16:9, even numbers).
        static (int W, int H) NetworkInput(int inW, int inH)
        {
            int outH = Program.Options.UpscaleOutputHeight;
            if (Array.IndexOf(UpscaleEngine.OutputHeights, outH) <= 0) return (inW, inH);
            int h = outH / 2;
            return ((h * 16 / 9 + 1) & ~1, h);
        }

        public override string? WhyNotNow(int inW, int inH, int outW, int outH) =>
            NetworkInput(inW, inH) is var n && (n.W > NeuralRunner.MaxInWidth || n.H > NeuralRunner.MaxInHeight) ? "the networks run on pictures up to 1920x1080" :
            runner?.Failure is { } failure && runner.Engine == NeuralEngine.DirectML ? "the network could not start (" + failure + ")" : null;

        public override string StatusNote =>
            onCard is { } c ? (c.Failure is not null ? "neural network failed" : !c.SessionReady ? "neural network loading" : !haveResult ? "neural network starting" :
                $"neural {resultsPerSecond:F0} fps, {c.InferenceMilliseconds:F0} ms per picture, network busy {c.BusyPercent:F0}% ({c.InFlight} in flight), {c.InWidth}x{c.InHeight} -> {c.OutWidth}x{c.OutHeight}, {NeuralEngines.Label(c.Engine)}, pictures stay on the card (draw thread {packMilliseconds:F1} + {unpackMilliseconds:F1} ms)") :
            runner is null ? "" :
            runner.Failure is not null ? "neural network failed" :
            !runner.SessionReady ? "neural network loading" :
            !haveResult ? "neural network starting" :
            $"neural {resultsPerSecond:F0} fps, {runner.InferenceMilliseconds:F0} ms per picture, network busy {runner.BusyPercent:F0}% ({runner.InFlight} in flight), {runner.InWidth}x{runner.InHeight} -> {runner.OutWidth}x{runner.OutHeight}, {NeuralEngines.Label(runner.Engine)}" + CopyNote(runner) +
            (tensorRtFailed is not null ? " (TensorRT failed: " + tensorRtFailed + ")" : "") +
            (onCardFailed is not null ? " (could not stay on the card: " + onCardFailed + ")" : "");

        // where the time goes: the network alone on the card, the copies inside ONNX Runtime, and the draw thread's own copies
        string CopyNote(NeuralRunner r) =>
            r.OnCardMilliseconds < 0 ? $" (draw-thread copies {packMilliseconds:F1} + {unpackMilliseconds:F1} ms)" :
            $" (network alone {r.OnCardMilliseconds:F1} ms, result back to memory {r.DownloadMilliseconds:F1} ms, picture to the card {Math.Max(0, r.InferenceMilliseconds - r.OnCardMilliseconds - r.DownloadMilliseconds):F1} ms; draw-thread copies {packMilliseconds:F1} + {unpackMilliseconds:F1} ms)";

        static double Average(double old, double ms) => old == 0 ? ms : old * 0.8 + ms * 0.2;

        // how much of the time the network's workers are busy, 0..100 (NeuralAutoMethod: room for a larger network?)
        public double NetworkLoad =>
            onCard is { } c ? c.BusyPercent / c.InFlight : runner is { } r ? r.BusyPercent / Math.Max(1, r.InFlight) : 0;
        public bool HasResult => haveResult;

        // Until the first result (and its first one-second count) the plain picture is fitted at the stream's own rate.
        public override double? PictureRate => haveResult && resultsPerSecond > 0 ? resultsPerSecond : null;
        long resultVersion;
        // the plain picture follows the frames until the first result; after that each result is one new picture on screen
        public override long ShownVersion => haveResult ? resultVersion : -1;
        public override (int W, int H)? OutputSize =>
            !haveResult ? null : onCard is not null ? (onCard.OutWidth, onCard.OutHeight) : runner is not null ? (runner.OutWidth, runner.OutHeight) : null;

        public override void Initialize()
        {
            fit.Initialize();
            packProgram = GlApi.Link(GlApi.PassThroughVertex, GlApi.Resource("upscaling.neural_pack.glsl"), "neural pack");
            unpackProgram = GlApi.Link(GlApi.PassThroughVertex, GlApi.Resource("upscaling.neural_unpack.glsl"), "neural unpack");
            locPackSrc = GlApi.Loc(packProgram, "src"); locPackSize = GlApi.Loc(packProgram, "sizeF"); locPackSrcSize = GlApi.Loc(packProgram, "srcSizeF");
            locUnpackPlanes = GlApi.Loc(unpackProgram, "planes"); locUnpackSize = GlApi.Loc(unpackProgram, "sizeF");
            using var stream = typeof(NeuralMethod).Assembly.GetManifestResourceStream("upscaling.models." + modelFile) ?? throw new Exception("missing model " + modelFile);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            model = memory.ToArray();
            rateClock.Restart();
        }

        public override void Run(UpscaleFrame f)
        {
            // a runner for this input size; the old one's results do not fit, so the plain picture shows until the first new one
            var (netW, netH) = NetworkInput(f.Input.Width, f.Input.Height);
            // TensorRT that could not run this network: DirectML for the rest of the session (the saved choice is left alone)
            if (runner?.Failure is { } why && runner.Engine == NeuralEngine.TensorRtRtx) tensorRtFailed = why;
            if (onCard?.Failure is { } cardWhy) { onCardFailed = cardWhy; onCard.Dispose(); onCard = null; haveResult = false; }
            var engine = tensorRtFailed is not null ? NeuralEngine.DirectML : NeuralEngines.Resolve(Program.Options.UpscaleNeuralEngine);
            // TensorRT (CUDA sharing) or DirectML (Direct3D 12 sharing) keeps the pictures on the card; if that cannot start, the plain runner
            if (onCardFailed is null && (onCard is null || onCard.InWidth != netW || onCard.InHeight != netH || onCard.Engine != engine))
            {
                runner?.Dispose(); runner = null;
                onCard?.Dispose(); onCard = null;
                try { onCard = engine == NeuralEngine.TensorRtRtx ? new NeuralRunnerOnCard(model!, netW, netH, bytes) : new NeuralRunnerOnCardDml(model!, UpscaleEngine.Gpu.Active?.DxgiIndex ?? 0, netW, netH, bytes); }
                catch (Exception ex) { onCardFailed = ex.Message; Program.LogError("upscaler", "pictures cannot stay on the card, copying through main memory: " + ex.Message); }
                haveResult = false; lastSubmittedFrame = long.MinValue;
            }
            if (onCard is not null && onCardFailed is not null) { onCard.Dispose(); onCard = null; haveResult = false; }
            if (onCard is null && (runner is null || runner.InWidth != netW || runner.InHeight != netH || runner.Engine != engine))
            {
                runner?.Dispose();
                runner = new NeuralRunner(model!, UpscaleEngine.Gpu.Active?.DxgiIndex ?? 0, bytes, netW, netH, engine);
                haveResult = false; lastSubmittedFrame = long.MinValue;
            }
            if (runner?.Failure is { } failure) throw new Exception(failure);
            int outW = onCard?.OutWidth ?? runner!.OutWidth, outH = onCard?.OutHeight ?? runner!.OutHeight;
            int inW = onCard?.InWidth ?? runner!.InWidth, inH = onCard?.InHeight ?? runner!.InHeight;

            // a finished result: onto the card (already there on the card path) and made an RGB picture
            GlApi.Ensure(planarOut, outW, 3 * outH, bytes ? GlApi.TargetFormat.R8 : GlApi.TargetFormat.R16F);
            copyClock.Restart();
            bool got;
            if (onCard is not null) got = onCard.TakeResult(planarOut);
            else
            {
                void* result = runner!.BeginResult();
                got = result != null;
                if (got) { GlApi.Upload(planarOut, result); runner.EndResult(); }
            }
            if (got)
            {
                GlApi.Ensure(enlarged, outW, outH);
                GlApi.RenderInto(f.Framebuffer, enlarged);
                GlApi.UseProgram(unpackProgram);
                GlApi.BindTexture(0, planarOut.Texture);
                GlApi.Uniform(locUnpackPlanes, 0);
                GlApi.Uniform(locUnpackSize, outW, outH);
                GlApi.FullScreenQuad();
                unpackMilliseconds = Average(unpackMilliseconds, copyClock.Elapsed.TotalMilliseconds);
                haveResult = true;
                resultsSinceTick++;
                resultVersion++;
            }

            // a new picture: leave it for the runner (it replaces one still waiting)
            bool newPicture = f.FrameId < 0 || f.FrameId != lastSubmittedFrame;
            if ((onCard?.Running ?? runner!.Running) && newPicture)
            {
                copyClock.Restart();
                GlApi.Ensure(planarIn, inW, 3 * inH, bytes ? GlApi.TargetFormat.R8 : GlApi.TargetFormat.R16F);
                GlApi.RenderInto(f.Framebuffer, planarIn);
                GlApi.UseProgram(packProgram);
                GlApi.BindTexture(0, f.Input.Texture);
                GlApi.Uniform(locPackSrc, 0);
                GlApi.Uniform(locPackSize, inW, inH);
                GlApi.Uniform(locPackSrcSize, f.Input.Width, f.Input.Height);
                GlApi.FullScreenQuad();
                if (onCard is not null) onCard.Submit(planarIn);
                else
                {
                    GlApi.Download(planarIn, runner!.BeginInput());
                    runner.EndInput();
                }
                packMilliseconds = Average(packMilliseconds, copyClock.Elapsed.TotalMilliseconds);
                lastSubmittedFrame = f.FrameId;
            }

            double seconds = rateClock.Elapsed.TotalSeconds;
            if (seconds >= 1) { resultsPerSecond = resultsSinceTick / seconds; resultsSinceTick = 0; rateClock.Restart(); }

            fit.Run(f with { Input = haveResult ? enlarged : f.Input });
        }

        public override void Dispose()
        {
            runner?.Dispose(); runner = null; model = null;
            onCard?.Dispose(); onCard = null; onCardFailed = null;
            fit.Dispose();
            GlApi.DeleteProgram(packProgram); GlApi.DeleteProgram(unpackProgram); packProgram = unpackProgram = 0;
            GlApi.Release(planarIn); GlApi.Release(planarOut); GlApi.Release(enlarged);
            haveResult = false; lastSubmittedFrame = long.MinValue; resultsSinceTick = 0; resultsPerSecond = 0; packMilliseconds = unpackMilliseconds = 0; tensorRtFailed = null;
        }
    }
}
