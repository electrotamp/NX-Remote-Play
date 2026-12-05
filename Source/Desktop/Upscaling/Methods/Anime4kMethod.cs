namespace NxRemotePlay.Client.Upscaling
{
    // Anime4K (MIT, ThirdParty/anime4k): small convolutional networks written as shaders. A restore network cleans the picture, an
    // upscale network doubles it, and a Lanczos pass fits the doubled picture to the window. Built for cartoon and anime pictures;
    // on game footage with smooth shading it can look over-smoothed, which is why it is one choice among several, not the default.
    // The three variants differ only in network size (S, M, L) and so in cost.
    internal sealed class Anime4kMethod : UpscaleMethod
    {
        readonly UpscaleMethodId id;
        readonly string name, summary, restoreFile, upscaleFile;
        readonly UpscaleCost cost;
        readonly LanczosMethod fit = new();
        MpvHookShader? restore, upscale;

        public Anime4kMethod(UpscaleMethodId id, string name, string summary, UpscaleCost cost, string restoreFile, string upscaleFile)
        {
            this.id = id; this.name = name; this.summary = summary; this.cost = cost; this.restoreFile = restoreFile; this.upscaleFile = upscaleFile;
        }

        public override UpscaleMethodId Id => id;
        public override string Name => name;
        public override string Summary => summary;
        public override UpscaleCost Cost => cost;

        public override string? WhyUnavailable(GpuInfo gpu) => gpu.AtLeastGl(4, 0) ? null : "needs OpenGL 4.0";

        public override void Initialize()
        {
            fit.Initialize();
            restore = new MpvHookShader(restoreFile, GlApi.Resource("upscaling.anime4k." + restoreFile + ".glsl"));
            upscale = new MpvHookShader(upscaleFile, GlApi.Resource("upscaling.anime4k." + upscaleFile + ".glsl"));
            restore.Initialize();
            upscale.Initialize();
        }

        public override void Run(UpscaleFrame f)
        {
            var cleaned = restore!.Run(f.Input, f.Output.Width, f.Output.Height, f.Framebuffer);
            var doubled = upscale!.Run(cleaned, f.Output.Width, f.Output.Height, f.Framebuffer);
            fit.Run(f with { Input = doubled });
        }

        public override void Dispose()
        {
            restore?.Dispose(); upscale?.Dispose(); fit.Dispose();
            restore = upscale = null;
        }
    }
}
