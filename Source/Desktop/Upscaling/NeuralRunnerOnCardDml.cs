using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace NxRemotePlay.Client.Upscaling
{
    // A network runner that keeps the pictures on the card: NVIDIA TensorRT for RTX (NeuralRunnerOnCard, CUDA sharing) or DirectML
    // on any Direct3D 12 card (NeuralRunnerOnCardDml, D3D12 sharing). The draw thread calls Submit / TakeResult.
    internal interface ICardRunner : IDisposable
    {
        int InWidth { get; }
        int InHeight { get; }
        int OutWidth { get; }
        int OutHeight { get; }
        NeuralEngine Engine { get; }
        string? Failure { get; }
        bool SessionReady { get; }
        bool Running { get; }
        double InferenceMilliseconds { get; }
        double BusyPercent { get; }
        int InFlight { get; }
        long SubmittedSequence { get; }
        long TakenSequence { get; }
        bool Submit(params GlApi.Target[] planar);
        bool TakeResult(GlApi.Target planar);
    }

    // NeuralRunner's job with DirectML, without main memory: the packed picture goes into a buffer that Direct3D 12
    // and OpenGL share (D3d12Gl), DirectML reads it there on its own D3D12 device and writes the result into another shared buffer.
    // One picture with the network at a time (DirectML ran no faster with two). Same shapes and arrival-order results as
    // NeuralRunnerOnCard.
    internal sealed class NeuralRunnerOnCardDml : ICardRunner
    {
        public int InWidth { get; }
        public int InHeight { get; }
        public int OutWidth { get; }
        public int OutHeight { get; }
        const int Inputs = 2, Outputs = 3;
        enum State { Free, Waiting, Busy, Finished }
        readonly (nint Resource, uint GlBuffer, uint Memory, nint Allocation)[] inBuf = new (nint, uint, uint, nint)[Inputs], outBuf = new (nint, uint, uint, nint)[Outputs];
        readonly OrtValue?[] inValue = new OrtValue?[Inputs], outValue = new OrtValue?[Outputs];
        readonly State[] inState = new State[Inputs], outState = new State[Outputs];
        readonly long[] inSequence = new long[Inputs], outSequence = new long[Outputs];
        readonly ulong[] inFence = new ulong[Inputs], outFence = new ulong[Outputs];
        readonly object gate = new();
        readonly Thread thread;
        readonly byte[] modelBytes;
        readonly D3d12Gl shared;
        readonly ManualResetEventSlim ready = new(false);
        readonly Stopwatch busyClock = Stopwatch.StartNew();
        InferenceSession? session;
        volatile bool stop, sessionReady;
        volatile string? failure;
        long submitted, taken, busyTicks;
        double inferenceMilliseconds, busyPercent;

        // Draw thread, OpenGL context current. Throws when OpenGL and Direct3D 12 cannot share buffers here.
        public NeuralRunnerOnCardDml(byte[] modelBytes, int adapterIndex, int width, int height, bool bytes, int channels = 3, int scale = 2, int outChannels = 3, bool? bytesOut = null)
        {
            this.modelBytes = modelBytes;
            InWidth = width; InHeight = height; OutWidth = scale * width; OutHeight = scale * height;
            bool outIsBytes = bytesOut ?? bytes;
            var memory = new OrtMemoryInfo("DML", OrtAllocatorType.DeviceAllocator, 0, OrtMemType.Default);
            long[] inShape = { 1, channels, InHeight, InWidth }, outShape = { 1, outChannels, OutHeight, OutWidth };
            long inBytes = (long)channels * InWidth * InHeight * (bytes ? 1 : 2), outBytes = (long)outChannels * OutWidth * OutHeight * (outIsBytes ? 1 : 2);
            shared = new D3d12Gl(adapterIndex);
            try
            {
                for (int i = 0; i < Inputs; i++)
                {
                    inBuf[i] = shared.NewBuffer(inBytes);
                    inValue[i] = OrtValue.CreateTensorValueWithData(memory, bytes ? TensorElementType.UInt8 : TensorElementType.Float16, inShape, inBuf[i].Allocation, inBytes);
                }
                for (int i = 0; i < Outputs; i++)
                {
                    outBuf[i] = shared.NewBuffer(outBytes);
                    outValue[i] = OrtValue.CreateTensorValueWithData(memory, outIsBytes ? TensorElementType.UInt8 : TensorElementType.Float16, outShape, outBuf[i].Allocation, outBytes);
                }
            }
            catch { ReleaseBuffers(); shared.Dispose(); throw; }
            thread = new Thread(Work) { IsBackground = true, Name = "neural upscaler on card (DirectML)" };
            thread.Start();
        }

        public NeuralEngine Engine => NeuralEngine.DirectML;
        public string? Failure => failure;
        public bool SessionReady => sessionReady;
        public bool Running => failure is null && sessionReady;
        public double InferenceMilliseconds => Volatile.Read(ref inferenceMilliseconds);
        public double BusyPercent => Volatile.Read(ref busyPercent);
        public int InFlight => 1;
        public long SubmittedSequence { get { lock (gate) return submitted; } }
        public long TakenSequence { get { lock (gate) return taken; } }

        // Draw thread: the packed picture(s) become the next one for the network, replacing one still waiting.
        public bool Submit(params GlApi.Target[] planar)
        {
            int slot;
            lock (gate)
            {
                slot = Array.IndexOf(inState, State.Free);
                if (slot < 0) slot = Array.IndexOf(inState, State.Waiting);
                if (slot < 0) return false;
                inState[slot] = State.Busy;   // OpenGL's while it is written
            }
            long offset = 0;
            foreach (var part in planar) { GlApi.DownloadToBuffer(part, inBuf[slot].GlBuffer, offset); offset += GlApi.Bytes(part); }
            ulong fence = shared.SignalWritten(inBuf[slot].GlBuffer);
            lock (gate)
            {
                for (int i = 0; i < Inputs; i++)
                    if (i != slot && inState[i] == State.Waiting) inState[i] = State.Free;   // an older picture nobody took
                inFence[slot] = fence;
                inSequence[slot] = ++submitted;
                inState[slot] = State.Waiting;
                Monitor.PulseAll(gate);
            }
            return true;
        }

        // Draw thread: the next result in arrival order into `planar`; false when there is none yet.
        public bool TakeResult(GlApi.Target planar)
        {
            int slot = -1;
            lock (gate)
            {
                for (int i = 0; i < Outputs; i++)
                    if (outState[i] == State.Finished && (slot < 0 || outSequence[i] < outSequence[slot])) slot = i;
                if (slot < 0) return false;
                taken = outSequence[slot];
                outState[slot] = State.Busy;
            }
            shared.WaitResult(outBuf[slot].GlBuffer, outFence[slot]);
            GlApi.UploadFromBuffer(planar, outBuf[slot].GlBuffer);
            lock (gate) { outState[slot] = State.Free; Monitor.PulseAll(gate); }
            return true;
        }

        void Work()
        {
            try
            {
                using (var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, EnableMemoryPattern = false })
                {
                    options.AddFreeDimensionOverrideByName("height", InHeight);
                    options.AddFreeDimensionOverrideByName("width", InWidth);
                    if (OutHeight != InHeight) { options.AddFreeDimensionOverrideByName("height2", OutHeight); options.AddFreeDimensionOverrideByName("width2", OutWidth); }
                    DmlApi.AppendProvider(options, shared.DmlDevice, shared.Queue);
                    session = new InferenceSession(modelBytes, options);
                }
                sessionReady = true;
                string inName = session.InputNames[0], outName = session.OutputNames[0];
                // the interpolation model also takes the moment between its two pictures: always halfway (as NeuralRunner)
                string? momentName = session.InputNames.Count > 1 ? session.InputNames[1] : null;
                using var moment = OrtValue.CreateTensorValueFromMemory(new[] { 0.5f }, new long[] { 1, 1, 1, 1 });
                using var runOptions = new RunOptions();
                while (!stop)
                {
                    int input, output;
                    long sequence;
                    ulong fence;
                    lock (gate)
                    {
                        while (!stop && (Array.IndexOf(inState, State.Waiting) < 0 || Array.IndexOf(outState, State.Free) < 0)) Monitor.Wait(gate, 50);
                        if (stop) break;
                        input = Array.IndexOf(inState, State.Waiting); output = Array.IndexOf(outState, State.Free);
                        inState[input] = State.Busy; outState[output] = State.Busy;
                        sequence = inSequence[input]; fence = inFence[input];
                    }
                    var clock = Stopwatch.StartNew();
                    shared.WaitWritten(fence);
                    using (var binding = session.CreateIoBinding())
                    {
                        binding.BindInput(inName, inValue[input]!);
                        if (momentName is not null) binding.BindInput(momentName, moment);
                        binding.BindOutput(outName, outValue[output]!);
                        session.RunWithBinding(runOptions, binding);
                        binding.SynchronizeBoundOutputs();
                    }
                    ulong done = shared.SignalResult();
                    double ms = clock.Elapsed.TotalMilliseconds;
                    lock (gate)
                    {
                        inferenceMilliseconds = inferenceMilliseconds == 0 ? ms : inferenceMilliseconds * 0.8 + ms * 0.2;
                        busyTicks += clock.ElapsedTicks;
                        if (busyClock.Elapsed.TotalSeconds >= 1) { busyPercent = 100.0 * busyTicks / busyClock.ElapsedTicks; busyTicks = 0; busyClock.Restart(); }
                        inState[input] = State.Free;
                        outFence[output] = done; outSequence[output] = sequence;
                        outState[output] = sequence > taken ? State.Finished : State.Free;
                        // more finished results than can wait: the oldest is dropped
                        var finished = Enumerable.Range(0, Outputs).Where(i => outState[i] == State.Finished).OrderBy(i => outSequence[i]).ToArray();
                        for (int i = 0; i < finished.Length - 1; i++) outState[finished[i]] = State.Free;
                        Monitor.PulseAll(gate);
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                Program.LogError("upscaler", "DirectML network on the card could not run: " + ex);
            }
            finally { ready.Set(); }
        }

        void ReleaseBuffers()
        {
            for (int i = 0; i < Inputs; i++) { inValue[i]?.Dispose(); inValue[i] = null; if (inBuf[i].Resource != 0) shared.DeleteBuffer(inBuf[i]); inBuf[i] = default; }
            for (int i = 0; i < Outputs; i++) { outValue[i]?.Dispose(); outValue[i] = null; if (outBuf[i].Resource != 0) shared.DeleteBuffer(outBuf[i]); outBuf[i] = default; }
        }

        // Draw thread.
        public void Dispose()
        {
            stop = true;
            lock (gate) Monitor.PulseAll(gate);
            thread.Join(3000);
            if (thread.IsAlive) return;   // the network is stuck: leave its buffers alone rather than free them under it
            session?.Dispose(); session = null;
            ReleaseBuffers();
            shared.Dispose();
        }
    }
}
