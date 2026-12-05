using System;
using System.Runtime.InteropServices;

namespace NxRemotePlay.Client.Upscaling
{
    // NVIDIA RTX Video Super Resolution, the driver's own AI upscaler for video (it also removes compression damage). It is
    // reached the way web browsers reach it: a Direct3D 11 video processor is asked to enlarge the picture and told, through
    // a driver extension, to use super resolution. Nothing from NVIDIA is shipped; the work is done by the installed driver.
    //
    // The picture crosses from OpenGL to Direct3D and back on the graphics card (WGL_NV_DX_interop2): both Direct3D textures
    // are also OpenGL textures, written and read with a plain copy.
    //
    // The driver offers no way to ask whether super resolution really ran or how strong it is. It only runs when "RTX video
    // enhancement" (super resolution) is switched on in NVIDIA's own software, which also sets its strength; with that off the
    // driver accepts the request and scales plainly (measured on an RTX laptop GPU, driver 610.47, RGB and NV12 input alike).
    // When the driver refuses the request the method reports itself broken and the engine uses another one.
    internal sealed unsafe class RtxVideoMethod : UpscaleMethod
    {
        const uint ReadOnly = 0x0000, WriteDiscard = 0x0002;   // WGL_ACCESS_*_NV
        const int Bgra8 = 87;                                  // DXGI_FORMAT_B8G8R8A8_UNORM
        static readonly Guid SuperResolution = new("d43ce1b3-1f4b-48ac-baee-c3c25375e6f7");   // NVIDIA's video-processor extension
        static readonly Guid VideoDeviceId = new("10EC4D5B-975A-4689-B9E4-D0AAC30FE333"), VideoContextId = new("61F21C45-3C0E-4a74-9CEA-67100D9AD5E4");

        delegate* unmanaged<nint, nint> openDevice;
        delegate* unmanaged<nint, nint, uint, uint, uint, nint> registerObject;
        delegate* unmanaged<nint, int, nint*, int> lockObjects, unlockObjects;

        // Nothing Direct3D-side that super resolution has used is ever released while the app runs. Releasing any of it (the
        // output or input picture, the processor, the device) crashed NVIDIA's driver (nvwgf2umx.dll access violation) in its next
        // call, on every order tried: a stream crashed when its output resolution changed, and a resize self-test reproduced it.
        // So the device lives as long as the app, and the pictures and processor are kept per
        // input size (in practice 720p HOME and 1080p games) and used again when that size comes back. The output picture is 4K (or
        // larger when asked); a smaller output is drawn into its top-left corner by moving the target rectangle. Only the OpenGL
        // sharing, which belongs to one OpenGL context, is opened and closed.
        static nint device, context, videoDevice, videoContext, finished;
        sealed class Pictures
        {
            public int InW, InH, OutW, OutH;
            public nint InputTexture, OutputTexture, Enumerator, Processor, InputView, OutputView;
            // this OpenGL context's side: registered once and kept until the sharing closes (unregistering one set and registering
            // another crashed the driver too)
            public nint InputShared, OutputShared;
            public readonly GlApi.Target Input = new(), Output = new();
        }
        static readonly System.Collections.Generic.List<Pictures> kept = new();
        Pictures? set;   // the pictures in use
        nint interop;   // the sharing with OpenGL
        nint inputShared => set?.InputShared ?? 0;
        nint outputShared => set?.OutputShared ?? 0;
        GlApi.Target input => set!.Input;
        GlApi.Target output => set!.Output;
        nint processor => set?.Processor ?? 0;
        nint inputView => set?.InputView ?? 0;
        nint outputView => set?.OutputView ?? 0;
        uint copyProgram;
        int locSource, locScale;
        bool primed;
        internal static int PrimingPasses = 6;

        public override UpscaleMethodId Id => UpscaleMethodId.RtxVideo;
        public override string Name => "NVIDIA RTX Video";
        public override string Summary => "NVIDIA's AI video upscaler, run by the graphics driver: enlarges the picture and removes compression damage. Needs an RTX card with RTX video enhancement (super resolution) switched on in NVIDIA's own software; with that off the picture is only enlarged plainly.";
        public override UpscaleCost Cost => UpscaleCost.Heavy;

        public override string? WhyUnavailable(GpuInfo gpu) =>
            !OperatingSystem.IsWindows() ? "needs Windows" :
            gpu.Brand != GpuBrand.Nvidia ? "needs an NVIDIA RTX graphics card" : null;

        public override string StatusNote => DriverSetting() is { } s ? "NVIDIA super resolution setting: " + s : "";

        // NVIDIA's own super resolution setting, read only: the display adapter's _User_Global_VAL_SuperResolution. Not
        // documented; the NVIDIA app offers Auto and quality 1 (light) to 4 (strongest), and this PC read 5 with Auto chosen as far as
        // we know (unverified), so 1-4 are shown as the quality and anything else as "Auto or off". The app never changes it.
        static string? cachedSetting;
        static long settingReadAt;
        public static string? DriverSetting()
        {
            if (!OperatingSystem.IsWindows()) return null;
            if (Environment.TickCount64 - settingReadAt < 5000 && settingReadAt != 0) return cachedSetting;
            settingReadAt = Environment.TickCount64;
            cachedSetting = null;
            try
            {
                using var adapters = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
                if (adapters is null) return null;
                foreach (var name in adapters.GetSubKeyNames())
                {
                    if (name.Length != 4 || !char.IsDigit(name[0])) continue;
                    using var adapter = adapters.OpenSubKey(name);
                    if (adapter?.GetValue("_User_Global_VAL_SuperResolution") is int value)
                        return cachedSetting = value is >= 1 and <= 4 ? $"quality {value} of 4" + (value < 4 ? " (4 is the strongest)" : "") : $"Auto or off (value {value}); quality 4 gives the strongest effect";
                }
            }
            catch (Exception) { }
            return null;
        }

        public override void Initialize()
        {
            openDevice = (delegate* unmanaged<nint, nint>)GlApi.Function("wglDXOpenDeviceNV");
            registerObject = (delegate* unmanaged<nint, nint, uint, uint, uint, nint>)GlApi.Function("wglDXRegisterObjectNV");
            lockObjects = (delegate* unmanaged<nint, int, nint*, int>)GlApi.Function("wglDXLockObjectsNV");
            unlockObjects = (delegate* unmanaged<nint, int, nint*, int>)GlApi.Function("wglDXUnlockObjectsNV");

            if (device == 0)
            {
                nint adapter = NvidiaAdapter();
                try
                {
                    nint createdDevice, createdContext;
                    // the adapter is named, so the driver type is "unknown"; 0x820 = video support + BGRA support; 7 = D3D11_SDK_VERSION
                    Check(D3D11CreateDevice(adapter, 0, 0, 0x820, null, 0, 7, &createdDevice, null, &createdContext), "the Direct3D 11 device");
                    device = createdDevice; context = createdContext;
                }
                finally { Release(ref adapter); }
                videoDevice = Query(device, VideoDeviceId, "the video device");
                videoContext = Query(context, VideoContextId, "the video context");
                var query = stackalloc uint[2] { 0, 0 };   // D3D11_QUERY_EVENT
                nint madeQuery;
                Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)Slot(device, 24))(device, query, &madeQuery), "a Direct3D query");
                finished = madeQuery;
            }
            interop = openDevice(device);
            if (interop == 0) throw new Exception("the driver does not share Direct3D pictures with OpenGL");
            copyProgram = GlApi.Link(GlApi.PassThroughVertex,
                "#version 400 compatibility\nuniform sampler2D source;\nuniform vec2 scale;\nout vec4 colour;\nvoid main() { colour = vec4(texelFetch(source, ivec2(gl_FragCoord.xy * scale), 0).rgb, 1.0); }\n", "RTX Video copy");
            locSource = GlApi.Loc(copyProgram, "source"); locScale = GlApi.Loc(copyProgram, "scale");
        }

        int wantedW, wantedH;      // an output size without its own pictures yet, and since when it has been asked for
        long wantedSince;

        public override void Run(UpscaleFrame f)
        {
            int inW = f.Input.Width, inH = f.Input.Height, outW = f.Output.Width, outH = f.Output.Height;
            if (set is null || set.InW != inW || set.InH != inH || set.OutW != outW || set.OutH != outH)
            {
                // super resolution only works when the picture fills the whole output, so every output size has its own pictures;
                // a new output size for the same input (the window being dragged) gets them only after it stayed for half a second,
                // and until then the current pictures are scaled to fit
                var next = kept.Find(p => p.InW == inW && p.InH == inH && p.OutW == outW && p.OutH == outH);
                if (next is null)
                {
                    if (wantedW != outW || wantedH != outH) { (wantedW, wantedH) = (outW, outH); wantedSince = Environment.TickCount64; }
                    bool sameInput = set is not null && set.InW == inW && set.InH == inH;
                    if (!sameInput || Environment.TickCount64 - wantedSince >= 500) next = MakePictures(inW, inH, outW, outH);
                }
                if (next is not null)
                {
                    WaitIdle();
                    set = next;
                    if (set.InputShared == 0) set.InputShared = Share(set.InputTexture, set.Input, set.InW, set.InH, WriteDiscard);
                    if (set.OutputShared == 0) set.OutputShared = Share(set.OutputTexture, set.Output, set.OutW, set.OutH, ReadOnly);
                    if (set.InputView == 0) MakeViews(set);   // after the first registration, as the working order was before
                    primed = false;
                }
            }
            Copy(f.Framebuffer, f.Input.Texture, input, inputShared, 1, 1);

            // a new video processor gives a black picture first and plain scaling for the next few: the first picture is put
            // through several times so that what is shown is already the real result
            for (int pass = primed ? PrimingPasses - 1 : 0; pass < PrimingPasses; pass++)
            {
                // {version 1, method 2 = super resolution, enable}
                var request = stackalloc uint[3] { 1, 2, 1 };
                var id = SuperResolution;
                Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, Guid*, uint, void*, int>)Slot(videoContext, 39))(videoContext, processor, 0, &id, 12, request), "RTX Video Super Resolution (is this an RTX card with a current driver?)");
                var stream = new Stream { Enable = 1, InputSurface = inputView };
                Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, Stream*, int>)Slot(videoContext, 53))(videoContext, processor, outputView, 0, 1, &stream), "the video processor");
                // Direct3D queues its work and locking the shared output does not wait for it: OpenGL would read the picture from
                // one frame earlier (black for the first). An event query answers once everything before it has been done.
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(context, 28))(context, finished);
                ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context, 111))(context);
                int done = 0;
                var waiting = System.Diagnostics.Stopwatch.StartNew();
                while (((delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, int>)Slot(context, 29))(context, finished, &done, 4, 0) != 0 && waiting.ElapsedMilliseconds < 50)
                    System.Threading.Thread.SpinWait(50);
            }
            primed = true;

            // the output picture into the frame (scaled while a new output size is still on its half second)
            Copy(f.Framebuffer, output.Texture, f.Output, outputShared, set.OutW / (float)outW, set.OutH / (float)outH);
        }

        // Draws `source` into `target`. `shared` is the one of the two that Direct3D also owns: it must be locked while OpenGL uses it.
        void Copy(uint framebuffer, uint source, GlApi.Target target, nint shared, float scaleX, float scaleY)
        {
            if (lockObjects(interop, 1, &shared) == 0) throw new Exception("a shared picture could not be locked");
            try
            {
                GlApi.RenderInto(framebuffer, target);
                GlApi.UseProgram(copyProgram);
                GlApi.BindTexture(0, source);
                GlApi.Uniform(locSource, 0);
                GlApi.Uniform(locScale, scaleX, scaleY);
                GlApi.FullScreenQuad();
                GlApi.Detach(framebuffer);
                GlApi.BindTexture(0, 0);
            }
            finally { unlockObjects(interop, 1, &shared); }
        }

        // Lets the card finish everything queued before a picture or the processor is released.
        void WaitIdle()
        {
            if (context == 0 || finished == 0) return;
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(context, 28))(context, finished);
            ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context, 111))(context);
            int done = 0;
            var waiting = System.Diagnostics.Stopwatch.StartNew();
            while (((delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, int>)Slot(context, 29))(context, finished, &done, 4, 0) != 0 && waiting.ElapsedMilliseconds < 200)
                System.Threading.Thread.SpinWait(50);
        }

        static Pictures MakePictures(int inW, int inH, int outW, int outH)
        {
            var p = new Pictures { InW = inW, InH = inH, OutW = outW, OutH = outH };
            p.InputTexture = Texture(inW, inH);
            p.OutputTexture = Texture(outW, outH);
            // progressive, no stated frame rates, the output described at the input's size, normal playback: as MPC Video Renderer
            // describes it (the enlargement comes from the rectangles)
            var content = stackalloc uint[11] { 0, 0, 0, (uint)inW, (uint)inH, 0, 0, (uint)inW, (uint)inH, 0, 0 };
            nint made;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)Slot(videoDevice, 10))(videoDevice, content, &made), "the video processor list");
            p.Enumerator = made;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, nint*, int>)Slot(videoDevice, 4))(videoDevice, p.Enumerator, 0, &made), "the video processor");
            p.Processor = made;
            // full-range RGB in and out, no automatic "enhancements"
            uint colour = 0;
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, void>)Slot(videoContext, 27))(videoContext, p.Processor, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint*, void>)Slot(videoContext, 28))(videoContext, p.Processor, 0, &colour);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint*, void>)Slot(videoContext, 15))(videoContext, p.Processor, &colour);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, void>)Slot(videoContext, 37))(videoContext, p.Processor, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, int, void*, void>)Slot(videoContext, 29))(videoContext, p.Processor, 0, 0, 1, null);   // normal output rate
            kept.Add(p);
            return p;
        }
        static void MakeViews(Pictures p)
        {
            nint made;
            var inputDescription = stackalloc uint[4] { 0, 1, 0, 0 };    // no FourCC, a 2D texture, mip 0, slice 0
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint*, nint*, int>)Slot(videoDevice, 8))(videoDevice, p.InputTexture, p.Enumerator, inputDescription, &made), "the video processor's input");
            p.InputView = made;
            var outputDescription = stackalloc uint[4] { 1, 0, 0, 0 };   // a 2D texture, mip 0
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint*, nint*, int>)Slot(videoDevice, 9))(videoDevice, p.OutputTexture, p.Enumerator, outputDescription, &made), "the video processor's output");
            p.OutputView = made;
            // the whole picture to the whole output (set after the views, as in the order that drew a picture)
            var from = stackalloc int[4] { 0, 0, p.InW, p.InH };
            var to = stackalloc int[4] { 0, 0, p.OutW, p.OutH };
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, int*, void>)Slot(videoContext, 30))(videoContext, p.Processor, 0, 1, from);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, int*, void>)Slot(videoContext, 31))(videoContext, p.Processor, 0, 1, to);
            ((delegate* unmanaged[Stdcall]<nint, nint, int, int*, void>)Slot(videoContext, 13))(videoContext, p.Processor, 1, to);
        }

        static nint Texture(int width, int height)
        {
            // one mip, one slice, no multisampling, default usage, bound as render target and shader resource
            var description = stackalloc uint[11] { (uint)width, (uint)height, 1, 1, Bgra8, 1, 0, 0, 0x20 | 0x8, 0, 0 };
            nint texture;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, void*, nint*, int>)Slot(device, 5))(device, description, null, &texture), "a Direct3D picture");
            return texture;
        }

        nint Share(nint texture, GlApi.Target target, int width, int height, uint access)
        {
            target.Texture = GlApi.NewTexture();
            target.Width = width; target.Height = height;
            nint shared = registerObject(interop, texture, target.Texture, GlApi.Texture2D, access);
            if (shared == 0) throw new Exception("the driver could not share a Direct3D picture with OpenGL");
            // a new OpenGL texture expects mip levels, which these do not have: without this it reads as black
            if (lockObjects(interop, 1, &shared) == 0) throw new Exception("a shared picture could not be locked");
            GlApi.Filter(target.Texture, linear: false);
            unlockObjects(interop, 1, &shared);
            return shared;
        }

        // Called when the app's renderer closes, which is when the app exits (the renderer is made once, ClientApp.Entrypoint).
        // The Direct3D sharing is left as it is and the process's end frees it: undoing it removed the Direct3D device
        // (DXGI_ERROR_DEVICE_REMOVED) and unregistering or releasing anything super resolution had used crashed the driver
        // in testing. Only the OpenGL program is deleted.
        public override void Dispose()
        {
            WaitIdle();
            set = null;
            foreach (var p in kept) { p.InputShared = p.OutputShared = 0; p.Input.Texture = p.Output.Texture = 0; p.Input.Width = p.Output.Width = 0; }
            interop = 0;
            GlApi.DeleteProgram(copyProgram); copyProgram = 0;
        }
        // D3D11_VIDEO_PROCESSOR_STREAM
        [StructLayout(LayoutKind.Sequential)]
        struct Stream
        {
            public int Enable;
            public uint OutputIndex, InputFrameOrField, PastFrames, FutureFrames;
            public nint PastSurfaces, InputSurface, FutureSurfaces, PastSurfacesRight, InputSurfaceRight, FutureSurfacesRight;
        }

        static nint Slot(nint comObject, int index) => (*(nint**)comObject)[index];

        static void Check(int result, string what)
        {
            if (result < 0) throw new Exception($"{what} is not available (0x{result:X8})");
        }

        static nint Query(nint comObject, Guid id, string what)
        {
            nint found;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(comObject, 0))(comObject, &id, &found), what);
            return found;
        }

        static void Release(ref nint comObject)
        {
            if (comObject != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(comObject, 2))(comObject);
            comObject = 0;
        }

        // The first NVIDIA adapter: on a laptop with two graphics chips the default adapter is often the other one.
        static nint NvidiaAdapter()
        {
            var factoryId = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");   // IDXGIFactory1
            Check(CreateDXGIFactory1(ref factoryId, out nint factory), "the graphics adapter list");
            try
            {
                var description = stackalloc byte[512];   // DXGI_ADAPTER_DESC1: a 128-character name, then the vendor id
                for (uint i = 0; i < 16; i++)
                {
                    nint adapter;
                    if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12))(factory, i, &adapter) < 0) break;
                    if (((delegate* unmanaged[Stdcall]<nint, byte*, int>)Slot(adapter, 10))(adapter, description) >= 0 && *(uint*)(description + 256) == 0x10DE) return adapter;
                    Release(ref adapter);
                }
            }
            finally { Release(ref factory); }
            throw new Exception("no NVIDIA graphics card was found");
        }

        [DllImport("dxgi.dll")]
        static extern int CreateDXGIFactory1(ref Guid id, out nint factory);

        [DllImport("d3d11.dll")]
        static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags, int* levels, uint levelCount, uint sdkVersion, nint* device, int* level, nint* context);
    }
}
