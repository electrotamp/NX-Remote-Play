using System;
using System.Diagnostics;
using System.IO;

namespace NxRemotePlay.Client.Upscaling
{
    // Frame interpolation (Options.UpscaleFrames): one extra picture between every two stream pictures, so a 60 fps stream is shown at
    // 120 (on a screen that fast) and a 30 fps one at 60.
    // RIFE 4.25 lite (ThirdParty/models, MIT) works out the motion between the two pictures on a small copy of them (make_rife_motion.py,
    // on the network thread, NeuralRunner); rife_merge.glsl then warps the two full-size pictures by that motion and blends them, so the
    // extra picture keeps their detail. The network at the stream's own size could not keep up (1080p 35 ms, 720p 16.5 ms per pair on an
    // laptop RTX card with nothing else running, against 16.7 ms between pictures at 60 fps); the motion at 640x360 takes 7 ms.
    // Timeline: when picture N arrives the pair (N-1, N) goes to the network, and N-1 starts on screen at the later of that moment and
    // one stream interval after N-2 started; the extra picture follows half an interval after N-1 started. So everything is shown about
    // one interval late, on an even clock: pictures arrive unevenly over USB (each second at least one 33 ms gap followed by two
    // pictures close together, in the USB timing logs), and timing the extra picture from each arrival threw away every pair whose next
    // picture came early (Mario 64 at 60 fps showed 60-70 a second while moving). A few pictures are kept so a bunched one waits
    // its turn; a pair whose extra picture is not ready in time is counted as not in time. The motion size steps down when the network
    // needs more than 60% of the interval and up when the next size would still fit easily.
    // The pair and the motion stay on the card (TensorRT: NeuralRunnerOnCard, DirectML: NeuralRunnerOnCardDml). Copying each pair to
    // main memory and the motion back made 20-30 pairs a second miss their slot at 60 fps (measured: motion 5 ms but
    // ready 11-12 ms after the picture). The copying runner stays the fallback when the card cannot share buffers.
    internal sealed unsafe class FrameInterpolator : IDisposable
    {
        const string ModelFile = "rife_v4.25_lite_motion.onnx";
        const string CopyShader = "#version 400 compatibility\nuniform sampler2D src;\nout vec4 o;\nvoid main() { o = texelFetch(src, ivec2(gl_FragCoord.xy), 0); }\n";
        static readonly int[] MotionHeights = { 540, 360, 270 };

        // a stream picture, its start on screen, and the extra picture between it and the next one
        sealed class Frame
        {
            public readonly GlApi.Target Picture = new(), Between = new();
            public double Arrival, Start = double.NaN;
            public long Sequence = -1;   // the pair (this, next) with the network
            public bool BetweenReady;
        }
        const int Frames = 5;
        readonly Frame[] frames = new Frame[Frames];
        readonly System.Collections.Generic.List<Frame> queue = new();   // oldest first: the one on screen, then the ones waiting
        readonly GlApi.Target planarIn = new(), motion = new();
        GlApi.Target packedEarlier = new(), packedLater = new();   // the on-card pair, at the motion's size
        uint copyProgram, packProgram, mergeProgram;
        int locCopySrc, locPackSrc, locPackSize, locPackSrcSize, locEarlier, locLater, locMotion, locMergeSize, locMotionSize;
        byte[]? model;
        int rung = 1;       // MotionHeights index
        int lowestUp;       // the largest motion size allowed (a size found too slow is not tried again this session)
        readonly double[] gaps = new double[15];   // the latest gaps between stream pictures: their median is the interval
        int gapCount;
        int results;        // extra pictures made by the current runner
        double turnaround;  // seconds from a pair's later picture arriving to its extra picture being ready (running average)
        NeuralRunner? runner;
        ICardRunner? card;          // TensorRT or DirectML with the pictures on the card; null while the copying runner is used
        ICardRunner? nextCard;      // a new motion size, loading while card keeps working
        string? cardFailed;         // why the card path is not used (then the copying runner, for the session)
        long lastFrame = long.MinValue, shownId = 1L << 40;
        readonly Stopwatch clock = Stopwatch.StartNew();
        double lastArrival, interval = 1.0 / 30;
        int shownSinceTick, skippedSinceTick;
        double tickStart, shownPerSecond, skippedPerSecond;
        double extraDelay;   // seconds a picture waits past the next one's arrival for the even clock (running average)
        public string? Failure => card is not null ? card.Failure : runner?.Failure;
        bool Ready => card?.SessionReady ?? runner?.SessionReady ?? false;
        bool Running => card?.Running ?? runner?.Running ?? false;
        int MotionW => card?.InWidth ?? runner?.InWidth ?? 0;
        int MotionH => card?.InHeight ?? runner?.InHeight ?? 0;
        double NetworkMilliseconds => card?.InferenceMilliseconds ?? runner?.InferenceMilliseconds ?? 0;
        // pictures shown per second, extra ones included (0 until measured)
        public double ShownPerSecond => shownPerSecond;
        // an extra picture is what was last returned
        public bool ShowingBetween => onScreen is not null && Array.Exists(frames, fr => fr is not null && ReferenceEquals(onScreen, fr.Between));

        public string Status =>
            Failure is { } f ? "frame interpolation failed (" + f + ")" :
            !Ready ? "frame interpolation loading" :
            $"frame interpolation {shownPerSecond:F0} shown/s, motion {MotionW}x{MotionH} {NetworkMilliseconds:F1} ms per pair" +
            (card is not null ? ", " + NeuralEngines.Label(card.Engine) + " on the card" : ", DirectML copying" + (cardFailed is not null ? " (not on the card: " + cardFailed + ")" : "")) +
            $", ready {turnaround * 1000:F0} ms after the picture against a {interval * 1000:F0} ms interval, extra delay {extraDelay * 1000:F1} ms" +
            (skippedPerSecond >= 1 ? $", {skippedPerSecond:F0}/s not in time" : "");

        void Initialize()
        {
            copyProgram = GlApi.Link(GlApi.PassThroughVertex, CopyShader, "interpolation copy");
            packProgram = GlApi.Link(GlApi.PassThroughVertex, GlApi.Resource("upscaling.neural_pack.glsl"), "interpolation pack");
            mergeProgram = GlApi.Link(GlApi.PassThroughVertex, GlApi.Resource("upscaling.rife_merge.glsl"), "interpolation merge");
            locCopySrc = GlApi.Loc(copyProgram, "src");
            locPackSrc = GlApi.Loc(packProgram, "src"); locPackSize = GlApi.Loc(packProgram, "sizeF"); locPackSrcSize = GlApi.Loc(packProgram, "srcSizeF");
            locEarlier = GlApi.Loc(mergeProgram, "earlier"); locLater = GlApi.Loc(mergeProgram, "later"); locMotion = GlApi.Loc(mergeProgram, "motion");
            locMergeSize = GlApi.Loc(mergeProgram, "sizeF"); locMotionSize = GlApi.Loc(mergeProgram, "motionSizeF");
            using var stream = typeof(FrameInterpolator).Assembly.GetManifestResourceStream("upscaling.models." + ModelFile) ?? throw new Exception("missing model " + ModelFile);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            model = memory.ToArray();
        }

        // the motion's size for this picture: the rung's height (never more than the picture's), the picture's shape, even numbers
        (int W, int H) MotionSize(int w, int h)
        {
            int mh = Math.Min(MotionHeights[rung], h) & ~1;
            return (Math.Max(2, (int)Math.Round((double)mh * w / h)) & ~1, mh);
        }

        void Copy(GlApi.Target from, GlApi.Target to, uint framebuffer)
        {
            GlApi.Ensure(to, from.Width, from.Height);
            GlApi.RenderInto(framebuffer, to);
            GlApi.UseProgram(copyProgram);
            GlApi.BindTexture(0, from.Texture);
            GlApi.Uniform(locCopySrc, 0);
            GlApi.FullScreenQuad();
        }

        // one picture into the network's planar layout at the motion's size, then into main memory at `destination`
        void Pack(GlApi.Target from, byte* destination, int w, int h, uint framebuffer)
        {
            PackInto(from, planarIn, w, h, framebuffer);
            GlApi.Download(planarIn, destination);
        }

        void PackInto(GlApi.Target from, GlApi.Target into, int w, int h, uint framebuffer)
        {
            GlApi.Ensure(into, w, 3 * h, GlApi.TargetFormat.R8);
            GlApi.RenderInto(framebuffer, into);
            GlApi.UseProgram(packProgram);
            GlApi.BindTexture(0, from.Texture);
            GlApi.Uniform(locPackSrc, 0);
            GlApi.Uniform(locPackSize, w, h);
            GlApi.Uniform(locPackSrcSize, from.Width, from.Height);
            GlApi.FullScreenQuad();
        }

        // the extra picture: the full-size pair warped by the motion in `motion` (w x 5h)
        void Merge(GlApi.Target earlier, GlApi.Target later, GlApi.Target into, int w, int h, uint framebuffer)
        {
            GlApi.Ensure(into, later.Width, later.Height);
            GlApi.RenderInto(framebuffer, into);
            GlApi.UseProgram(mergeProgram);
            GlApi.BindTexture(0, earlier.Texture);
            GlApi.BindTexture(1, later.Texture);
            GlApi.BindTexture(2, motion.Texture);
            GlApi.Uniform(locEarlier, 0); GlApi.Uniform(locLater, 1); GlApi.Uniform(locMotion, 2);
            GlApi.Uniform(locMergeSize, later.Width, later.Height);
            GlApi.Uniform(locMotionSize, w, h);
            GlApi.FullScreenQuad();
            GlApi.BindTexture(0, 0);   // leave unit 0 active, as the other passes expect
        }

        // the frame after `fr` in the queue, or null
        Frame? After(Frame fr) { int i = queue.IndexOf(fr); return i >= 0 && i + 1 < queue.Count ? queue[i + 1] : null; }

        void PairReady(long sequence, int w, int h, uint framebuffer, double now)
        {
            var earlier = queue.Find(fr => fr.Sequence == sequence);
            if (earlier is null || After(earlier) is not { } later) return;   // already off screen
            if (ReferenceEquals(onScreen, earlier.Between)) onScreen = null;
            Merge(earlier.Picture, later.Picture, earlier.Between, w, h, framebuffer);
            earlier.BetweenReady = true; results++;
            turnaround = turnaround == 0 ? now - later.Arrival : turnaround * 0.9 + (now - later.Arrival) * 0.1;
            Adapt();
        }
        GlApi.Target? onScreen;
        long screenId;

        // the picture to draw; its number changes only when a different picture goes on screen
        GlApi.Target Present(GlApi.Target picture, out long id)
        {
            if (!ReferenceEquals(picture, onScreen)) { onScreen = picture; screenId = ++shownId; shownSinceTick++; }
            id = screenId;
            return picture;
        }

        // after each extra picture: a smaller motion size when the network takes too much of the interval, a larger one when the
        // larger one (about twice the work) would still fit easily
        void Adapt()
        {
            if (results < 30 || !Running) return;
            double share = NetworkMilliseconds / 1000 / interval;
            int next = share > 0.6 && rung < MotionHeights.Length - 1 ? rung + 1 : share * 2.1 < 0.45 && rung > lowestUp ? rung - 1 : rung;
            if (next == rung) return;
            if (next > rung) lowestUp = next;   // this size was too slow: stay at or below the next one
            Program.LogError("upscaler", $"frame interpolation: motion {MotionH}p took {NetworkMilliseconds:F1} ms of a {interval * 1000:F0} ms interval, now {MotionHeights[next]}p");
            rung = next;
        }

        // Called on every draw with the stream's newest picture (rgb) and its number; returns the picture to show now and a number
        // that changes whenever that picture does.
        public GlApi.Target Process(GlApi.Target rgb, long frameId, uint framebuffer, out long id)
        {
            if (model is null) Initialize();
            double now = clock.Elapsed.TotalSeconds;
            if (now - tickStart >= 1)
            {
                shownPerSecond = shownSinceTick / (now - tickStart); skippedPerSecond = skippedSinceTick / (now - tickStart);
                shownSinceTick = skippedSinceTick = 0; tickStart = now;
            }

            var (mw, mh) = MotionSize(rgb.Width, rgb.Height);
            if (card?.Failure is { } why)
            {
                cardFailed = why; card.Dispose(); card = null;
                Program.LogError("upscaler", "frame interpolation on the card failed, using DirectML: " + why);
            }
            var engine = NeuralEngines.Resolve(Program.Options.UpscaleNeuralEngine);
            bool onCard = cardFailed is null;
            if (!onCard && card is not null) { card.Dispose(); card = null; foreach (var fr in queue) fr.Sequence = -1; }
            ICardRunner MakeCard(int w, int h) => engine == NeuralEngine.TensorRtRtx
                ? new NeuralRunnerOnCard(model!, w, h, true, channels: 6, scale: 1, outChannels: 5, bytesOut: false)
                : new NeuralRunnerOnCardDml(model!, UpscaleEngine.Gpu.Active?.DxgiIndex ?? 0, w, h, true, channels: 6, scale: 1, outChannels: 5, bytesOut: false);
            if (onCard && card is not null && card.Engine == engine && (card.InWidth != mw || card.InHeight != mh))
            {
                // a new motion size: the current one keeps working until the new one is ready (TensorRT prepares each size for
                // several seconds, and frame interpolation paused for all of it in a self-test)
                if (nextCard is not null && (nextCard.InWidth != mw || nextCard.InHeight != mh || nextCard.Failure is not null)) { nextCard.Dispose(); nextCard = null; }
                try { nextCard ??= MakeCard(mw, mh); }
                catch (Exception ex) { Program.LogError("upscaler", "frame interpolation: motion size " + mh + "p could not start: " + ex.Message); }
                if (nextCard is { SessionReady: true })
                {
                    card.Dispose(); card = nextCard; nextCard = null;
                    results = 0; foreach (var fr in queue) fr.Sequence = -1;
                }
            }
            else if (onCard && (card is null || card.Engine != engine))
            {
                card?.Dispose(); card = null; nextCard?.Dispose(); nextCard = null;
                runner?.Dispose(); runner = null;
                try { card = MakeCard(mw, mh); }
                catch (Exception ex) { cardFailed = ex.Message; Program.LogError("upscaler", "frame interpolation cannot stay on the card, copying through main memory: " + ex.Message); }
                results = 0; foreach (var fr in queue) fr.Sequence = -1;
            }
            else if (nextCard is not null && card is not null && card.InWidth == mw && card.InHeight == mh) { nextCard.Dispose(); nextCard = null; }   // stepped back before it was ready
            if (card is null && (runner is null || runner.InWidth != mw || runner.InHeight != mh))
            {
                runner?.Dispose();
                runner = new NeuralRunner(model!, UpscaleEngine.Gpu.Active?.DxgiIndex ?? 0, true, mw, mh, NeuralEngine.DirectML, channels: 6, scale: 1, outChannels: 5, outBytes: false);
                results = 0; foreach (var fr in queue) fr.Sequence = -1;
            }

            if (frameId != lastFrame || frameId < 0)
            {
                if (lastFrame != long.MinValue && now > lastArrival)
                {
                    // the median of the latest gaps: pictures that arrive late and then in a burst do not move it
                    gaps[gapCount++ % gaps.Length] = now - lastArrival;
                    var sorted = gaps[..Math.Min(gapCount, gaps.Length)];
                    Array.Sort(sorted);
                    interval = Math.Clamp(sorted[sorted.Length / 2], 1.0 / 240, 0.5);
                }
                lastArrival = now;
                lastFrame = frameId;
                // a free frame (the oldest waiting one is given up when all are in use)
                Frame? fresh = null;
                for (int i = 0; i < Frames && fresh is null; i++)
                    if (frames[i] is null) frames[i] = fresh = new Frame();
                    else if (!queue.Contains(frames[i])) fresh = frames[i];
                if (fresh is null) { fresh = queue[0]; queue.RemoveAt(0); }
                if (ReferenceEquals(onScreen, fresh.Picture) || ReferenceEquals(onScreen, fresh.Between)) onScreen = null;
                Copy(rgb, fresh.Picture, framebuffer);
                fresh.Arrival = now; fresh.Start = double.NaN; fresh.Sequence = -1; fresh.BetweenReady = false;
                var earlier = queue.Count > 0 ? queue[^1] : null;
                queue.Add(fresh);
                if (earlier is not null)
                {
                    // the earlier picture starts now, unless the one before it started less than an interval ago (the pictures came
                    // bunched): then it waits, but only 0.85 of an interval after that one, so any delay drains off within a few
                    // pictures instead of staying (0348 held a whole interval and jumped back after 1.5, adding delay and a hitch)
                    var before = queue.Count >= 3 ? queue[^3] : null;
                    double start = now;
                    if (before is not null && !double.IsNaN(before.Start))
                    {
                        double behind = before.Start + interval - now;   // > 0: this picture came early against the even clock
                        start = Math.Max(now, before.Start + interval * (behind > interval ? 0.5 : 0.85));
                    }
                    earlier.Start = start;
                    extraDelay = extraDelay * 0.95 + (start - now) * 0.05;
                    if (Running && earlier.Picture.Width == fresh.Picture.Width && earlier.Picture.Height == fresh.Picture.Height)
                        earlier.Sequence = SubmitPair(earlier.Picture, fresh.Picture, mw, mh, framebuffer);
                }
            }

            // finished pairs: their extra pictures
            if (card is not null)
            {
                GlApi.Ensure(motion, card.InWidth, 5 * card.InHeight, GlApi.TargetFormat.R16F);
                while (card.TakeResult(motion)) PairReady(card.TakenSequence, card.InWidth, card.InHeight, framebuffer, now);
            }
            else if (runner is not null)
            {
                void* result = runner.BeginResult();
                if (result != null)
                {
                    try
                    {
                        GlApi.Ensure(motion, mw, 5 * mh, GlApi.TargetFormat.R16F);
                        GlApi.Upload(motion, result);
                        PairReady(runner.FinishedSequence, mw, mh, framebuffer, now);
                    }
                    finally { runner.EndResult(); }
                }
            }

            if (queue.Count == 0) { id = shownId; return rgb; }
            // no network yet: the newest picture, at once
            if (!Running) { while (queue.Count > 1) queue.RemoveAt(0); return Present(queue[0].Picture, out id); }
            // the picture whose turn it is: the last one that has started
            int k = queue.FindLastIndex(fr => !double.IsNaN(fr.Start) && fr.Start <= now);
            if (k < 0) return Present(queue[0].Picture, out id);
            for (int i = 0; i < k; i++) if (!queue[i].BetweenReady && queue[i].Sequence >= 0) skippedSinceTick++;
            queue.RemoveRange(0, k);
            var on = queue[0];
            double t = now - on.Start;
            if (t < interval / 2) return Present(on.Picture, out id);
            if (on.BetweenReady) return Present(on.Between, out id);
            // the stream paused, or the extra picture is far too late: the next picture
            if (t >= interval * 1.25 && queue.Count > 1) return Present(queue[1].Picture, out id);
            return Present(on.Picture, out id);
        }

        // the pair for the network (six planes at the motion's size, the earlier picture first); its number, or -1
        long SubmitPair(GlApi.Target earlier, GlApi.Target later, int mw, int mh, uint framebuffer)
        {
            if (card is not null)
            {
                int cw = card.InWidth, ch = card.InHeight;   // the working size (a new one may still be loading)
                PackInto(earlier, packedEarlier, cw, ch, framebuffer);
                PackInto(later, packedLater, cw, ch, framebuffer);
                return card.Submit(packedEarlier, packedLater) ? card.SubmittedSequence : -1;
            }
            var r = runner!;
            byte* input = (byte*)r.BeginInput();
            Pack(earlier, input, mw, mh, framebuffer);
            Pack(later, input + 3 * mw * mh, mw, mh, framebuffer);
            return r.EndInput();
        }
        public void Dispose()
        {
            runner?.Dispose(); runner = null;
            card?.Dispose(); card = null; cardFailed = null; nextCard?.Dispose(); nextCard = null;
            GlApi.Release(packedEarlier); GlApi.Release(packedLater);
            GlApi.DeleteProgram(copyProgram); GlApi.DeleteProgram(packProgram); GlApi.DeleteProgram(mergeProgram);
            copyProgram = packProgram = mergeProgram = 0;
            foreach (var fr in frames) if (fr is not null) { GlApi.Release(fr.Picture); GlApi.Release(fr.Between); }
            Array.Clear(frames); queue.Clear();
            GlApi.Release(planarIn); GlApi.Release(motion);
            model = null; lastFrame = long.MinValue; onScreen = null; rung = 1; lowestUp = 0; gapCount = 0; interval = 1.0 / 30; results = 0; turnaround = 0; extraDelay = 0;
        }
    }
}
