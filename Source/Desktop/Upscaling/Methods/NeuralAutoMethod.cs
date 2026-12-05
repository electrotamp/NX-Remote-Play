using System;
using System.Diagnostics;
using System.Linq;
using NxRemotePlay.Client.Platform;

namespace NxRemotePlay.Client.Upscaling
{
    // "AI for games: Auto": the largest game network this graphics card keeps up with at the stream's rate.
    // It starts at the level that worked last time for this card, engine and picture size (Options.NeuralAutoLevels; level 4 the
    // first time) and checks once a second: a network that delivers fewer than 90% of the stream's pictures for two checks in a
    // row moves down one level, and that level is not tried again this session; one that keeps up with its workers under 45% busy
    // for five checks moves up (the next level costs about 1.5x). While a new level loads, the old one keeps drawing, so a switch
    // never shows the plain picture.
    internal sealed class NeuralAutoMethod : UpscaleMethod
    {
        static readonly (UpscaleMethodId Id, string File)[] Levels =
        {
            (UpscaleMethodId.NeuralGame12x4, "game_12x4_u8_x2.onnx"), (UpscaleMethodId.NeuralGameTiny, "game_tiny_u8_x2.onnx"),
            (UpscaleMethodId.NeuralGame20x6, "game_20x6_u8_x2.onnx"), (UpscaleMethodId.NeuralGameLite, "game_lite_u8_x2.onnx"),
            (UpscaleMethodId.NeuralGame28x7, "game_28x7_u8_x2.onnx"), (UpscaleMethodId.NeuralGameFast, "game_fast_u8_x2.onnx"),
            (UpscaleMethodId.NeuralGame40x8, "game_40x8_u8_x2.onnx"), (UpscaleMethodId.NeuralGameBalanced, "game_balanced_u8_x2.onnx"),
            (UpscaleMethodId.NeuralGame56x10, "game_56x10_u8_x2.onnx"),
        };
        const int FirstLevel = 3;

        readonly GlApi.Target scratch = new();   // where a level still loading draws, unseen
        readonly Stopwatch clock = new();
        NeuralMethod? current, pending;
        int level = -1, pendingLevel = -1, tooSlowFrom = Levels.Length;   // tooSlowFrom: the lowest level found too slow
        int slowChecks, roomChecks, switches;
        long lastFrame = long.MinValue;
        int framesSinceTick;
        double streamRate, nextCheck, levelSince;
        string key = "";

        public override UpscaleMethodId Id => UpscaleMethodId.NeuralGameAuto;
        public override string Name => "Neural: Game Auto";
        public override string Summary => "The largest game network your graphics card keeps up with at the stream's rate, chosen while you play.";
        public override UpscaleCost Cost => UpscaleCost.Neural;

        static NeuralMethod Make(int i) =>
            new(Levels[i].Id, "Neural: Game level " + (i + 1), "", Levels[i].File, bytes: true);

        public override string? WhyUnavailable(GpuInfo gpu) => Make(0).WhyUnavailable(gpu);
        public override string? WhyNotNow(int inW, int inH, int outW, int outH) => current?.WhyNotNow(inW, inH, outW, outH);

        public override string StatusNote =>
            current is null ? "" :
            $"Auto at level {level + 1} of {Levels.Length}" + (pending is not null ? $", trying level {pendingLevel + 1}" : "") +
            (tooSlowFrom < Levels.Length ? $" (level {tooSlowFrom + 1} too slow here)" : "") + $", stream {streamRate:F0} fps; " + current.StatusNote;

        public override double? PictureRate => current?.PictureRate;
        // a level switch starts a new series, so the engine never takes the new level's first picture for an old one
        public override long ShownVersion => current is null || current.ShownVersion < 0 ? -1 : ((long)switches << 40) + current.ShownVersion;
        public override (int W, int H)? OutputSize => current?.OutputSize;

        public override void Initialize() => clock.Restart();

        public override void Run(UpscaleFrame f)
        {
            double now = clock.Elapsed.TotalSeconds;
            string wantedKey = $"{UpscaleEngine.Gpu.Renderer}|{NeuralEngines.Resolve(Program.Options.UpscaleNeuralEngine)}|{f.Input.Height}|{Program.Options.UpscaleOutputHeight}".Replace(";", "").Replace("=", "");
            if (wantedKey != key)
            {
                // a new card, engine or picture size: start again from what worked for it last time
                key = wantedKey;
                tooSlowFrom = Levels.Length;
                Switch(Remembered(key) ?? FirstLevel, now, immediately: current is null);
            }
            if (f.FrameId != lastFrame) { lastFrame = f.FrameId; framesSinceTick++; }

            if (pending is not null)
            {
                GlApi.Ensure(scratch, f.Output.Width, f.Output.Height);
                pending.Run(f with { Output = scratch });
                if (pending.HasResult)
                {
                    current?.Dispose();
                    (current, level, pending, pendingLevel) = (pending, pendingLevel, null, -1);
                    switches++; levelSince = now; slowChecks = roomChecks = 0;
                }
            }
            current!.Run(f);

            if (now < nextCheck) return;
            double elapsed = now - (nextCheck - 1);
            nextCheck = now + 1;
            streamRate = elapsed > 0 ? framesSinceTick / elapsed : 0;
            framesSinceTick = 0;
            if (pending is not null || !current.HasResult || now - levelSince < 3 || streamRate < 5) return;
            double rate = current.PictureRate ?? 0;
            if (rate < streamRate * 0.9) { roomChecks = 0; if (++slowChecks >= 2 && level > 0) { tooSlowFrom = level; Switch(level - 1, now, immediately: false); } return; }
            slowChecks = 0;
            if (current.NetworkLoad < 45 && level + 1 < tooSlowFrom) { if (++roomChecks >= 5) Switch(level + 1, now, immediately: false); }
            else { roomChecks = 0; Remember(key, level); }
        }

        void Switch(int to, double now, bool immediately)
        {
            to = Math.Clamp(to, 0, Math.Max(0, Math.Min(tooSlowFrom, Levels.Length) - 1));
            slowChecks = roomChecks = 0;
            if (to == level && pending is null) return;
            pending?.Dispose(); pending = null; pendingLevel = -1;
            var next = Make(to);
            next.Initialize();
            if (immediately || current is null)
            {
                current?.Dispose();
                (current, level) = (next, to);
                switches++; levelSince = now;
                return;
            }
            (pending, pendingLevel) = (next, to);
            Program.LogError("upscaler", $"AI for games Auto: level {level + 1} -> {to + 1} (stream {streamRate:F0} fps, network {current.PictureRate ?? 0:F0}/s, {current.NetworkLoad:F0}% busy)");
        }

        static int? Remembered(string key)
        {
            foreach (var entry in Program.Options.NeuralAutoLevels.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = entry.LastIndexOf('=');
                if (eq > 0 && entry[..eq] == key && int.TryParse(entry[(eq + 1)..], out int saved)) return Math.Clamp(saved, 0, Levels.Length - 1);
            }
            return null;
        }

        static void Remember(string key, int level)
        {
            if (Remembered(key) == level) return;
            var kept = Program.Options.NeuralAutoLevels.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Where(e => e.LastIndexOf('=') is var eq && eq > 0 && e[..eq] != key).TakeLast(15);
            Program.Options.NeuralAutoLevels = string.Join(';', kept.Append(key + "=" + level));
            try { SystemUtil.StoreSettingsString(Program.Options.SerializeToJson()); }
            catch (Exception ex) { Program.LogError("upscaler", "AI for games Auto: level not saved: " + ex.Message); }
        }

        public override void Dispose()
        {
            current?.Dispose(); pending?.Dispose(); current = pending = null;
            level = pendingLevel = -1; key = ""; switches = 0; tooSlowFrom = Levels.Length;
            GlApi.Release(scratch);
        }
    }
}
