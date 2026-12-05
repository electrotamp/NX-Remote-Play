using System;
using System.Runtime.InteropServices;

namespace NxRemotePlay.Client.Upscaling
{
    // OpenGL buffers shared with CUDA, so TensorRT for RTX can read and write the pictures where they already are (NeuralRunnerOnCard).
    // Uses the CUDA runtime that comes with NVIDIA's TensorRT for RTX package (cudart64_12.dll, found through the PATH entry that
    // NeuralEngines adds). Every call happens on the draw thread with the OpenGL context current.
    internal static unsafe class CudaGl
    {
        const string Cudart = "cudart64_12.dll";
        public const uint ReadOnly = 1, WriteDiscard = 2;   // cudaGraphicsRegisterFlags, as CUDA sees the buffer

        [DllImport(Cudart)] static extern int cudaGLGetDevices(uint* count, int* devices, uint size, int list);
        [DllImport(Cudart)] static extern int cudaSetDevice(int device);
        [DllImport(Cudart)] static extern int cudaGraphicsGLRegisterBuffer(nint* resource, uint buffer, uint flags);
        [DllImport(Cudart)] static extern int cudaGraphicsUnregisterResource(nint resource);
        [DllImport(Cudart)] static extern int cudaGraphicsMapResources(int count, nint* resources, nint stream);
        [DllImport(Cudart)] static extern int cudaGraphicsUnmapResources(int count, nint* resources, nint stream);
        [DllImport(Cudart)] static extern int cudaGraphicsResourceGetMappedPointer(nint* pointer, nuint* size, nint resource);
        [DllImport(Cudart)] static extern int cudaStreamSynchronize(nint stream);
        [DllImport(Cudart)] static extern nint cudaGetErrorString(int error);
        [DllImport(Cudart)] static extern int cudaStreamCreateWithFlags(nint* stream, uint flags);

        // Maps and unmaps go on a stream of their own that does not wait for other work: the default stream would wait for the network
        // running on the other worker, so the two pictures in flight could not overlap.
        static nint stream;

        static void Check(int error, string what)
        {
            if (error != 0) throw new Exception($"CUDA {what}: {Marshal.PtrToStringAnsi(cudaGetErrorString(error))} ({error})");
        }

        // The CUDA device that draws the current OpenGL context (made current for CUDA on this thread); -1 when none does.
        public static int DeviceOfContext()
        {
            uint count = 0;
            int* devices = stackalloc int[4];
            if (cudaGLGetDevices(&count, devices, 4, 1) != 0 || count == 0) return -1;
            Check(cudaSetDevice(devices[0]), "set device");
            if (stream == 0) { nint s; Check(cudaStreamCreateWithFlags(&s, 1), "create stream"); stream = s; }   // cudaStreamNonBlocking
            return devices[0];
        }

        public static nint Register(uint buffer, uint flags)
        {
            nint resource;
            Check(cudaGraphicsGLRegisterBuffer(&resource, buffer, flags), "register buffer");
            return resource;
        }

        public static void Unregister(nint resource) { if (resource != 0) cudaGraphicsUnregisterResource(resource); }

        // Hands the buffer to CUDA (waits for OpenGL's work on it) and returns its address on the card.
        public static nint Map(nint resource)
        {
            Check(cudaGraphicsMapResources(1, &resource, stream), "map");
            Check(cudaStreamSynchronize(stream), "synchronize");
            nint pointer; nuint size;
            Check(cudaGraphicsResourceGetMappedPointer(&pointer, &size, resource), "mapped pointer");
            return pointer;
        }

        // Gives the buffer back to OpenGL; OpenGL work issued afterwards sees what CUDA wrote.
        public static void Unmap(nint resource) => Check(cudaGraphicsUnmapResources(1, &resource, stream), "unmap");
    }
}
