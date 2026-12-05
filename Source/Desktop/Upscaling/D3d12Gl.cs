using Microsoft.ML.OnnxRuntime;
using System;
using System.Runtime.InteropServices;

namespace NxRemotePlay.Client.Upscaling
{
    // Buffers that Direct3D 12 (DirectML) and OpenGL share, for the DirectML runner that keeps pictures on the card
    // (NeuralRunnerOnCardDml). Each buffer is a D3D12 committed resource exported as an NT handle and imported into OpenGL
    // (GL_EXT_memory_object_win32); ONNX Runtime wraps it as a DirectML allocation. Two shared D3D12 fences, imported as OpenGL
    // semaphores (GL_EXT_semaphore_win32), order the work: OpenGL signals "picture written", D3D12 signals "result written".
    // DirectML runs on a D3D12 device and queue made here (OrtDmlApi SessionOptionsAppendExecutionProvider_DML1), so the
    // resources and the network are on the same device. COM calls go through the interfaces' tables (slot numbers from d3d12.h).
    internal sealed unsafe class D3d12Gl : IDisposable
    {
        public nint Device, Queue, DmlDevice, FenceIn, FenceOut;
        public uint SemaphoreIn, SemaphoreOut;
        ulong fenceInValue, fenceOutValue;
        readonly nint eventHandle = CreateEventW(0, 0, 0, 0);

        static readonly Guid IidDevice = new("189819f1-1db6-4b57-be54-1821339b85f7"), IidQueue = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed"),
            IidResource = new("696442be-a72e-4059-bc79-5b5c98040fad"), IidFence = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76"),
            IidDml = new("6dbd6437-96fd-423f-a98c-ae5e7c2a573f"), IidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

        [DllImport("d3d12.dll")] static extern int D3D12CreateDevice(nint adapter, int minimumFeatureLevel, Guid* riid, nint* device);
        [DllImport("DirectML.dll")] static extern int DMLCreateDevice(nint d3d12Device, int flags, Guid* riid, nint* device);
        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(Guid* riid, nint* factory);
        [DllImport("kernel32.dll")] static extern nint CreateEventW(nint attributes, int manualReset, int initialState, nint name);
        [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(nint handle, uint milliseconds);
        [DllImport("kernel32.dll")] static extern int CloseHandle(nint handle);

        static nint Slot(nint obj, int index) => (*(nint**)obj)[index];
        static void Release(nint obj) { if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 2))(obj); }
        static void Check(int hr, string what) { if (hr < 0) throw new Exception($"{what} failed (0x{hr:X8})"); }

        // GL_EXT_memory_object / GL_EXT_semaphore (+ _win32)
        static delegate* unmanaged<int, uint*, void> glCreateMemoryObjectsEXT;
        static delegate* unmanaged<int, uint*, void> glDeleteMemoryObjectsEXT;
        static delegate* unmanaged<uint, uint, int*, void> glMemoryObjectParameterivEXT;
        static delegate* unmanaged<uint, ulong, uint, nint, void> glImportMemoryWin32HandleEXT;
        static delegate* unmanaged<uint, nint, uint, ulong, void> glBufferStorageMemEXT;
        static delegate* unmanaged<int, uint*, void> glGenSemaphoresEXT;
        static delegate* unmanaged<int, uint*, void> glDeleteSemaphoresEXT;
        static delegate* unmanaged<uint, uint, nint, void> glImportSemaphoreWin32HandleEXT;
        static delegate* unmanaged<uint, uint, ulong*, void> glSemaphoreParameterui64vEXT;
        static delegate* unmanaged<uint, uint, uint*, uint, uint*, uint*, void> glSignalSemaphoreEXT;
        static delegate* unmanaged<uint, uint, uint*, uint, uint*, uint*, void> glWaitSemaphoreEXT;
        const uint PixelPack = 0x88EB, DedicatedMemory = 0x9581, HandleD3D12Resource = 0x958A, HandleD3D12Fence = 0x9594, D3D12FenceValue = 0x9595;

        static void LoadGl()
        {
            if (glWaitSemaphoreEXT != null) return;
            if (!GlApi.HasExtension("GL_EXT_memory_object_win32") || !GlApi.HasExtension("GL_EXT_semaphore_win32"))
                throw new Exception("this OpenGL driver cannot share memory with Direct3D 12");
            static nint F(string name) => GlApi.Function(name) is var p && p != 0 ? p : throw new Exception("OpenGL has no " + name + " (sharing with Direct3D 12 is not supported by this driver)");
            glCreateMemoryObjectsEXT = (delegate* unmanaged<int, uint*, void>)F("glCreateMemoryObjectsEXT");
            glDeleteMemoryObjectsEXT = (delegate* unmanaged<int, uint*, void>)F("glDeleteMemoryObjectsEXT");
            glMemoryObjectParameterivEXT = (delegate* unmanaged<uint, uint, int*, void>)F("glMemoryObjectParameterivEXT");
            glImportMemoryWin32HandleEXT = (delegate* unmanaged<uint, ulong, uint, nint, void>)F("glImportMemoryWin32HandleEXT");
            glBufferStorageMemEXT = (delegate* unmanaged<uint, nint, uint, ulong, void>)F("glBufferStorageMemEXT");
            glGenSemaphoresEXT = (delegate* unmanaged<int, uint*, void>)F("glGenSemaphoresEXT");
            glDeleteSemaphoresEXT = (delegate* unmanaged<int, uint*, void>)F("glDeleteSemaphoresEXT");
            glImportSemaphoreWin32HandleEXT = (delegate* unmanaged<uint, uint, nint, void>)F("glImportSemaphoreWin32HandleEXT");
            glSemaphoreParameterui64vEXT = (delegate* unmanaged<uint, uint, ulong*, void>)F("glSemaphoreParameterui64vEXT");
            glSignalSemaphoreEXT = (delegate* unmanaged<uint, uint, uint*, uint, uint*, uint*, void>)F("glSignalSemaphoreEXT");
            glWaitSemaphoreEXT = (delegate* unmanaged<uint, uint, uint*, uint, uint*, uint*, void>)F("glWaitSemaphoreEXT");
        }

        // Draw thread, OpenGL context current. dxgiIndex: the adapter OpenGL draws on (GpuInfo).
        public D3d12Gl(int dxgiIndex)
        {
            try
            {
                if (!OperatingSystem.IsWindows()) throw new Exception("needs Windows");
                LoadGl();
                nint factory = 0, adapter = 0;
                Guid iid = IidFactory1;
                Check(CreateDXGIFactory1(&iid, &factory), "DXGI");
                try
                {
                    // the adapter OpenGL draws on, by its LUID (GL_DEVICE_LUID_EXT): sharing works only on the very same adapter, and
                    // on a laptop with two graphics chips the list position alone can name the other one
                    ulong glLuid = 0;
                    if (GlApi.Function("glGetUnsignedBytevEXT") is var getBytes && getBytes != 0)
                    {
                        byte* luid = stackalloc byte[8];
                        GlApi.ClearErrors();
                        ((delegate* unmanaged<uint, byte*, void>)getBytes)(0x9599, luid);
                        if (GlApi.GetError() == 0) glLuid = *(ulong*)luid;
                    }
                    for (uint i = 0; glLuid != 0 && adapter == 0; i++)
                    {
                        nint candidate;
                        if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12))(factory, i, &candidate) < 0) break;
                        byte* desc = stackalloc byte[512];
                        bool match = ((delegate* unmanaged[Stdcall]<nint, byte*, int>)Slot(candidate, 10))(candidate, desc) >= 0 && *(ulong*)(desc + 296) == glLuid;
                        if (match) adapter = candidate; else Release(candidate);
                    }
                    if (adapter == 0)
                        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12))(factory, (uint)dxgiIndex, &adapter), "the graphics adapter");
                }
                finally { Release(factory); }
                try
                {
                    nint device; iid = IidDevice;
                    Check(D3D12CreateDevice(adapter, 0xb000, &iid, &device), "the Direct3D 12 device");
                    Device = device;
                }
                finally { Release(adapter); }
                int* queueDesc = stackalloc int[4] { 0, 0, 0, 0 };   // direct queue, normal priority
                nint queue; iid = IidQueue;
                Check(((delegate* unmanaged[Stdcall]<nint, int*, Guid*, nint*, int>)Slot(Device, 8))(Device, queueDesc, &iid, &queue), "the Direct3D 12 queue");
                Queue = queue;
                nint dml; iid = IidDml;
                Check(DMLCreateDevice(Device, 0, &iid, &dml), "the DirectML device");
                DmlDevice = dml;
                (FenceIn, SemaphoreIn) = SharedFence();
                (FenceOut, SemaphoreOut) = SharedFence();
            }
            catch { Dispose(); throw; }
        }

        (nint Fence, uint Semaphore) SharedFence()
        {
            nint fence; Guid iid = IidFence;
            Check(((delegate* unmanaged[Stdcall]<nint, ulong, int, Guid*, nint*, int>)Slot(Device, 36))(Device, 0, 1 /*shared*/, &iid, &fence), "a shared fence");
            nint handle;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint, nint*, int>)Slot(Device, 31))(Device, fence, 0, 0x10000000, 0, &handle), "the fence handle");
            uint semaphore = 0;
            glGenSemaphoresEXT(1, &semaphore);
            glImportSemaphoreWin32HandleEXT(semaphore, HandleD3D12Fence, handle);
            CloseHandle(handle);
            if (GlApi.GetError() is var err && err != 0) throw new Exception($"OpenGL could not import the fence (0x{err:X})");
            return (fence, semaphore);
        }

        [StructLayout(LayoutKind.Sequential)] struct HeapProperties { public int Type, CpuPage, Pool; public uint CreationNode, VisibleNode; }
        [StructLayout(LayoutKind.Sequential)] struct ResourceDesc { public int Dimension; public ulong Alignment, Width; public uint Height; public ushort Depth, Mips; public int Format; public uint SampleCount, SampleQuality; public int Layout, Flags; }

        // A shared buffer of `bytes`: the D3D12 resource, the OpenGL buffer on the same memory, and its DirectML allocation.
        public (nint Resource, uint GlBuffer, uint Memory, nint Allocation) NewBuffer(long bytes)
        {
            // D3D12 places buffers in 64 KiB blocks and OpenGL must import the whole block: importing just the bytes used was
            // refused with GL_OUT_OF_MEMORY (0x505) on an NVIDIA RTX card
            bytes = (bytes + 0xFFFF) & ~0xFFFFL;
            var heap = new HeapProperties { Type = 1 /*default*/, CreationNode = 1, VisibleNode = 1 };
            var desc = new ResourceDesc { Dimension = 1 /*buffer*/, Width = (ulong)bytes, Height = 1, Depth = 1, Mips = 1, SampleCount = 1, Layout = 1 /*row major*/, Flags = 4 /*unordered access*/ };
            nint resource; Guid iid = IidResource;
            Check(((delegate* unmanaged[Stdcall]<nint, HeapProperties*, int, ResourceDesc*, int, nint, Guid*, nint*, int>)Slot(Device, 27))(Device, &heap, 1 /*shared*/, &desc, 8 /*unordered access*/, 0, &iid, &resource), "a shared buffer");
            uint memory = 0, buffer = 0;
            try
            {
                nint handle;
                Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint, nint*, int>)Slot(Device, 31))(Device, resource, 0, 0x10000000, 0, &handle), "the buffer handle");
                GlApi.ClearErrors();
                void Step(string what) { if (GlApi.GetError() is var e && e != 0) throw new Exception($"OpenGL could not {what} (0x{e:X})"); }
                glCreateMemoryObjectsEXT(1, &memory);
                int dedicated = 1;
                glMemoryObjectParameterivEXT(memory, DedicatedMemory, &dedicated);
                Step("make a memory object");
                glImportMemoryWin32HandleEXT(memory, (ulong)bytes, HandleD3D12Resource, handle);
                if (GlApi.GetError() is var refused && refused != 0)
                {
                    // the D3D12 resource handle type was refused (GL_OUT_OF_MEMORY on an NVIDIA RTX card): the same NT
                    // handle as an opaque Windows handle, on a fresh memory object
                    glDeleteMemoryObjectsEXT(1, &memory); memory = 0;
                    glCreateMemoryObjectsEXT(1, &memory);
                    glMemoryObjectParameterivEXT(memory, DedicatedMemory, &dedicated);
                    glImportMemoryWin32HandleEXT(memory, (ulong)bytes, 0x9587 /*GL_HANDLE_TYPE_OPAQUE_WIN32_EXT*/, handle);
                }
                CloseHandle(handle);
                Step("import the shared buffer");
                buffer = GlApi.NewEmptyBuffer();
                uint previous = (uint)GlApi.GetInt(0x88ED);
                GlApi.BindBuffer(PixelPack, buffer);
                glBufferStorageMemEXT(PixelPack, (nint)bytes, memory, 0);
                GlApi.BindBuffer(PixelPack, previous);
                Step("give the buffer the shared memory");
                nint allocation = DmlApi.CreateAllocation(resource);
                return (resource, buffer, memory, allocation);
            }
            catch
            {
                GlApi.DeleteBuffer(buffer);
                if (memory != 0) glDeleteMemoryObjectsEXT(1, &memory);
                Release(resource);
                throw;
            }
        }

        public void DeleteBuffer((nint Resource, uint GlBuffer, uint Memory, nint Allocation) b)
        {
            if (b.Allocation != 0) DmlApi.FreeAllocation(b.Allocation);
            GlApi.DeleteBuffer(b.GlBuffer);
            uint memory = b.Memory;
            if (memory != 0) glDeleteMemoryObjectsEXT(1, &memory);
            Release(b.Resource);
        }

        // Draw thread: after OpenGL has written `buffer`, mark it (returns the value the network waits for).
        public ulong SignalWritten(uint buffer)
        {
            ulong value = ++fenceInValue;
            uint sem = SemaphoreIn;
            glSemaphoreParameterui64vEXT(sem, D3D12FenceValue, &value);
            glSignalSemaphoreEXT(sem, 1, &buffer, 0, null, null);
            GlApi.Flush();
            return value;
        }

        // Network thread: wait (on the processor) until OpenGL's write `value` is done.
        public void WaitWritten(ulong value)
        {
            if (((delegate* unmanaged[Stdcall]<nint, ulong>)Slot(FenceIn, 8))(FenceIn) >= value) return;
            Check(((delegate* unmanaged[Stdcall]<nint, ulong, nint, int>)Slot(FenceIn, 9))(FenceIn, value, eventHandle), "waiting for the picture");
            WaitForSingleObject(eventHandle, 2000);
        }

        // Network thread, after the network's outputs are synchronized: mark the result written (returns the value).
        public ulong SignalResult()
        {
            ulong value = System.Threading.Interlocked.Increment(ref fenceOutValue);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)Slot(Queue, 14))(Queue, FenceOut, value), "the result signal");
            return value;
        }

        // Draw thread: OpenGL waits for the result `value` before reading `buffer`.
        public void WaitResult(uint buffer, ulong value)
        {
            uint sem = SemaphoreOut;
            glSemaphoreParameterui64vEXT(sem, D3D12FenceValue, &value);
            glWaitSemaphoreEXT(sem, 1, &buffer, 0, null, null);
        }

        public void Dispose()
        {
            uint s = SemaphoreIn; if (s != 0 && glDeleteSemaphoresEXT != null) glDeleteSemaphoresEXT(1, &s);
            s = SemaphoreOut; if (s != 0 && glDeleteSemaphoresEXT != null) glDeleteSemaphoresEXT(1, &s);
            SemaphoreIn = SemaphoreOut = 0;
            Release(FenceIn); Release(FenceOut); Release(DmlDevice); Release(Queue); Release(Device);
            FenceIn = FenceOut = DmlDevice = Queue = Device = 0;
            if (eventHandle != 0) CloseHandle(eventHandle);
        }
    }

    // OrtDmlApi (dml_provider_factory.h), reached through OrtApi::GetExecutionProviderApi: the C# package has no wrapper for a
    // DirectML device of our own or for DirectML allocations over our own D3D12 resources.
    internal static unsafe class DmlApi
    {
        [DllImport("onnxruntime")] static extern nint OrtGetApiBase();
        static nint ortApi, dmlApi;

        // OrtApi table positions from onnxruntime_c_api.h 1.24 (counted: GetErrorMessage 2, ReleaseStatus 93,
        // GetExecutionProviderApi 195). Used only with ONNX Runtime 1.24.x: another version could order the table differently, and
        // then the copying runner is used instead (a wrong position would call the wrong function).
        static int Index(string name, int header) => header;

        static void Init()
        {
            if (dmlApi != 0) return;
            nint apiBase = OrtGetApiBase();
            string version = Marshal.PtrToStringUTF8(((delegate* unmanaged<nint>)((nint*)apiBase)[1])()) ?? "";
            if (!version.StartsWith("1.24.")) throw new Exception("DirectML on the card is set up for ONNX Runtime 1.24, this is " + version);
            nint api = ((delegate* unmanaged<uint, nint>)(*(nint*)apiBase))(OrtApiVersion);
            if (api == 0) throw new Exception("ONNX Runtime API version " + OrtApiVersion + " not available");
            ortApi = api;
            nint provider = 0;
            byte* dml = stackalloc byte[4] { (byte)'D', (byte)'M', (byte)'L', 0 };
            Status(((delegate* unmanaged<byte*, uint, nint*, nint>)Fn(Index("GetExecutionProviderApi", 195)))(dml, OrtApiVersion, &provider));
            dmlApi = provider != 0 ? provider : throw new Exception("ONNX Runtime has no DirectML API");
        }
        const uint OrtApiVersion = 24;
        static nint Fn(int index) => ((nint*)ortApi)[index];
        static nint DmlFn(int index) => ((nint*)dmlApi)[index];

        static void Status(nint status)
        {
            if (status == 0) return;
            string message = Marshal.PtrToStringUTF8(((delegate* unmanaged<nint, nint>)Fn(Index("GetErrorMessage", 2)))(status)) ?? "unknown error";
            ((delegate* unmanaged<nint, void>)Fn(Index("ReleaseStatus", 93)))(status);
            throw new Exception(message);
        }

        public static void AppendProvider(SessionOptions options, nint dmlDevice, nint queue)
        {
            Init();
            Status(((delegate* unmanaged<nint, nint, nint, nint>)DmlFn(1))(options.DangerousGetHandle(), dmlDevice, queue));
        }

        public static nint CreateAllocation(nint resource)
        {
            Init();
            nint allocation = 0;
            Status(((delegate* unmanaged<nint, nint*, nint>)DmlFn(2))(resource, &allocation));
            return allocation;
        }

        public static void FreeAllocation(nint allocation)
        {
            try { Status(((delegate* unmanaged<nint, nint>)DmlFn(3))(allocation)); } catch (Exception) { }
        }
    }
}
