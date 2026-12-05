using System.Collections.Generic;
using System.Linq;

namespace NxRemotePlay.Client.Upscaling
{
    // The upscaling choices as people see them: families from the lightest to the strongest, each with levels from light to max.
    // Name and Plain are for everyone; Technical (shown in the hint) says what actually runs. The engine and the logs keep the
    // methods' own names (UpscaleMethod.Name).
    internal static class UpscaleLadder
    {
        internal sealed record Level(UpscaleMethodId Id, string Name, string Technical);
        internal sealed record Family(string Name, string Plain, string Technical, Level[] Levels);

        public static readonly Family[] Families =
        {
            new("Smooth", "A clean, even enlargement with no sharpening tricks. The lightest choice.",
                "Lanczos-3 resampling on the graphics card.",
                new[] { new Level(UpscaleMethodId.Lanczos, "Standard", "Lanczos-3") }),
            new("Sharpen", "Crisper edges and text. Light on any graphics card.",
                "Shader upscalers that find edges and sharpen along them.",
                new[]
                {
                    new Level(UpscaleMethodId.Sgsr1, "Light", "Snapdragon Game Super Resolution 1 (SGSR 1)"),
                    new Level(UpscaleMethodId.Fsr1, "Medium", "AMD FidelityFX Super Resolution 1 (FSR 1: EASU upscale + RCAS sharpening)"),
                    new Level(UpscaleMethodId.Nis, "Max", "NVIDIA Image Scaling (NIS), works on any brand of card"),
                }),
            new("Cartoon and anime", "Cleans up and sharpens drawn outlines, for cartoon-style games. Can smooth away fine texture.",
                "Anime4K's small neural networks run as shaders (restore, then double).",
                new[]
                {
                    new Level(UpscaleMethodId.Anime4kFast, "Light", "Anime4K Fast (Restore CNN S + Upscale CNN x2 S)"),
                    new Level(UpscaleMethodId.Anime4kBalanced, "Medium", "Anime4K Balanced (Restore CNN M + Upscale CNN x2 M)"),
                    new Level(UpscaleMethodId.Anime4kQuality, "Max", "Anime4K Quality (Restore CNN M + Upscale CNN x2 L)"),
                }),
            new("NVIDIA RTX Video", "The NVIDIA driver's own AI enhancement. RTX cards only, and it must be switched on in the NVIDIA app (RTX Video Enhancement, Super Resolution). Its effect is mild; set its quality to 4 there (not Auto) for the strongest result. The AI for games levels are usually crisper on game pictures.",
                "RTX Video Super Resolution through the Direct3D 11 video processor.",
                new[] { new Level(UpscaleMethodId.RtxVideo, "Standard", "RTX Video Super Resolution") }),
            new("AI for games", "A neural network trained on game footage rebuilds lost detail. Higher levels look better but need a stronger graphics card.",
                "Networks made for this app, trained on recorded gameplay (including compressed stream pictures) to imitate Real-ESRGAN. They run beside the picture with DirectML or NVIDIA TensorRT; the picture rate is what your card keeps up with.",
                new[]
                {
                    new Level(UpscaleMethodId.NeuralGameAuto, "Auto", "picks the highest level your graphics card keeps up with at the stream's rate, and moves while you play; it remembers the level for next time"),
                    new Level(UpscaleMethodId.NeuralGame12x4, "1", "the lightest: Game 12x4, about 7 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralGameTiny, "2", "Game Tiny (16x4), about 11 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralGame20x6, "3", "Game 20x6, about 24 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralGameLite, "4", "Game Lite (24x6), about 34 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralGame28x7, "5", "Game 28x7, about 53 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralGameFast, "6", "Game Fast (32x8), about 78 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralGame40x8, "7", "Game 40x8, about 121 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralGameBalanced, "8", "Game Balanced (48x8), about 172 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralGame56x10, "9", "the strongest: Game 56x10, about 290 000 operations per pixel"),
                }),
            new("AI for video and photos", "A neural network for natural-looking pictures, good at cleaning up video compression. Higher levels need a stronger graphics card.",
                "General-purpose networks: two made for this app to imitate NomosUni, and NomosUni compact itself (CC BY 4.0, Philip Hofmann). They run beside the picture.",
                new[]
                {
                    new Level(UpscaleMethodId.NeuralFast, "Light", "Fast (made for this app), about 78 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralBalanced, "Medium", "Balanced (made for this app), about 172 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralNomosUni, "Max", "NomosUni compact (multi-JPEG), about 600 000 operations per pixel"),
                }),
            new("AI for anime", "Large networks for drawn animation. The heaviest choices: they need a powerful graphics card to keep up.",
                "Compact anime networks trained on compressed video. They run beside the picture.",
                new[]
                {
                    new Level(UpscaleMethodId.NeuralHfa2kAvc, "High", "HFA2k AVC compact (CC BY 4.0, Philip Hofmann), about 600 000 operations per pixel"),
                    new Level(UpscaleMethodId.NeuralAnimeVideo, "Max", "Real-ESRGAN anime video v3 (BSD-3), about 600 000 operations per pixel"),
                }),
        };

        // every method in ladder order: the order the U key and the Settings page step through
        public static IEnumerable<UpscaleMethodId> Order => Families.SelectMany(f => f.Levels.Select(l => l.Id));

        public static (Family Family, Level Level)? Find(UpscaleMethodId id)
        {
            foreach (var f in Families)
                foreach (var l in f.Levels)
                    if (l.Id == id) return (f, l);
            return null;
        }

        // a level as words: "Medium", or "level 5 of 9" for a numbered one
        public static string LevelName(Family family, Level level) =>
            char.IsDigit(level.Name[0]) ? $"level {level.Name} of {family.Levels.Count(l => char.IsDigit(l.Name[0]))}" : level.Name;

        // "Sharpen: Medium", "AI for games: level 5 of 9", "Smooth"
        public static string Name(UpscaleMethodId id) =>
            id == UpscaleMethodId.Off ? "Off" : id == UpscaleMethodId.Auto ? "Auto" :
            Find(id) is { } found ? (found.Family.Levels.Length > 1 ? found.Family.Name + ": " + LevelName(found.Family, found.Level) : found.Family.Name) : id.ToString();
    }
}
