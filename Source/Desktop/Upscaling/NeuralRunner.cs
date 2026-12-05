using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace NxRemotePlay.Client.Upscaling
{
    // Runs one ONNX network on the graphics card (ONNX Runtime with DirectML or TensorRT for RTX, NeuralEngines) beside the interface, so a slow network never
    // stops it. The draw thread leaves its newest picture in a waiting place and takes the newest finished result. Two worker
    // threads share the session, each with its own buffers, so one picture's copies and waits overlap the other's work on the
    // card (one picture at a time cost 7-10 ms per picture against the network alone). A picture replaced while it
    // waits is simply not enlarged, and a result that finishes after a newer one is dropped.
    // The upscalers take a 1x3xHxW picture of any size (planar RGB) and return the 2x picture, either as FP16 (0..1) or as bytes (0..255);
    // frame interpolation takes two pictures as bytes and returns their motion as FP16 (FrameInterpolator).
    // One runner serves one picture size; a stream that changes size gets a new runner.
    internal sealed unsafe class NeuralRunner : IDisposable
    {
        // up to 1920x1080 in, so 3840x2160 (4K) out
        public const int MaxInWidth = 1920, MaxInHeight = 1080;
        public readonly int InWidth, InHeight, OutWidth, OutHeight;

        readonly byte[] modelBytes;
        readonly int adapterIndex;
        readonly bool bytes;
        public readonly NeuralEngine Engine;   // DirectML or TensorRtRtx (resolved, never Auto)
        const int Workers = 2, Buffers = Workers + 1;   // inputs: one per worker plus the one being filled; outputs: one per worker plus the finished one
        enum Slot { Free, Waiting, Busy, Finished }
        readonly Float16[][]? halfInput, halfOutput;
        readonly byte[][]? byteInput, byteOutput;
        readonly Slot[] inputState = new Slot[Buffers], outputState = new Slot[Buffers];
        readonly long[] inputSequence = new long[Buffers];
        readonly object gate = new();
        readonly Thread?[] threads = new Thread?[Workers];
        volatile bool stop;
        int fillingInput = -1, finishedOutput = -1;
        long submitted, finishedSequence;
        bool haveFinished;
        volatile string? failure;
        volatile bool sessionReady;
        double inferenceMilliseconds;
        double onCardMilliseconds = -1, downloadMilliseconds = -1;
        InferenceSession? session;
        OrtValue[]? inputValues, outputValues;
        readonly ManualResetEventSlim ready = new(false);
        readonly Stopwatch busyClock = Stopwatch.StartNew();
        long busyTicks;
        double busyPercent;

        readonly int channels;   // planes in: 3 (one picture) or 6 (two pictures, for frame interpolation)
        readonly int outChannels;   // planes out: 3 (a picture) or 5 (frame interpolation's motion and weight)
        readonly bool outBytes;   // the result as bytes rather than FP16

        // scale: 2 for the upscalers, 1 for frame interpolation (two pictures in, their motion out)
        public NeuralRunner(byte[] modelBytes, int adapterIndex, bool bytes, int width, int height, NeuralEngine engine, int channels = 3, int scale = 2, int outChannels = 3, bool? outBytes = null)
        {
            Engine = engine;
            this.channels = channels;
            this.outChannels = outChannels;
            this.outBytes = outBytes ?? bytes;
            InWidth = width; InHeight = height; OutWidth = scale * width; OutHeight = scale * height;
            this.modelBytes = modelBytes;
            this.adapterIndex = adapterIndex;
            this.bytes = bytes;
            if (bytes) byteInput = Allocate<byte>(channels * InWidth * InHeight);
            else halfInput = Allocate<Float16>(channels * InWidth * InHeight);
            if (this.outBytes) byteOutput = Allocate<byte>(outChannels * OutWidth * OutHeight);
            else halfOutput = Allocate<Float16>(outChannels * OutWidth * OutHeight);
            // DirectML stalled with two concurrent runs on one session (self-test: no result for a second); with a
            // session per worker it ran but gained nothing (clean self-test: Balanced 50 fps one in flight, 52 two,
            // twice the delay), so it keeps one picture at a time. TensorRT runs two (Balanced 41 -> 56 fps).
            for (int i = 0; i < (engine == NeuralEngine.TensorRtRtx ? Workers : 1); i++)
            {
                int worker = i;
                threads[i] = new Thread(() => Work(worker)) { IsBackground = true, Name = "neural upscaler " + (i + 1) };
                threads[i].Start();
            }
        }

        static T[][] Allocate<T>(int length)
        {
            var buffers = new T[Buffers][];
            for (int i = 0; i < Buffers; i++) buffers[i] = GC.AllocateArray<T>(length, pinned: true);
            return buffers;
        }

        // the share of the time the network was running, summed over the workers (up to 200% with two pictures in flight)
        public double BusyPercent => Volatile.Read(ref busyPercent);
        public int InFlight => threads.Count(t => t is not null);

        public string? Failure => failure;
        public bool SessionReady => sessionReady;
        public bool Running => failure is null && sessionReady;
        public double InferenceMilliseconds => Volatile.Read(ref inferenceMilliseconds);
        // measured once when the session starts (-1 when DirectML device tensors are not available): the network alone with its
        // input and output kept on the graphics card, and the extra cost of copying the result back to main memory
        public double OnCardMilliseconds => Volatile.Read(ref onCardMilliseconds);
        public double DownloadMilliseconds => Volatile.Read(ref downloadMilliseconds);

        // The draw thread writes its newest picture between BeginInput and EndInput.
        public void* BeginInput()
        {
            Monitor.Enter(gate);
            // a free buffer, or the one still waiting (its picture is replaced by this newer one); with one buffer per worker
            // plus one, one of the two always exists
            fillingInput = Array.IndexOf(inputState, Slot.Free);
            if (fillingInput < 0) fillingInput = Array.IndexOf(inputState, Slot.Waiting);
            return bytes ? Unsafe.AsPointer(ref byteInput![fillingInput][0]) : Unsafe.AsPointer(ref halfInput![fillingInput][0]);
        }

        // the number of the input just left (1, 2, ...); FinishedSequence tells which input the newest result was made from
        public long EndInput()
        {
            for (int i = 0; i < Buffers; i++)
                if (i != fillingInput && inputState[i] == Slot.Waiting) inputState[i] = Slot.Free;   // an older picture nobody took
            long sequence = inputSequence[fillingInput] = ++submitted;
            inputState[fillingInput] = Slot.Waiting;
            Monitor.PulseAll(gate);
            Monitor.Exit(gate);
            return sequence;
        }

        // valid between BeginResult (non-null) and EndResult
        public long FinishedSequence => finishedSequence;

        // The newest finished result, or null when there is none; EndResult follows a result that was returned.
        public void* BeginResult()
        {
            Monitor.Enter(gate);
            if (!haveFinished) { Monitor.Exit(gate); return null; }
            return outBytes ? Unsafe.AsPointer(ref byteOutput![finishedOutput][0]) : Unsafe.AsPointer(ref halfOutput![finishedOutput][0]);
        }

        public void EndResult()
        {
            haveFinished = false;
            outputState[finishedOutput] = Slot.Free;   // read: its buffer can take the next result
            finishedOutput = -1;
            Monitor.Exit(gate);
        }

        // Worker 0 makes the session (and its buffers' tensors); both workers then run pictures from the waiting place.
        void Work(int worker)
        {
            try
            {
                if (worker == 0) Open();
                ready.Wait();
                if (failure is not null || session is null) return;
                var s = session;
                bool withMoment = s.InputNames.Count > 1;   // the interpolation model also takes the moment between its two pictures: always halfway here
                var names = withMoment ? new[] { s.InputNames[0], s.InputNames[1] } : new[] { s.InputNames[0] };
                var outNames = new[] { s.OutputNames[0] };
                using var moment = OrtValue.CreateTensorValueFromMemory(new[] { 0.5f }, new long[] { 1, 1, 1, 1 });
                using var runOptions = new RunOptions();
                while (!stop)
                {
                    int input, output;
                    long sequence;
                    lock (gate)
                    {
                        while (!stop && Array.IndexOf(inputState, Slot.Waiting) < 0) Monitor.Wait(gate);
                        if (stop) break;
                        input = Array.IndexOf(inputState, Slot.Waiting);
                        inputState[input] = Slot.Busy;
                        sequence = inputSequence[input];
                        output = Array.IndexOf(outputState, Slot.Free);
                        if (output < 0) { inputState[input] = Slot.Waiting; Monitor.Wait(gate, 5); continue; }   // not expected: one output per worker plus the finished one
                        outputState[output] = Slot.Busy;
                    }
                    var clock = Stopwatch.StartNew();
                    s.Run(runOptions, names, withMoment ? new[] { inputValues![input], moment } : new[] { inputValues![input] }, outNames, new[] { outputValues![output] });
                    double ms = clock.Elapsed.TotalMilliseconds;
                    lock (gate)
                    {
                        inferenceMilliseconds = inferenceMilliseconds == 0 ? ms : inferenceMilliseconds * 0.8 + ms * 0.2;
                        busyTicks += clock.ElapsedTicks;
                        if (busyClock.Elapsed.TotalSeconds >= 1)
                        {
                            busyPercent = 100.0 * busyTicks / busyClock.ElapsedTicks;
                            busyTicks = 0;
                            busyClock.Restart();
                        }
                        inputState[input] = Slot.Free;
                        if (sequence > finishedSequence)
                        {
                            if (finishedOutput >= 0) outputState[finishedOutput] = Slot.Free;   // the older result nobody read
                            finishedOutput = output; outputState[output] = Slot.Finished;
                            finishedSequence = sequence; haveFinished = true;
                        }
                        else outputState[output] = Slot.Free;   // finished after a newer picture: dropped
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                Program.LogError("upscaler", "neural network could not run: " + ex);
                ready.Set();
            }
        }

        void Open()
        {
            try
            {
                using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, EnableMemoryPattern = false };   // DirectML needs the memory pattern off
                // the picture size is fixed for this runner: TensorRT builds faster kernels for a fixed size than for "any size"
                // (10-20% on the app's own models); the upscalers name their sizes height/width and height2/width2
                options.AddFreeDimensionOverrideByName("height", InHeight);
                options.AddFreeDimensionOverrideByName("width", InWidth);
                if (OutHeight != InHeight) { options.AddFreeDimensionOverrideByName("height2", OutHeight); options.AddFreeDimensionOverrideByName("width2", OutWidth); }
                if (Engine == NeuralEngine.TensorRtRtx) NeuralEngines.AppendTensorRt(options);
                else options.AppendExecutionProvider_DML(adapterIndex);
                session = new InferenceSession(modelBytes, options);
                long[] inShape = { 1, channels, InHeight, InWidth }, outShape = { 1, outChannels, OutHeight, OutWidth };
                inputValues = new OrtValue[Buffers];
                outputValues = new OrtValue[Buffers];
                for (int i = 0; i < Buffers; i++)
                {
                    inputValues[i] = bytes ? OrtValue.CreateTensorValueFromMemory(byteInput![i], inShape) : OrtValue.CreateTensorValueFromMemory(halfInput![i], inShape);
                    outputValues[i] = outBytes ? OrtValue.CreateTensorValueFromMemory(byteOutput![i], outShape) : OrtValue.CreateTensorValueFromMemory(halfOutput![i], outShape);
                }
                if (Engine == NeuralEngine.DirectML && session.InputNames.Count == 1)
                {
                    using var runOptions = new RunOptions();
                    MeasureOnCard(session, runOptions, inShape, outputValues[0]);
                }
                sessionReady = true;
            }
            finally { ready.Set(); }
        }

        // Where a picture's time goes (the case for a GPU-only path): the network with its input and output kept on the
        // graphics card (each run waited for), then the same with the result copied back to main memory.
        void MeasureOnCard(InferenceSession session, RunOptions runOptions, long[] inShape, OrtValue hostOutput)
        {
            try
            {
                using var info = new OrtMemoryInfo("DML", OrtAllocatorType.DeviceAllocator, adapterIndex, OrtMemType.Default);
                using var allocator = new OrtAllocator(session, info);
                var type = bytes ? TensorElementType.UInt8 : TensorElementType.Float16;
                long[] outShape = { 1, 3, OutHeight, OutWidth };
                using var input = OrtValue.CreateAllocatedTensorValue(allocator, type, inShape);
                using var output = OrtValue.CreateAllocatedTensorValue(allocator, type, outShape);
                using var onCard = session.CreateIoBinding();
                onCard.BindInput(session.InputNames[0], input);
                onCard.BindOutput(session.OutputNames[0], output);
                using var toHost = session.CreateIoBinding();
                toHost.BindInput(session.InputNames[0], input);
                toHost.BindOutput(session.OutputNames[0], hostOutput);
                double Time(OrtIoBinding binding)
                {
                    session.RunWithBinding(runOptions, binding); binding.SynchronizeBoundOutputs();   // warm up
                    double best = double.MaxValue;
                    for (int i = 0; i < 5; i++)
                    {
                        var clock = Stopwatch.StartNew();
                        session.RunWithBinding(runOptions, binding);
                        binding.SynchronizeBoundOutputs();
                        best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
                    }
                    return best;
                }
                double card = Time(onCard), host = Time(toHost);
                Volatile.Write(ref onCardMilliseconds, card);
                Volatile.Write(ref downloadMilliseconds, Math.Max(0, host - card));
                Program.LogError("upscaler", $"neural {InWidth}x{InHeight}: network on the card {card:F1} ms, result copied back {Math.Max(0, host - card):F1} ms (best of 5)");
            }
            catch (Exception ex)
            {
                Program.LogError("upscaler", "on-card timing not available: " + ex.Message);
            }
        }

        public void Dispose()
        {
            stop = true;
            lock (gate) Monitor.PulseAll(gate);
            ready.Set();
            foreach (var t in threads) t?.Join(2000);
            if (threads.All(t => t is null || !t.IsAlive))
            {
                foreach (var v in inputValues ?? Array.Empty<OrtValue>()) v.Dispose();
                foreach (var v in outputValues ?? Array.Empty<OrtValue>()) v.Dispose();
                session?.Dispose();
            }
        }
    }
}
