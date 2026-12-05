namespace NxRemotePlay.Client.Upscaling
{
    // How much graphics-card time a method needs, used to step down when the card cannot keep up.
    internal enum UpscaleCost { Light = 0, Medium = 1, Heavy = 2, Neural = 3 }

    // One picture from the stream turned into the size it is shown at. Input is the decoded picture as RGB at its own size,
    // Output is where the method writes the enlarged picture (already sized). Row 0 of both is the top of the picture.
    internal readonly record struct UpscaleFrame(GlApi.Target Input, GlApi.Target Output, uint Framebuffer, float Sharpness, long FrameId);

    // One upscaling method. Methods only touch OpenGL through GlApi and never touch the window or the settings.
    internal abstract class UpscaleMethod
    {
        public abstract UpscaleMethodId Id { get; }
        public abstract string Name { get; }
        public abstract string Summary { get; }
        public abstract UpscaleCost Cost { get; }

        // Null when this graphics card can run the method, otherwise the reason it cannot.
        public virtual string? WhyUnavailable(GpuInfo gpu) => null;

        // Null when the method can draw this enlargement, otherwise why not (some methods only work up to a given factor).
        public virtual string? WhyNotNow(int inputWidth, int inputHeight, int outputWidth, int outputHeight) => null;

        // Builds shaders and buffers; may throw, which marks the method unusable for the session.
        public abstract void Initialize();

        public abstract void Run(UpscaleFrame frame);

        // A short live remark for the status line (for example the achieved rate of a method that runs beside the picture).
        public virtual string StatusNote => "";

        // New pictures per second from a method that runs beside the picture (the screen then changes no faster than this);
        // null for a method that enlarges every picture as it is drawn.
        public virtual double? PictureRate => null;

        // Which picture the last Run put out, for counting the pictures that really change on screen: -1 for a method whose output
        // follows the frame it was given, otherwise a number that changes with each new result (a method that runs beside the picture).
        public virtual long ShownVersion => -1;

        // The size of the picture this method makes, when it is not simply the size it is drawn at (a network doubles its input).
        public virtual (int W, int H)? OutputSize => null;

        public virtual void Dispose() { }
    }
}
