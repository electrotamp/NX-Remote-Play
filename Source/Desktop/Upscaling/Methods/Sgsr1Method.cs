namespace NxRemotePlay.Client.Upscaling
{
    // Qualcomm Snapdragon Game Super Resolution 1 (BSD 3-clause, ThirdParty/sgsr1): one pass that finds edges and re-weights a
    // Lanczos filter along them. Cheap, and tuned for sharp game pictures.
    internal sealed class Sgsr1Method : UpscaleMethod
    {
        uint program;
        int locViewport, locInput, locOutSize, locSharpness;

        public override UpscaleMethodId Id => UpscaleMethodId.Sgsr1;
        public override string Name => "SGSR 1";
        public override string Summary => "Qualcomm's Snapdragon Game Super Resolution 1: one pass that sharpens along edges. Light on the graphics card.";
        public override UpscaleCost Cost => UpscaleCost.Light;

        public override string? WhyUnavailable(GpuInfo gpu) => gpu.AtLeastGl(4, 0) ? null : "needs OpenGL 4.0";

        public override void Initialize()
        {
            program = GlApi.Link(GlApi.PassThroughVertex, GlApi.Resource("upscaling.sgsr1.glsl"), "SGSR 1");
            locViewport = GlApi.Loc(program, "ViewportInfo"); locInput = GlApi.Loc(program, "ps0"); locOutSize = GlApi.Loc(program, "outSize"); locSharpness = GlApi.Loc(program, "EdgeSharpnessUniform");
        }

        public override void Run(UpscaleFrame f)
        {
            GlApi.RenderInto(f.Framebuffer, f.Output);
            GlApi.UseProgram(program);
            GlApi.Filter(f.Input.Texture, linear: true);   // SGSR reads the centre pixel with the card's own filtering
            GlApi.BindTexture(0, f.Input.Texture);
            GlApi.Uniform(locInput, 0);
            GlApi.Uniform(locViewport, 1f / f.Input.Width, 1f / f.Input.Height, f.Input.Width, f.Input.Height);
            GlApi.Uniform(locOutSize, f.Output.Width, f.Output.Height);
            GlApi.Uniform(locSharpness, 1f + 1.4f * f.Sharpness);   // 75% -> 2.05, the shader's own default is 2
            GlApi.FullScreenQuad();
            GlApi.Filter(f.Input.Texture, linear: false);
        }

        public override void Dispose() { GlApi.DeleteProgram(program); program = 0; }
    }
}
