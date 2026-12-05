using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace NxRemotePlay.Client.Upscaling
{
    internal enum GpuBrand { Unknown, Nvidia, Amd, Intel, Other }

    // What the graphics card can do, so each upscaling method can say whether it can run here. The OpenGL part is read from the
    // renderer's own context; the adapter list (names, memory) comes from DXGI on Windows and is available before any window exists.
    internal sealed class GpuInfo
    {
        public sealed record Adapter(string Name, GpuBrand Brand, long DedicatedMegabytes, int DxgiIndex);

        public string Renderer = "", Vendor = "", Version = "";
        public GpuBrand Brand;
        public int GlMajor, GlMinor;
        public bool HasOpenGl;
        public bool Software;
        public readonly List<Adapter> Adapters = new();

        // The adapter OpenGL is running on: the one of the same brand with the most dedicated memory.
        public Adapter? Active
        {
            get
            {
                Adapter? best = null;
                foreach (var a in Adapters)
                    if ((Brand == GpuBrand.Unknown || a.Brand == Brand) && (best is null || a.DedicatedMegabytes > best.DedicatedMegabytes)) best = a;
                return best;
            }
        }

        public long DedicatedMegabytes => Active?.DedicatedMegabytes ?? 0;
        public bool AtLeastGl(int major, int minor) => GlMajor > major || (GlMajor == major && GlMinor >= minor);

        static GpuBrand BrandOf(string text)
        {
            var t = text.ToLowerInvariant();
            if (t.Contains("nvidia") || t.Contains("geforce") || t.Contains("quadro")) return GpuBrand.Nvidia;
            if (t.Contains("amd") || t.Contains("radeon") || t.Contains("ati ")) return GpuBrand.Amd;
            if (t.Contains("intel")) return GpuBrand.Intel;
            if (t.Length == 0) return GpuBrand.Unknown;
            return GpuBrand.Other;
        }

        static GpuBrand BrandOfPciVendor(uint id) => id switch { 0x10DE => GpuBrand.Nvidia, 0x1002 or 0x1022 => GpuBrand.Amd, 0x8086 => GpuBrand.Intel, _ => GpuBrand.Other };

        // The adapter list alone: works before the renderer exists (the settings page shows it).
        public static GpuInfo DetectAdapters()
        {
            var info = new GpuInfo();
            try { if (OperatingSystem.IsWindows()) EnumerateDxgi(info.Adapters); }
            catch (Exception ex) { Program.LogError("upscaler", "graphics adapter list unavailable: " + ex.Message); }
            return info;
        }

        // Adds the OpenGL facts. GlApi.Load must have run with the renderer's context current.
        public static GpuInfo Detect()
        {
            var info = DetectAdapters();
            info.Renderer = GlApi.GetString(GlApi.Renderer);
            info.Vendor = GlApi.GetString(GlApi.Vendor);
            info.Version = GlApi.GetString(GlApi.Version);
            info.GlMajor = GlApi.VersionMajor;
            info.GlMinor = GlApi.VersionMinor;
            info.HasOpenGl = true;
            info.Brand = BrandOf(info.Vendor + " " + info.Renderer);
            var r = info.Renderer.ToLowerInvariant();
            info.Software = r.Contains("gdi generic") || r.Contains("llvmpipe") || r.Contains("software") || r.Contains("microsoft basic");
            return info;
        }

        public string Describe()
        {
            var sb = new StringBuilder();
            if (HasOpenGl) sb.Append(Renderer).Append(" (").Append(Brand).Append(", OpenGL ").Append(GlMajor).Append('.').Append(GlMinor).Append(')');
            else sb.Append("OpenGL not started yet");
            var active = Active;
            if (active is not null) sb.Append(", ").Append(active.DedicatedMegabytes).Append(" MB video memory");
            return sb.ToString();
        }

        // ---- DXGI (Windows): IDXGIFactory1::EnumAdapters1 and IDXGIAdapter1::GetDesc1 through the COM tables ----
        [DllImport("dxgi.dll")]
        static extern int CreateDXGIFactory1(ref Guid riid, out nint factory);

        [StructLayout(LayoutKind.Sequential)]
        unsafe struct DxgiAdapterDesc1
        {
            public fixed char Description[128];
            public uint VendorId, DeviceId, SubSysId, Revision;
            public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public long Luid;
            public uint Flags;
        }

        static unsafe void EnumerateDxgi(List<Adapter> into)
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");   // IDXGIFactory1
            if (CreateDXGIFactory1(ref iid, out nint factory) < 0 || factory == 0) return;
            try
            {
                var factoryTable = *(nint**)factory;
                var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)factoryTable[12];
                for (uint i = 0; i < 16; i++)
                {
                    nint adapter;
                    if (enumAdapters1(factory, i, &adapter) < 0) break;   // DXGI_ERROR_NOT_FOUND ends the list
                    try
                    {
                        var table = *(nint**)adapter;
                        var getDesc1 = (delegate* unmanaged[Stdcall]<nint, DxgiAdapterDesc1*, int>)table[10];
                        DxgiAdapterDesc1 desc;
                        if (getDesc1(adapter, &desc) < 0) continue;
                        if ((desc.Flags & 2) != 0) continue;   // DXGI_ADAPTER_FLAG_SOFTWARE
                        var name = new string(desc.Description).TrimEnd('\0');
                        var entry = new Adapter(name, BrandOfPciVendor(desc.VendorId), (long)(desc.DedicatedVideoMemory / (1024 * 1024)), (int)i);
                        if (!into.Any(a => a.Name == entry.Name && a.DedicatedMegabytes == entry.DedicatedMegabytes)) into.Add(entry);   // some drivers list one card several times; the first index is kept
                    }
                    finally { ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)adapter)[2])(adapter); }
                }
            }
            finally { ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)factory)[2])(factory); }
        }
    }
}
