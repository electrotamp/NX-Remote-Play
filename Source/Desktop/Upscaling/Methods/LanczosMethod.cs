namespace NxRemotePlay.Client.Upscaling
{
    // Plain Lanczos-3 resampling: the light, always-available method and the last step down when a card is too slow.
    internal sealed class LanczosMethod : UpscaleMethod
    {
        uint program;
        int locSrc, locSrcSize, locOutSize, locSharpness;

        public override UpscaleMethodId Id => UpscaleMethodId.Lanczos;
        public override string Name => "Lanczos";
        public override string Summary => "A clean, sharp enlargement without any edge guessing. Light on the graphics card.";
        public override UpscaleCost Cost => UpscaleCost.Light;

        public override string? WhyUnavailable(GpuInfo gpu) => gpu.AtLeastGl(4, 0) ? null : "needs OpenGL 4.0";

        public override void Initialize()
        {
            program = GlApi.Link(GlApi.PassThroughVertex, GlApi.Resource("upscaling.lanczos.glsl"), "Lanczos");
            locSrc = GlApi.Loc(program, "src"); locSrcSize = GlApi.Loc(program, "srcSize"); locOutSize = GlApi.Loc(program, "outSize"); locSharpness = GlApi.Loc(program, "sharpness");
        }

        public override void Run(UpscaleFrame f)
        {
            GlApi.RenderInto(f.Framebuffer, f.Output);
            GlApi.UseProgram(program);
            GlApi.BindTexture(0, f.Input.Texture);
            GlApi.Uniform(locSrc, 0);
            GlApi.Uniform(locSrcSize, f.Input.Width, f.Input.Height);
            GlApi.Uniform(locOutSize, f.Output.Width, f.Output.Height);
            GlApi.Uniform(locSharpness, f.Sharpness);
            GlApi.FullScreenQuad();
        }

        public override void Dispose() { GlApi.DeleteProgram(program); program = 0; }
    }
}
