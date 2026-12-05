using System;

namespace NxRemotePlay.Client.Upscaling
{
    // AMD FidelityFX Super Resolution 1 (MIT, ThirdParty/fsr1): EASU (edge-adaptive upscale) enlarges the picture, RCAS (robust
    // contrast-adaptive sharpening) finishes it. The two AMD shaders are used unchanged; the glue around them is ours.
    internal sealed class Fsr1Method : UpscaleMethod
    {
        const string Head = "#version 400 compatibility\n#extension GL_ARB_shading_language_packing : enable\n#define A_GPU 1\n#define A_GLSL 1\n";
        const string EasuMid = """
            #define FSR_EASU_F 1
            uniform sampler2D InputTexture;
            uniform uvec4 con0;
            uniform uvec4 con1;
            uniform uvec4 con2;
            uniform uvec4 con3;
            AF4 FsrEasuRF(AF2 p) { return textureGather(InputTexture, p, 0); }
            AF4 FsrEasuGF(AF2 p) { return textureGather(InputTexture, p, 1); }
            AF4 FsrEasuBF(AF2 p) { return textureGather(InputTexture, p, 2); }

            """;
        const string EasuTail = """

            out vec4 o;
            void main() {
                AF3 c;
                FsrEasuF(c, AU2(gl_FragCoord.xy), con0, con1, con2, con3);
                o = vec4(c, 1.0);
            }
            """;
        const string RcasMid = """
            #define FSR_RCAS_F 1
            uniform sampler2D InputTexture;
            uniform uvec4 con;
            AF4 FsrRcasLoadF(ASU2 p) { return texelFetch(InputTexture, clamp(ivec2(p), ivec2(0), textureSize(InputTexture, 0) - 1), 0); }
            void FsrRcasInputF(inout AF1 r, inout AF1 g, inout AF1 b) {}

            """;
        const string RcasTail = """

            out vec4 o;
            void main() {
                AF1 r, g, b;
                FsrRcasF(r, g, b, AU2(gl_FragCoord.xy), con);
                o = vec4(r, g, b, 1.0);
            }
            """;

        readonly GlApi.Target enlarged = new();
        uint easu, rcas;
        int easuInput, easuC0, easuC1, easuC2, easuC3, rcasInput, rcasCon;

        public override UpscaleMethodId Id => UpscaleMethodId.Fsr1;
        public override string Name => "FSR 1";
        public override string Summary => "AMD FidelityFX Super Resolution 1: rebuilds edges, then sharpens. A good all-round choice on most graphics cards.";
        public override UpscaleCost Cost => UpscaleCost.Medium;

        public override string? WhyUnavailable(GpuInfo gpu) => gpu.AtLeastGl(4, 0) ? null : "needs OpenGL 4.0";

        public override void Initialize()
        {
            string ffxA = GlApi.Resource("upscaling.fsr1.ffx_a.glsl"), ffxFsr = GlApi.Resource("upscaling.fsr1.ffx_fsr1.glsl");
            easu = GlApi.Link(GlApi.PassThroughVertex, Head + ffxA + EasuMid + ffxFsr + EasuTail, "FSR EASU");
            rcas = GlApi.Link(GlApi.PassThroughVertex, Head + ffxA + RcasMid + ffxFsr + RcasTail, "FSR RCAS");
            easuInput = GlApi.Loc(easu, "InputTexture"); easuC0 = GlApi.Loc(easu, "con0"); easuC1 = GlApi.Loc(easu, "con1"); easuC2 = GlApi.Loc(easu, "con2"); easuC3 = GlApi.Loc(easu, "con3");
            rcasInput = GlApi.Loc(rcas, "InputTexture"); rcasCon = GlApi.Loc(rcas, "con");
        }

        static uint Bits(float v) => BitConverter.SingleToUInt32Bits(v);

        public override void Run(UpscaleFrame f)
        {
            int inW = f.Input.Width, inH = f.Input.Height, outW = f.Output.Width, outH = f.Output.Height;
            GlApi.Ensure(enlarged, outW, outH);
            // EASU: AMD's FsrEasuCon (the constant set-up ffx_fsr1.h gives the CPU), ported to C#
            GlApi.RenderInto(f.Framebuffer, enlarged);
            GlApi.UseProgram(easu);
            GlApi.BindTexture(0, f.Input.Texture);
            GlApi.Uniform(easuInput, 0);
            GlApi.Uniform(easuC0, Bits((float)inW / outW), Bits((float)inH / outH), Bits(0.5f * inW / outW - 0.5f), Bits(0.5f * inH / outH - 0.5f));
            GlApi.Uniform(easuC1, Bits(1f / inW), Bits(1f / inH), Bits(1f / inW), Bits(-1f / inH));
            GlApi.Uniform(easuC2, Bits(-1f / inW), Bits(2f / inH), Bits(1f / inW), Bits(2f / inH));
            GlApi.Uniform(easuC3, Bits(0f), Bits(4f / inH), 0u, 0u);
            GlApi.FullScreenQuad();
            // RCAS: FsrRcasCon. 0 stops = sharpest, 2 = none; sharpness 1 -> 0 stops, 0.75 -> 0.25 (AMD's own default is about 0.2)
            float sharp = MathF.Pow(2f, -(1f - f.Sharpness));
            uint half = BitConverter.HalfToUInt16Bits((Half)sharp);
            GlApi.RenderInto(f.Framebuffer, f.Output);
            GlApi.UseProgram(rcas);
            GlApi.BindTexture(0, enlarged.Texture);
            GlApi.Uniform(rcasInput, 0);
            GlApi.Uniform(rcasCon, Bits(sharp), half | (half << 16), 0u, 0u);
            GlApi.FullScreenQuad();
        }

        public override void Dispose()
        {
            GlApi.DeleteProgram(easu); GlApi.DeleteProgram(rcas); easu = rcas = 0;
            GlApi.Release(enlarged);
        }
    }
}
