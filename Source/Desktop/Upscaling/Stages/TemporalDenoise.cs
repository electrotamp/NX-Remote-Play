namespace NxRemotePlay.Client.Upscaling
{
    // An optional step before any upscaling method: motion-guided temporal noise reduction (Shaders/temporal_denoise.glsl).
    // It keeps the previous result as history and only moves it forward when a new video picture has arrived, so drawing the
    // same picture several times (a display faster than the stream) does not change the result.
    internal sealed class TemporalDenoise
    {
        readonly GlApi.Target[] results = { new(), new() };
        uint program;
        int locCur, locHist, locSize, locStrength, locHaveHistory;
        int current = -1;   // index of the newest result, -1 = no history
        long lastFrame = long.MinValue;

        public void Initialize()
        {
            program = GlApi.Link(GlApi.PassThroughVertex, GlApi.Resource("upscaling.temporal_denoise.glsl"), "temporal denoise");
            locCur = GlApi.Loc(program, "cur"); locHist = GlApi.Loc(program, "hist"); locSize = GlApi.Loc(program, "size");
            locStrength = GlApi.Loc(program, "strength"); locHaveHistory = GlApi.Loc(program, "haveHistory");
        }

        // `frameId` changes whenever a new video picture was uploaded; a negative one means unknown (every call is a new picture).
        public GlApi.Target Process(GlApi.Target input, long frameId, float strength, uint framebuffer)
        {
            bool sameSize = current >= 0 && results[current].Width == input.Width && results[current].Height == input.Height;
            if (sameSize && frameId >= 0 && frameId == lastFrame) return results[current];
            int next = current < 0 ? 0 : 1 - current;
            GlApi.Ensure(results[next], input.Width, input.Height);
            GlApi.RenderInto(framebuffer, results[next]);
            GlApi.UseProgram(program);
            GlApi.BindTexture(0, input.Texture);
            GlApi.BindTexture(1, sameSize ? results[current].Texture : input.Texture);
            GlApi.Uniform(locCur, 0); GlApi.Uniform(locHist, 1);
            GlApi.Uniform(locSize, input.Width, input.Height);
            GlApi.Uniform(locStrength, strength);
            GlApi.Uniform(locHaveHistory, sameSize ? 1 : 0);
            GlApi.FullScreenQuad();
            current = next;
            lastFrame = frameId;
            return results[current];
        }

        public void Dispose()
        {
            GlApi.DeleteProgram(program); program = 0;
            foreach (var t in results) GlApi.Release(t);
            current = -1; lastFrame = long.MinValue;
        }
    }
}
