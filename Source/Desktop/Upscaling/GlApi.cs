using System;
using System.IO;
using System.Text;
using static SDL2.SDL;

namespace NxRemotePlay.Client.Upscaling
{
    // The OpenGL calls the upscaling module needs, loaded through SDL from the renderer's own context, plus small helpers for shaders,
    // textures and render targets. Every call must happen on the thread that owns the context while it is current.
    internal static unsafe class GlApi
    {
        public const uint VertexShader = 0x8B31, FragmentShader = 0x8B30, CompileStatus = 0x8B81, LinkStatus = 0x8B82, CurrentProgram = 0x8B8D;
        public const uint AllAttribBits = 0xFFFFFFFF, TriangleStrip = 5, Blend = 0x0BE2, ScissorTest = 0x0C11, DepthTest = 0x0B71, CullFace = 0x0B44;
        public const uint Texture2D = 0x0DE1, Texture0 = 0x84C0, Framebuffer = 0x8D40, ColorAttachment0 = 0x8CE0, FramebufferComplete = 0x8CD5, FramebufferBinding = 0x8CA6;
        public const uint Rgba16F = 0x881A, Rgba = 0x1908, HalfFloat = 0x140B, Nearest = 0x2600, Linear = 0x2601, ClampToEdge = 0x812F;
        public const uint Vendor = 0x1F00, Renderer = 0x1F01, Version = 0x1F02, Extensions = 0x1F03, NumExtensions = 0x821D;

        static delegate* unmanaged<uint, uint> glCreateShader;
        static delegate* unmanaged<uint, int, byte**, int*, void> glShaderSource;
        static delegate* unmanaged<uint, void> glCompileShader;
        static delegate* unmanaged<uint, uint, int*, void> glGetShaderiv;
        static delegate* unmanaged<uint, int, int*, byte*, void> glGetShaderInfoLog;
        static delegate* unmanaged<uint> glCreateProgram;
        static delegate* unmanaged<uint, uint, void> glAttachShader;
        static delegate* unmanaged<uint, void> glLinkProgram;
        static delegate* unmanaged<uint, uint, int*, void> glGetProgramiv;
        static delegate* unmanaged<uint, int, int*, byte*, void> glGetProgramInfoLog;
        static delegate* unmanaged<uint, void> glDeleteShader;
        static delegate* unmanaged<uint, void> glDeleteProgram;
        static delegate* unmanaged<uint, byte*, int> glGetUniformLocation;
        static delegate* unmanaged<uint, byte*> glGetString;
        static delegate* unmanaged<uint, uint, byte*> glGetStringi;
        static delegate* unmanaged<uint, int*, void> glGetIntegerv;
        static delegate* unmanaged<uint> glGetError;
        static delegate* unmanaged<uint, void> glDisable;
        static delegate* unmanaged<void> glFinish;
        static delegate* unmanaged<uint, void> glActiveTexture;
        static delegate* unmanaged<uint, uint, void> glBindTexture;
        static delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> glTexImage2D;
        static delegate* unmanaged<uint, uint, int, void> glTexParameteri;
        static delegate* unmanaged<int, uint*, void> glGenTextures;
        static delegate* unmanaged<int, uint*, void> glDeleteTextures;
        static delegate* unmanaged<int, uint*, void> glGenFramebuffers;
        static delegate* unmanaged<uint, uint, void> glBindFramebuffer;
        static delegate* unmanaged<uint, uint, uint, uint, int, void> glFramebufferTexture2D;
        static delegate* unmanaged<uint, uint> glCheckFramebufferStatus;
        static delegate* unmanaged<uint, void> glPushAttrib;
        static delegate* unmanaged<void> glPopAttrib;
        static delegate* unmanaged<int, int, int, int, void> glViewport;
        static delegate* unmanaged<uint, void> glBegin;
        static delegate* unmanaged<void> glEnd;
        static delegate* unmanaged<float, float, void> glVertex2f;
        static delegate* unmanaged<float, float, void> glTexCoord2f;
        static delegate* unmanaged<uint, void> glUseProgramRaw;
        static delegate* unmanaged<int, int, void> glUniform1iRaw;
        static delegate* unmanaged<int, float, void> glUniform1fRaw;
        static delegate* unmanaged<int, float, float, void> glUniform2fRaw;
        static delegate* unmanaged<int, float, float, float, float, void> glUniform4fRaw;
        static delegate* unmanaged<int, uint, uint, uint, uint, void> glUniform4uiRaw;
        static delegate* unmanaged<int, int, int, int, int, void> glUniform4iRaw;

        static delegate* unmanaged<uint, uint, uint, void> glDispatchCompute;
        static delegate* unmanaged<uint, uint, int, byte, int, uint, uint, void> glBindImageTexture;
        static delegate* unmanaged<uint, void> glMemoryBarrier;
        static delegate* unmanaged<int, uint, void> glUniform1uiRaw;
        static delegate* unmanaged<uint, uint, void> glBindBuffer;
        static delegate* unmanaged<uint, int, void> glPixelStorei;
        static delegate* unmanaged<uint, int, uint, uint, void*, void> glGetTexImage;
        static delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void> glTexSubImage2D;
        static delegate* unmanaged<int, uint*, void> glGenBuffers;
        static delegate* unmanaged<int, uint*, void> glDeleteBuffers;
        static delegate* unmanaged<uint, nint, void*, uint, void> glBufferData;

        static bool loaded, computeLoaded;

        public static int VersionMajor { get; private set; }
        public static int VersionMinor { get; private set; }
        public static bool AtLeast(int major, int minor) => VersionMajor > major || (VersionMajor == major && VersionMinor >= minor);

        static nint Proc(string name)
        {
            var p = SDL_GL_GetProcAddress(name);
            if (p == IntPtr.Zero) throw new Exception("OpenGL function " + name + " is not available");
            return p;
        }

        // Needs the renderer's context to be current (SDL_GL_BindTexture makes it so).
        public static void Load()
        {
            if (loaded) return;
            glCreateShader = (delegate* unmanaged<uint, uint>)Proc("glCreateShader");
            glShaderSource = (delegate* unmanaged<uint, int, byte**, int*, void>)Proc("glShaderSource");
            glCompileShader = (delegate* unmanaged<uint, void>)Proc("glCompileShader");
            glGetShaderiv = (delegate* unmanaged<uint, uint, int*, void>)Proc("glGetShaderiv");
            glGetShaderInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)Proc("glGetShaderInfoLog");
            glCreateProgram = (delegate* unmanaged<uint>)Proc("glCreateProgram");
            glAttachShader = (delegate* unmanaged<uint, uint, void>)Proc("glAttachShader");
            glLinkProgram = (delegate* unmanaged<uint, void>)Proc("glLinkProgram");
            glGetProgramiv = (delegate* unmanaged<uint, uint, int*, void>)Proc("glGetProgramiv");
            glGetProgramInfoLog = (delegate* unmanaged<uint, int, int*, byte*, void>)Proc("glGetProgramInfoLog");
            glDeleteShader = (delegate* unmanaged<uint, void>)Proc("glDeleteShader");
            glDeleteProgram = (delegate* unmanaged<uint, void>)Proc("glDeleteProgram");
            glGetUniformLocation = (delegate* unmanaged<uint, byte*, int>)Proc("glGetUniformLocation");
            glGetString = (delegate* unmanaged<uint, byte*>)Proc("glGetString");
            glGetIntegerv = (delegate* unmanaged<uint, int*, void>)Proc("glGetIntegerv");
            glGetError = (delegate* unmanaged<uint>)Proc("glGetError");
            glDisable = (delegate* unmanaged<uint, void>)Proc("glDisable");
            glFinish = (delegate* unmanaged<void>)Proc("glFinish");
            glActiveTexture = (delegate* unmanaged<uint, void>)Proc("glActiveTexture");
            glBindTexture = (delegate* unmanaged<uint, uint, void>)Proc("glBindTexture");
            glTexImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)Proc("glTexImage2D");
            glTexParameteri = (delegate* unmanaged<uint, uint, int, void>)Proc("glTexParameteri");
            glGenTextures = (delegate* unmanaged<int, uint*, void>)Proc("glGenTextures");
            glDeleteTextures = (delegate* unmanaged<int, uint*, void>)Proc("glDeleteTextures");
            glGenFramebuffers = (delegate* unmanaged<int, uint*, void>)Proc("glGenFramebuffers");
            glBindFramebuffer = (delegate* unmanaged<uint, uint, void>)Proc("glBindFramebuffer");
            glFramebufferTexture2D = (delegate* unmanaged<uint, uint, uint, uint, int, void>)Proc("glFramebufferTexture2D");
            glCheckFramebufferStatus = (delegate* unmanaged<uint, uint>)Proc("glCheckFramebufferStatus");
            glPushAttrib = (delegate* unmanaged<uint, void>)Proc("glPushAttrib");
            glPopAttrib = (delegate* unmanaged<void>)Proc("glPopAttrib");
            glViewport = (delegate* unmanaged<int, int, int, int, void>)Proc("glViewport");
            glBegin = (delegate* unmanaged<uint, void>)Proc("glBegin");
            glEnd = (delegate* unmanaged<void>)Proc("glEnd");
            glVertex2f = (delegate* unmanaged<float, float, void>)Proc("glVertex2f");
            glTexCoord2f = (delegate* unmanaged<float, float, void>)Proc("glTexCoord2f");
            glUseProgramRaw = (delegate* unmanaged<uint, void>)Proc("glUseProgram");
            glUniform1iRaw = (delegate* unmanaged<int, int, void>)Proc("glUniform1i");
            glUniform1fRaw = (delegate* unmanaged<int, float, void>)Proc("glUniform1f");
            glUniform2fRaw = (delegate* unmanaged<int, float, float, void>)Proc("glUniform2f");
            glUniform4fRaw = (delegate* unmanaged<int, float, float, float, float, void>)Proc("glUniform4f");
            glUniform4uiRaw = (delegate* unmanaged<int, uint, uint, uint, uint, void>)Proc("glUniform4ui");
            glUniform4iRaw = (delegate* unmanaged<int, int, int, int, int, void>)Proc("glUniform4i");
            glBindBuffer = (delegate* unmanaged<uint, uint, void>)Proc("glBindBuffer");
            glPixelStorei = (delegate* unmanaged<uint, int, void>)Proc("glPixelStorei");
            glGetTexImage = (delegate* unmanaged<uint, int, uint, uint, void*, void>)Proc("glGetTexImage");
            glTexSubImage2D = (delegate* unmanaged<uint, int, int, int, int, int, uint, uint, void*, void>)Proc("glTexSubImage2D");
            glGenBuffers = (delegate* unmanaged<int, uint*, void>)Proc("glGenBuffers");
            glDeleteBuffers = (delegate* unmanaged<int, uint*, void>)Proc("glDeleteBuffers");
            glBufferData = (delegate* unmanaged<uint, nint, void*, uint, void>)Proc("glBufferData");
            var gs = SDL_GL_GetProcAddress("glGetStringi");
            glGetStringi = gs == IntPtr.Zero ? null : (delegate* unmanaged<uint, uint, byte*>)gs;
            ParseVersion();
            loaded = true;
        }

        // Compute shaders (OpenGL 4.3): loaded only by the methods that need them.
        public static void LoadCompute()
        {
            if (computeLoaded) return;
            glDispatchCompute = (delegate* unmanaged<uint, uint, uint, void>)Proc("glDispatchCompute");
            glBindImageTexture = (delegate* unmanaged<uint, uint, int, byte, int, uint, uint, void>)Proc("glBindImageTexture");
            glMemoryBarrier = (delegate* unmanaged<uint, void>)Proc("glMemoryBarrier");
            glUniform1uiRaw = (delegate* unmanaged<int, uint, void>)Proc("glUniform1ui");
            computeLoaded = true;
        }

        static void ParseVersion()
        {
            var text = GetString(Version);   // "4.6.0 NVIDIA 551.23", "3.3 (Compatibility Profile) Mesa ..."
            int i = 0;
            while (i < text.Length && !char.IsDigit(text[i])) i++;
            int j = i;
            while (j < text.Length && (char.IsDigit(text[j]) || text[j] == '.')) j++;
            var parts = text[i..j].Split('.');
            VersionMajor = parts.Length > 0 && int.TryParse(parts[0], out var a) ? a : 0;
            VersionMinor = parts.Length > 1 && int.TryParse(parts[1], out var b) ? b : 0;
        }

        public static string GetString(uint name) => glGetString(name) is var p && p != null ? new string((sbyte*)p) : "";

        public static bool HasExtension(string wanted)
        {
            if (glGetStringi is null) return Array.IndexOf(GetString(Extensions).Split(' '), wanted) >= 0;
            int n = 0;
            glGetIntegerv(NumExtensions, &n);
            for (uint i = 0; i < n; i++)
                if (new string((sbyte*)glGetStringi(Extensions, i)) == wanted) return true;
            return false;
        }

        public static int GetInt(uint name) { int v = 0; glGetIntegerv(name, &v); return v; }
        public static uint GetError() => glGetError();
        public static void ClearErrors() { while (glGetError() != 0) { } }
        public static void Finish() => glFinish();
        public static void Flush() => ((delegate* unmanaged<void>)Proc("glFlush"))();
        public static void BindBuffer(uint target, uint buffer) => glBindBuffer(target, buffer);
        // a buffer name with no storage yet (D3d12Gl gives it shared memory)
        public static uint NewEmptyBuffer() { uint b = 0; glGenBuffers(1, &b); return b; }

        // ---- state ----
        public static void PushAll() => glPushAttrib(AllAttribBits);
        public static void PopAll() => glPopAttrib();
        public static void DisableFixedFunction() { glDisable(Blend); glDisable(ScissorTest); glDisable(DepthTest); glDisable(CullFace); }
        public static void Viewport(int x, int y, int w, int h) => glViewport(x, y, w, h);
        public static void UseProgram(uint program) => glUseProgramRaw(program);
        public static void BindFramebuffer(uint fbo) => glBindFramebuffer(Framebuffer, fbo);

        public static void Uniform(int loc, int v) => glUniform1iRaw(loc, v);
        public static void Uniform(int loc, float v) => glUniform1fRaw(loc, v);
        public static void Uniform(int loc, float x, float y) => glUniform2fRaw(loc, x, y);
        public static void Uniform(int loc, float x, float y, float z, float w) => glUniform4fRaw(loc, x, y, z, w);
        public static void Uniform(int loc, uint x, uint y, uint z, uint w) => glUniform4uiRaw(loc, x, y, z, w);
        public static void Uniform(int loc, int x, int y, int z, int w) => glUniform4iRaw(loc, x, y, z, w);
        public static void UniformUint(int loc, uint v) => glUniform1uiRaw(loc, v);

        public const uint ComputeShader = 0x91B9, WriteOnly = 0x88B9, AllBarrierBits = 0xFFFFFFFF, Rgba32F = 0x8814, Float = 0x1406;

        public static void BindImage(int unit, uint texture) => glBindImageTexture((uint)unit, texture, 0, 0, 0, WriteOnly, Rgba16F);
        public static void Dispatch(uint x, uint y) { glDispatchCompute(x, y, 1); glMemoryBarrier(AllBarrierBits); }

        // A small RGBA32F lookup table (width texels wide), sampled without filtering.
        public static uint FloatTable(int width, int height, float[] rgba)
        {
            uint tex = 0;
            // SDL leaves its own upload settings behind (a pixel buffer, a row length, byte alignment); start from plain ones and put them back
            uint previousUnpackBuffer = (uint)GetInt(0x88EF);
            int previousRowLength = GetInt(0x0CF2), previousAlignment = GetInt(0x0CF5);
            glBindBuffer(0x88EC, 0);
            glPixelStorei(0x0CF2, 0);
            glPixelStorei(0x0CF5, 4);
            fixed (float* p = rgba)
            {
                glGenTextures(1, &tex);
                glActiveTexture(Texture0);
                glBindTexture(Texture2D, tex);
                glTexImage2D(Texture2D, 0, (int)Rgba32F, width, height, 0, Rgba, Float, p);
            }
            glBindBuffer(0x88EC, previousUnpackBuffer);
            glPixelStorei(0x0CF2, previousRowLength);
            glPixelStorei(0x0CF5, previousAlignment);
            glTexParameteri(Texture2D, 0x2801, (int)Nearest);
            glTexParameteri(Texture2D, 0x2800, (int)Nearest);
            glTexParameteri(Texture2D, 0x2802, (int)ClampToEdge);
            glTexParameteri(Texture2D, 0x2803, (int)ClampToEdge);
            return tex;
        }

        // Copies a single-channel target to / from CPU memory (16-bit floats or bytes, rows packed). SDL leaves its own pixel-transfer settings
        // behind (a pixel buffer, a row length), so plain ones are set for the copy and the old ones put back.
        public static void Download(Target t, void* destination)
        {
            uint buffer = (uint)GetInt(0x88ED); int rowLength = GetInt(0x0D02), alignment = GetInt(0x0D05);
            glBindBuffer(0x88EB, 0); glPixelStorei(0x0D02, 0); glPixelStorei(0x0D05, 1);
            glActiveTexture(Texture0);
            glBindTexture(Texture2D, t.Texture);
            glGetTexImage(Texture2D, 0, Red, t.Format == TargetFormat.R8 ? UnsignedByte : HalfFloat, destination);
            glBindBuffer(0x88EB, buffer); glPixelStorei(0x0D02, rowLength); glPixelStorei(0x0D05, alignment);
        }

        public static void Upload(Target t, void* source)
        {
            uint buffer = (uint)GetInt(0x88EF); int rowLength = GetInt(0x0CF2), alignment = GetInt(0x0CF5);
            glBindBuffer(0x88EC, 0); glPixelStorei(0x0CF2, 0); glPixelStorei(0x0CF5, 1);
            glActiveTexture(Texture0);
            glBindTexture(Texture2D, t.Texture);
            glTexSubImage2D(Texture2D, 0, 0, 0, t.Width, t.Height, Red, t.Format == TargetFormat.R8 ? UnsignedByte : HalfFloat, source);
            glBindBuffer(0x88EC, buffer); glPixelStorei(0x0CF2, rowLength); glPixelStorei(0x0CF5, alignment);
        }

        public static void DeleteTexture(uint texture) { if (texture != 0) glDeleteTextures(1, &texture); }

        // A buffer object of `bytes` on the card, for pictures shared with CUDA (CudaGl).
        public static uint NewPixelBuffer(long bytes)
        {
            uint buffer = 0, previous = (uint)GetInt(0x88ED);
            glGenBuffers(1, &buffer);
            glBindBuffer(0x88EB, buffer);
            glBufferData(0x88EB, (nint)bytes, null, 0x88E9);   // GL_STREAM_COPY: written and read by the card
            glBindBuffer(0x88EB, previous);
            return buffer;
        }

        public static void DeleteBuffer(uint buffer) { if (buffer != 0) glDeleteBuffers(1, &buffer); }

        // As Download / Upload, but into / from a buffer object on the card: no copy through main memory.
        // a single-channel target's size in bytes (R8 or R16F)
        public static long Bytes(Target t) => (long)t.Width * t.Height * (t.Format == TargetFormat.R8 ? 1 : 2);

        public static void DownloadToBuffer(Target t, uint pixelBuffer, long offset = 0)
        {
            uint buffer = (uint)GetInt(0x88ED); int rowLength = GetInt(0x0D02), alignment = GetInt(0x0D05);
            glBindBuffer(0x88EB, pixelBuffer); glPixelStorei(0x0D02, 0); glPixelStorei(0x0D05, 1);
            glActiveTexture(Texture0);
            glBindTexture(Texture2D, t.Texture);
            glGetTexImage(Texture2D, 0, Red, t.Format == TargetFormat.R8 ? UnsignedByte : HalfFloat, (void*)offset);
            glBindBuffer(0x88EB, buffer); glPixelStorei(0x0D02, rowLength); glPixelStorei(0x0D05, alignment);
        }

        public static void UploadFromBuffer(Target t, uint pixelBuffer)
        {
            uint buffer = (uint)GetInt(0x88EF); int rowLength = GetInt(0x0CF2), alignment = GetInt(0x0CF5);
            glBindBuffer(0x88EC, pixelBuffer); glPixelStorei(0x0CF2, 0); glPixelStorei(0x0CF5, 1);
            glActiveTexture(Texture0);
            glBindTexture(Texture2D, t.Texture);
            glTexSubImage2D(Texture2D, 0, 0, 0, t.Width, t.Height, Red, t.Format == TargetFormat.R8 ? UnsignedByte : HalfFloat, null);
            glBindBuffer(0x88EC, buffer); glPixelStorei(0x0CF2, rowLength); glPixelStorei(0x0CF5, alignment);
        }

        // ---- shaders ----
        static string InfoLog(uint obj, bool isShader)
        {
            int len = 0;
            if (isShader) glGetShaderiv(obj, 0x8B84, &len); else glGetProgramiv(obj, 0x8B84, &len);
            if (len <= 1) return "";
            var buf = new byte[len];
            int got = 0;
            fixed (byte* b = buf) { if (isShader) glGetShaderInfoLog(obj, len, &got, b); else glGetProgramInfoLog(obj, len, &got, b); }
            return Encoding.ASCII.GetString(buf, 0, Math.Max(0, Math.Min(got, len)));
        }

        static uint Compile(uint type, string source, string what)
        {
            uint shader = glCreateShader(type);
            var bytes = Encoding.ASCII.GetBytes(source + "\0");
            fixed (byte* p = bytes)
            {
                byte* pp = p;
                int len = bytes.Length - 1;
                glShaderSource(shader, 1, &pp, &len);
            }
            glCompileShader(shader);
            int ok = 0;
            glGetShaderiv(shader, CompileStatus, &ok);
            if (ok == 0) throw new Exception(what + " shader: " + InfoLog(shader, true));
            return shader;
        }

        public const string PassThroughVertex = "#version 400 compatibility\nvoid main() { gl_Position = gl_Vertex; }\n";

        public static uint Link(string vertex, string fragment, string what)
        {
            uint vs = Compile(VertexShader, vertex, what + " vertex"), fs = Compile(FragmentShader, fragment, what + " fragment");
            uint program = glCreateProgram();
            glAttachShader(program, vs);
            glAttachShader(program, fs);
            glLinkProgram(program);
            int ok = 0;
            glGetProgramiv(program, LinkStatus, &ok);
            glDeleteShader(vs);
            glDeleteShader(fs);
            if (ok == 0) throw new Exception(what + " link: " + InfoLog(program, false));
            return program;
        }

        public static uint LinkCompute(string source, string what)
        {
            uint cs = Compile(ComputeShader, source, what + " compute");
            uint program = glCreateProgram();
            glAttachShader(program, cs);
            glLinkProgram(program);
            int ok = 0;
            glGetProgramiv(program, LinkStatus, &ok);
            glDeleteShader(cs);
            if (ok == 0) throw new Exception(what + " link: " + InfoLog(program, false));
            return program;
        }

        public static void DeleteProgram(uint program) { if (program != 0) glDeleteProgram(program); }

        // A uniform the driver removed (unused) comes back -1; throw so a broken shader is found at set-up, not drawn blank.
        public static int Loc(uint program, string name)
        {
            var b = Encoding.ASCII.GetBytes(name + "\0");
            int loc;
            fixed (byte* p = b) loc = glGetUniformLocation(program, p);
            if (loc < 0) throw new Exception("shader input " + name + " was optimised away");
            return loc;
        }

        // For the settings of a third-party shader, where the driver may drop one the chosen path never reads: -1 is ignored when set.
        public static int LocOrMissing(uint program, string name)
        {
            var b = Encoding.ASCII.GetBytes(name + " ");
            fixed (byte* p = b) return glGetUniformLocation(program, p);
        }

        public static string Resource(string name)
        {
            using var s = typeof(GlApi).Assembly.GetManifestResourceStream(name) ?? throw new Exception("missing resource " + name);
            using var r = new StreamReader(s, Encoding.ASCII);
            return r.ReadToEnd();
        }

        // ---- textures and render targets ----
        // RGBA16F is the working format; R16F and R8 are one-channel formats used to move planar data to and from the CPU (R8 is a normalised byte).
        public enum TargetFormat { Rgba16F, R16F, R8 }

        public sealed class Target
        {
            public uint Texture;
            public int Width, Height;
            public TargetFormat Format;
        }

        const uint R16F = 0x822D, R8 = 0x8229, Red = 0x1903, UnsignedByte = 0x1401;

        public static void Ensure(Target t, int w, int h, TargetFormat format = TargetFormat.Rgba16F)
        {
            if (t.Texture != 0 && t.Width == w && t.Height == h && t.Format == format) return;
            Release(t);
            t.Format = format;
            uint tex = 0;
            glGenTextures(1, &tex);
            glActiveTexture(Texture0);
            glBindTexture(Texture2D, tex);
            glTexImage2D(Texture2D, 0, (int)(format == TargetFormat.Rgba16F ? Rgba16F : format == TargetFormat.R16F ? R16F : R8), w, h, 0, format == TargetFormat.Rgba16F ? Rgba : Red, format == TargetFormat.R8 ? UnsignedByte : HalfFloat, null);
            glTexParameteri(Texture2D, 0x2801, (int)Nearest);
            glTexParameteri(Texture2D, 0x2800, (int)Nearest);
            glTexParameteri(Texture2D, 0x2802, (int)ClampToEdge);
            glTexParameteri(Texture2D, 0x2803, (int)ClampToEdge);
            t.Texture = tex; t.Width = w; t.Height = h;
        }

        public static void Release(Target t)
        {
            if (t.Texture == 0) return;
            uint old = t.Texture;
            glDeleteTextures(1, &old);
            t.Texture = 0; t.Width = t.Height = 0;
        }

        public static void Filter(uint texture, bool linear)
        {
            glActiveTexture(Texture0);
            glBindTexture(Texture2D, texture);
            glTexParameteri(Texture2D, 0x2801, (int)(linear ? Linear : Nearest));
            glTexParameteri(Texture2D, 0x2800, (int)(linear ? Linear : Nearest));
        }

        public static uint NewFramebuffer() { uint f = 0; glGenFramebuffers(1, &f); return f; }
        public static uint NewTexture() { uint t = 0; glGenTextures(1, &t); return t; }

        // Takes the picture off the framebuffer again (for one that another graphics interface owns between draws).
        public static void Detach(uint fbo)
        {
            glBindFramebuffer(Framebuffer, fbo);
            glFramebufferTexture2D(Framebuffer, ColorAttachment0, Texture2D, 0, 0);
        }

        // A function of the graphics driver outside the set this layer wraps (a method's own extension).
        public static nint Function(string name) => Proc(name);

        public static void RenderInto(uint fbo, Target target)
        {
            glBindFramebuffer(Framebuffer, fbo);
            glFramebufferTexture2D(Framebuffer, ColorAttachment0, Texture2D, target.Texture, 0);
            if (glCheckFramebufferStatus(Framebuffer) != FramebufferComplete) throw new Exception("framebuffer incomplete");
            glViewport(0, 0, target.Width, target.Height);
        }

        public static void BindTexture(int unit, uint texture)
        {
            glActiveTexture(Texture0 + (uint)unit);
            glBindTexture(Texture2D, texture);
        }

        public static void FullScreenQuad() => Quad(-1, -1, 1, 1);

        public static void Quad(float x0, float y0, float x1, float y1)
        {
            glBegin(TriangleStrip);
            glTexCoord2f(0, 0); glVertex2f(x0, y0);
            glTexCoord2f(1, 0); glVertex2f(x1, y0);
            glTexCoord2f(0, 1); glVertex2f(x0, y1);
            glTexCoord2f(1, 1); glVertex2f(x1, y1);
            glEnd();
        }
    }
}
