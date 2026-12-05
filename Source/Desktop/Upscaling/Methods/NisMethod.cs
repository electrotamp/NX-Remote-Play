using System;
using System.Linq;

namespace NxRemotePlay.Client.Upscaling
{
    // NVIDIA Image Scaling (MIT, ThirdParty/nis): a directional scaling and sharpening filter written as an OpenGL compute shader.
    // It works for enlargements up to 2x per side; a bigger window falls back to another method. The block size follows the
    // card's maker, as NVIDIA's own notes recommend (32x24 on NVIDIA, 32x32 on AMD and Intel).
    internal sealed class NisMethod : UpscaleMethod
    {
        const int ThreadGroupSize = 256, BlockWidth = 32;

        static readonly string[] Uniforms =
        {
            "kDetectRatio", "kDetectThres", "kMinContrastRatio", "kRatioNorm", "kContrastBoost", "kEps", "kSharpStartY", "kSharpScaleY",
            "kSharpStrengthMin", "kSharpStrengthScale", "kSharpLimitMin", "kSharpLimitScale", "kScaleX", "kScaleY",
            "kDstNormX", "kDstNormY", "kSrcNormX", "kSrcNormY",
        };

        uint program, coefScaler, coefUsm;
        int blockHeight, locIn, locOut, locCoefScaler, locCoefUsm;
        int[] locFloat = Array.Empty<int>();
        int[] locUint = Array.Empty<int>();   // input viewport origin/size, output viewport origin/size

        public override UpscaleMethodId Id => UpscaleMethodId.Nis;
        public override string Name => "NVIDIA NIS";
        public override string Summary => "NVIDIA Image Scaling: a directional filter with built-in sharpening. Works up to 2x per side. Medium load.";
        public override UpscaleCost Cost => UpscaleCost.Medium;

        public override string? WhyUnavailable(GpuInfo gpu) => gpu.AtLeastGl(4, 3) ? null : "needs OpenGL 4.3";

        public override string? WhyNotNow(int inW, int inH, int outW, int outH) =>
            outW > inW * 2 || outH > inH * 2 ? "NIS enlarges up to 2x" : null;

        public override void Initialize()
        {
            GlApi.LoadCompute();
            blockHeight = EngineGpuBrandIsNvidia() ? 24 : 32;
            string source = $"#version 430\n#define NIS_GLSL 1\n#define NIS_SCALER 1\n#define NIS_CLAMP_OUTPUT 1\n#define NIS_BLOCK_WIDTH {BlockWidth}\n#define NIS_BLOCK_HEIGHT {blockHeight}\n#define NIS_THREAD_GROUP_SIZE {ThreadGroupSize}\n"
                + string.Concat(Array.ConvertAll(Uniforms, u => "uniform float " + u + ";\n"))
                + "uniform uint kInputViewportOriginX, kInputViewportOriginY, kInputViewportWidth, kInputViewportHeight;\n"
                + "uniform uint kOutputViewportOriginX, kOutputViewportOriginY, kOutputViewportWidth, kOutputViewportHeight;\n"
                + "uniform sampler2D in_texture;\nuniform sampler2D coef_scaler;\nuniform sampler2D coef_usm;\nlayout(rgba16f) uniform writeonly image2D out_texture;\n"
                + GlApi.Resource("upscaling.nis_scaler.glsl")
                + $"\nlayout(local_size_x = {ThreadGroupSize}) in;\nvoid main() {{ NVScaler(gl_WorkGroupID.xy, gl_LocalInvocationID.x); }}\n";
            program = GlApi.LinkCompute(source, "NIS");
            locFloat = Array.ConvertAll(Uniforms, u => GlApi.LocOrMissing(program, u));   // NIS's own set-up writes all of them; the scaler reads most
            locUint = new[] { "kInputViewportOriginX", "kInputViewportOriginY", "kInputViewportWidth", "kInputViewportHeight", "kOutputViewportOriginX", "kOutputViewportOriginY", "kOutputViewportWidth", "kOutputViewportHeight" }
                .Select(n => GlApi.LocOrMissing(program, n)).ToArray();
            locIn = GlApi.Loc(program, "in_texture"); locOut = GlApi.Loc(program, "out_texture");
            locCoefScaler = GlApi.Loc(program, "coef_scaler"); locCoefUsm = GlApi.Loc(program, "coef_usm");
            coefScaler = GlApi.FloatTable(NisCoefficients.FilterSize / 4, NisCoefficients.PhaseCount, NisCoefficients.Scaler);
            coefUsm = GlApi.FloatTable(NisCoefficients.FilterSize / 4, NisCoefficients.PhaseCount, NisCoefficients.Usm);
        }

        static bool EngineGpuBrandIsNvidia() => UpscaleEngine.Gpu.Brand == GpuBrand.Nvidia;

        // NVScalerUpdateConfig (NIS_Config.h) for the SDR case, ported to C#; sharpness 0..1 as in the SDK.
        float[] Constants(float sharpness, int inW, int inH, int outW, int outH)
        {
            float slider = Math.Clamp(sharpness, 0f, 1f) - 0.5f;
            float maxScale = slider >= 0 ? 1.25f : 1.75f, minScale = slider >= 0 ? 1.25f : 1.0f, limitScale = slider >= 0 ? 1.25f : 1.0f;
            float detectRatio = 2 * 1127f / 1024f, detectThres = 64f / 1024f, minContrast = 2f, maxContrast = 10f;
            float sharpStartY = 0.45f, sharpEndY = 0.9f;
            float strengthMin = MathF.Max(0f, 0.4f + slider * minScale * 1.2f), strengthMax = 1.6f + slider * maxScale * 1.8f;
            float limitMin = MathF.Max(0.1f, 0.14f + slider * limitScale * 0.32f), limitMax = 0.5f + slider * limitScale * 0.6f;
            return new[]
            {
                detectRatio, detectThres, minContrast, 1f / (maxContrast - minContrast), 1f, 1f / 255f, sharpStartY, 1f / (sharpEndY - sharpStartY),
                strengthMin, strengthMax - strengthMin, limitMin, limitMax - limitMin, inW / (float)outW, inH / (float)outH,
                1f / outW, 1f / outH, 1f / inW, 1f / inH,
            };
        }

        public override void Run(UpscaleFrame f)
        {
            int inW = f.Input.Width, inH = f.Input.Height, outW = f.Output.Width, outH = f.Output.Height;
            GlApi.UseProgram(program);
            var c = Constants(f.Sharpness, inW, inH, outW, outH);
            for (int i = 0; i < c.Length; i++) GlApi.Uniform(locFloat[i], c[i]);
            uint[] u = { 0, 0, (uint)inW, (uint)inH, 0, 0, (uint)outW, (uint)outH };
            for (int i = 0; i < u.Length; i++) GlApi.UniformUint(locUint[i], u[i]);
            GlApi.Filter(f.Input.Texture, linear: true);
            GlApi.BindTexture(0, f.Input.Texture);
            GlApi.BindTexture(1, coefScaler);
            GlApi.BindTexture(2, coefUsm);
            GlApi.Uniform(locIn, 0); GlApi.Uniform(locCoefScaler, 1); GlApi.Uniform(locCoefUsm, 2);
            GlApi.BindImage(3, f.Output.Texture);
            GlApi.Uniform(locOut, 3);
            GlApi.Dispatch((uint)((outW + BlockWidth - 1) / BlockWidth), (uint)((outH + blockHeight - 1) / blockHeight));
            GlApi.Filter(f.Input.Texture, linear: false);
        }

        public override void Dispose()
        {
            GlApi.DeleteProgram(program); program = 0;
            GlApi.DeleteTexture(coefScaler); GlApi.DeleteTexture(coefUsm); coefScaler = coefUsm = 0;
        }
    }
}
