using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace NxRemotePlay.Client.Upscaling
{
    // NeuralRunner's job with TensorRT for RTX, without main memory: the picture goes from the packing shader into an
    // OpenGL buffer that CUDA shares (CudaGl), TensorRT reads it there and writes its result into another shared buffer, and that
    // buffer becomes the result texture. The plain runner copies each picture to main memory and back (draw-thread copies 4-6 ms per
    // picture at 720p in, plus copies inside ONNX Runtime).
    // Buffers are handed between OpenGL and CUDA (mapped / unmapped) only on the draw thread, which owns the OpenGL context: Submit
    // and TakeResult (and Service, which both call) do it; the two worker threads only run the network on buffers already mapped.
    // Results are shown in the order their pictures arrived: with two in flight the later picture often finishes first, and dropping
    // the earlier one then threw away a quarter of the results in a self-test, so a finished result waits while an earlier
    // picture is still running. Models take 1xCxHxW and return 1xOx(sH)x(sW), as bytes or as FP16 (as NeuralRunner): the upscalers 3 planes in,
    // 3 out at twice the size; frame interpolation two pictures (6 planes) in and their motion (5 FP16 planes) out at the same size.
    internal sealed class NeuralRunnerOnCard : ICardRunner
    {
        public int InWidth { get; }
        public int InHeight { get; }
        public int OutWidth { get; }
        public int OutHeight { get; }
        const int Workers = 2, Inputs = Workers + 1, Outputs = Workers + 2;   // outputs: one per worker, plus up to two finished ones
        enum In { Free, Waiting, Busy, Done }              // Free: OpenGL's; Waiting/Busy/Done: mapped for CUDA
        enum Out { Unmapped, Ready, Busy, Finished }       // Unmapped: OpenGL's; the rest mapped for CUDA
        readonly uint[] inBuffer = new uint[Inputs], outBuffer = new uint[Outputs];
        readonly nint[] inResource = new nint[Inputs], outResource = new nint[Outputs];
        readonly OrtValue?[] inValue = new OrtValue?[Inputs], outValue = new OrtValue?[Outputs];
        readonly In[] inState = new In[Inputs];
        readonly Out[] outState = new Out[Outputs];
        readonly long[] inSequence = new long[Inputs], outSequence = new long[Outputs];
        readonly object gate = new();
        readonly Thread[] threads = new Thread[Workers];
        readonly byte[] modelBytes;
        readonly OrtMemoryInfo memory;
        readonly long[] inShape, outShape;
        readonly long inBytes, outBytes;
        readonly TensorElementType element, outElement;
        readonly ManualResetEventSlim ready = new(false);
        readonly Stopwatch busyClock = Stopwatch.StartNew();
        InferenceSession? session;
        volatile bool stop, sessionReady;
        volatile string? failure;
        long submitted, taken, busyTicks;
        double inferenceMilliseconds, busyPercent;

        // Draw thread, OpenGL context current. Throws when CUDA cannot share this context's buffers.
        public NeuralRunnerOnCard(byte[] modelBytes, int width, int height, bool bytes, int channels = 3, int scale = 2, int outChannels = 3, bool? bytesOut = null)
        {
            this.modelBytes = modelBytes;
            memory = NeuralEngines.TensorRtMemory() ?? throw new Exception("TensorRT for RTX is not available");
            InWidth = width; InHeight = height; OutWidth = scale * width; OutHeight = scale * height;
            inShape = new long[] { 1, channels, InHeight, InWidth }; outShape = new long[] { 1, outChannels, OutHeight, OutWidth };
            bool outIsBytes = bytesOut ?? bytes;
            element = bytes ? TensorElementType.UInt8 : TensorElementType.Float16;
            outElement = outIsBytes ? TensorElementType.UInt8 : TensorElementType.Float16;
            inBytes = (long)channels * InWidth * InHeight * (bytes ? 1 : 2); outBytes = (long)outChannels * OutWidth * OutHeight * (outIsBytes ? 1 : 2);
            if (CudaGl.DeviceOfContext() < 0) throw new Exception("the OpenGL context is not on a CUDA device");
            try
            {
                for (int i = 0; i < Inputs; i++) { inBuffer[i] = GlApi.NewPixelBuffer(inBytes); inResource[i] = CudaGl.Register(inBuffer[i], CudaGl.ReadOnly); }
                for (int i = 0; i < Outputs; i++) { outBuffer[i] = GlApi.NewPixelBuffer(outBytes); outResource[i] = CudaGl.Register(outBuffer[i], CudaGl.WriteDiscard); }
            }
            catch { ReleaseBuffers(); throw; }
            for (int i = 0; i < Workers; i++)
            {
                int worker = i;
                threads[i] = new Thread(() => Work(worker)) { IsBackground = true, Name = "neural upscaler on card " + (i + 1) };
                threads[i].Start();
            }
        }

        public NeuralEngine Engine => NeuralEngine.TensorRtRtx;
        public string? Failure => failure;
        public bool SessionReady => sessionReady;
        public bool Running => failure is null && sessionReady;
        public double InferenceMilliseconds => Volatile.Read(ref inferenceMilliseconds);
        public double BusyPercent => Volatile.Read(ref busyPercent);
        public int InFlight => Workers;

        // Draw thread: unmaps the inputs the network is done with and maps free result buffers for it.
        void Service()
        {
            for (int i = 0; i < Inputs; i++)
            {
                bool release;
                lock (gate) release = inState[i] == In.Done;
                if (!release) continue;
                CudaGl.Unmap(inResource[i]);
                inValue[i]?.Dispose(); inValue[i] = null;
                lock (gate) inState[i] = In.Free;
            }
            for (int i = 0; i < Outputs; i++)
            {
                bool prepare;
                lock (gate) prepare = outState[i] == Out.Unmapped;
                if (!prepare) continue;
                nint pointer = CudaGl.Map(outResource[i]);
                outValue[i] = OrtValue.CreateTensorValueWithData(memory, outElement, outShape, pointer, outBytes);
                lock (gate) { outState[i] = Out.Ready; Monitor.PulseAll(gate); }
            }
        }

        // Draw thread: the packed picture (planar RGB, InWidth x 3*InHeight) becomes the next one for the network; it replaces a
        // picture still waiting. Several targets fill the input one after another (frame interpolation: the earlier picture, then
        // the later one). Returns false when no buffer was free (every one with the network).
        public bool Submit(params GlApi.Target[] planar)
        {
            Service();
            int slot;
            lock (gate)
            {
                slot = Array.IndexOf(inState, In.Free);
                if (slot < 0) slot = Array.IndexOf(inState, In.Waiting);
                if (slot < 0) return false;
                if (inState[slot] == In.Waiting) inState[slot] = In.Done;   // replaced: given back to OpenGL below before it is written again
            }
            if (inValue[slot] is not null)
            {
                CudaGl.Unmap(inResource[slot]);
                inValue[slot]!.Dispose(); inValue[slot] = null;
            }
            long offset = 0;
            foreach (var part in planar) { GlApi.DownloadToBuffer(part, inBuffer[slot], offset); offset += GlApi.Bytes(part); }
            nint pointer = CudaGl.Map(inResource[slot]);
            inValue[slot] = OrtValue.CreateTensorValueWithData(memory, element, inShape, pointer, inBytes);
            lock (gate)
            {
                for (int i = 0; i < Inputs; i++)
                    if (i != slot && inState[i] == In.Waiting) inState[i] = In.Done;   // an older picture nobody took
                inSequence[slot] = ++submitted;
                inState[slot] = In.Waiting;
                Monitor.PulseAll(gate);
                return true;
            }
        }

        // the number Submit gave the newest picture, and the number of the result TakeResult returned last
        public long SubmittedSequence { get { lock (gate) return submitted; } }
        public long TakenSequence { get { lock (gate) return taken; } }

        // Draw thread: the next result in arrival order into `planar` (OutWidth x 3*OutHeight); false when there is none yet.
        public bool TakeResult(GlApi.Target planar)
        {
            Service();
            int slot = -1;
            lock (gate)
            {
                long running = long.MaxValue;   // the earliest picture still with the network
                for (int i = 0; i < Inputs; i++) if (inState[i] == In.Busy) running = Math.Min(running, inSequence[i]);
                for (int i = 0; i < Outputs; i++)
                    if (outState[i] == Out.Finished && (slot < 0 || outSequence[i] < outSequence[slot])) slot = i;
                if (slot < 0 || outSequence[slot] > running) return false;   // nothing finished, or an earlier picture is about to be
                taken = outSequence[slot];
                outState[slot] = Out.Busy;   // neither Ready nor Finished while it goes back to OpenGL
            }
            CudaGl.Unmap(outResource[slot]);
            outValue[slot]?.Dispose(); outValue[slot] = null;
            GlApi.UploadFromBuffer(planar, outBuffer[slot]);
            lock (gate) outState[slot] = Out.Unmapped;   // mapped again by the next Service, after OpenGL has read it
            return true;
        }

        void Work(int worker)
        {
            try
            {
                if (worker == 0) Open();
                ready.Wait();
                if (failure is not null || session is not { } s) return;
                string inName = s.InputNames[0], outName = s.OutputNames[0];
                // the interpolation model also takes the moment between its two pictures: always halfway (as NeuralRunner)
                string? momentName = s.InputNames.Count > 1 ? s.InputNames[1] : null;
                using var moment = OrtValue.CreateTensorValueFromMemory(new[] { 0.5f }, new long[] { 1, 1, 1, 1 });
                using var runOptions = new RunOptions();
                while (!stop)
                {
                    int input, output;
                    long sequence;
                    lock (gate)
                    {
                        while (!stop && (Array.IndexOf(inState, In.Waiting) < 0 || Array.IndexOf(outState, Out.Ready) < 0)) Monitor.Wait(gate, 50);
                        if (stop) break;
                        input = Array.IndexOf(inState, In.Waiting); output = Array.IndexOf(outState, Out.Ready);
                        inState[input] = In.Busy; outState[output] = Out.Busy;
                        sequence = inSequence[input];
                    }
                    var clock = Stopwatch.StartNew();
                    using (var binding = s.CreateIoBinding())
                    {
                        binding.BindInput(inName, inValue[input]!);
                        if (momentName is not null) binding.BindInput(momentName, moment);
                        binding.BindOutput(outName, outValue[output]!);
                        s.RunWithBinding(runOptions, binding);
                        binding.SynchronizeBoundOutputs();
                    }
                    double ms = clock.Elapsed.TotalMilliseconds;
                    lock (gate)
                    {
                        inferenceMilliseconds = inferenceMilliseconds == 0 ? ms : inferenceMilliseconds * 0.8 + ms * 0.2;
                        busyTicks += clock.ElapsedTicks;
                        if (busyClock.Elapsed.TotalSeconds >= 1) { busyPercent = 100.0 * busyTicks / busyClock.ElapsedTicks; busyTicks = 0; busyClock.Restart(); }
                        inState[input] = In.Done;
                        if (sequence > taken) { outSequence[output] = sequence; outState[output] = Out.Finished; }
                        else outState[output] = Out.Ready;   // a later result is already on screen
                        // more finished results than can be waiting: the oldest goes back to work
                        var finished = Enumerable.Range(0, Outputs).Where(i => outState[i] == Out.Finished).OrderBy(i => outSequence[i]).ToArray();
                        for (int i = 0; i < finished.Length - Workers; i++) outState[finished[i]] = Out.Ready;
                        Monitor.PulseAll(gate);
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                Program.LogError("upscaler", "neural network on the card could not run: " + ex);
                ready.Set();
            }
        }

        void Open()
        {
            try
            {
                using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
                options.AddFreeDimensionOverrideByName("height", InHeight);
                options.AddFreeDimensionOverrideByName("width", InWidth);
                if (OutHeight != InHeight) { options.AddFreeDimensionOverrideByName("height2", OutHeight); options.AddFreeDimensionOverrideByName("width2", OutWidth); }
                NeuralEngines.AppendTensorRt(options);
                session = new InferenceSession(modelBytes, options);
                // TensorRT builds the network on its first run, which took seconds: one run here on its own buffers, so "ready" means
                // ready (frame interpolation switched to a new motion size on ready and measured 197 ms per pair)
                using (var allocator = new OrtAllocator(session, memory))
                using (var warmIn = OrtValue.CreateAllocatedTensorValue(allocator, element, inShape))
                using (var warmOut = OrtValue.CreateAllocatedTensorValue(allocator, outElement, outShape))
                using (var moment = OrtValue.CreateTensorValueFromMemory(new[] { 0.5f }, new long[] { 1, 1, 1, 1 }))
                using (var binding = session.CreateIoBinding())
                using (var runOptions = new RunOptions())
                {
                    binding.BindInput(session.InputNames[0], warmIn);
                    if (session.InputNames.Count > 1) binding.BindInput(session.InputNames[1], moment);
                    binding.BindOutput(session.OutputNames[0], warmOut);
                    session.RunWithBinding(runOptions, binding);
                    binding.SynchronizeBoundOutputs();
                }
                sessionReady = true;
            }
            finally { ready.Set(); }
        }

        void ReleaseBuffers()
        {
            for (int i = 0; i < Inputs; i++)
            {
                try { if (inValue[i] is not null) CudaGl.Unmap(inResource[i]); } catch (Exception) { }
                inValue[i]?.Dispose(); inValue[i] = null;
                CudaGl.Unregister(inResource[i]); inResource[i] = 0;
                GlApi.DeleteBuffer(inBuffer[i]); inBuffer[i] = 0;
            }
            for (int i = 0; i < Outputs; i++)
            {
                try { if (outValue[i] is not null) CudaGl.Unmap(outResource[i]); } catch (Exception) { }
                outValue[i]?.Dispose(); outValue[i] = null;
                CudaGl.Unregister(outResource[i]); outResource[i] = 0;
                GlApi.DeleteBuffer(outBuffer[i]); outBuffer[i] = 0;
            }
        }

        // Draw thread.
        public void Dispose()
        {
            stop = true;
            lock (gate) Monitor.PulseAll(gate);
            ready.Set();
            foreach (var t in threads) t?.Join(2000);
            if (threads.All(t => t is null || !t.IsAlive))
            {
                ReleaseBuffers();
                session?.Dispose();
            }
        }
    }
}
