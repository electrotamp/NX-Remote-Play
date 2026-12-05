using FFmpeg.AutoGen;
using NxRemotePlay.Client.Core;
using NxRemotePlay.Client.Sources;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using static FFmpeg.AutoGen.ffmpeg;

namespace NxRemotePlay.Client.Bridge;

// Lower-rate copies of the console's video for Bridge Mode viewers whose connection cannot carry the original.
// The console's stream is decoded once on this PC and encoded again, once per copy rate some viewer needs (ViewerRates
// .CopiesWanted), with the first hardware H.264 encoder that opens (the same list as the shown-picture recording). Copies keep
// the console's capture timestamps, so receivers pace them exactly as they pace the original. Nothing runs while no viewer
// needs a copy. Work happens on one thread; the USB reader only queues packets. If that thread falls behind, the queue is
// dropped and decoding resumes at the console's next keyframe.
internal sealed unsafe class ViewerTranscoder : IDisposable
{
    static readonly string[] Encoders = { "h264_nvenc", "h264_amf", "h264_qsv", "h264_mf" };
    // Decoded on the CPU while it keeps up; the graphics card's video decoder (D3D11, any vendor, separate from its 3D cores)
    // only when it does not. The CPU needed 20 ms per 1080p60 40 Mbps picture (one slice per picture, so slice threads do not
    // help): the queue filled and was dropped, which viewers saw as added delay and broken pictures. h264_cuvid was fast but
    // held a picture back (35 ms added at 30 fps); FFmpeg's own decoder with a D3D11 device returns each picture at once.
    const int MeasurePictures = 8;          // CPU decode time is judged over this many pictures, keyframe excluded
    const double SlowShare = 0.4;           // ... and is too slow above this share of the picture interval
    bool gpuDecode, gpuBroken;
    int measured, measuredFirst; long measureTicks;
    readonly List<(byte[] Data, long Pts, bool Key)> measuredPackets = new();   // replayed into the GPU decoder on a switch
    const int QueueLimit = 8;
    const int OpeningQueueLimit = 90;   // ~1.5 s at 60 fps: opening the GPU decoder and an encoder takes up to ~0.5 s
    volatile bool opening;
    const long IdleCloseMs = 5000;
    const int SmallCopyHeight = 720;   // copies at 4.5 Mbps and below are encoded at 720p at most

    readonly Func<HashSet<uint>> wanted;
    readonly Action<uint, ReceivedPacket, bool> deliver;
    readonly Action requestConsoleKeyframe;
    readonly object gate = new();
    readonly Queue<ReceivedPacket> queue = new();
    readonly AutoResetEvent wake = new(false);
    readonly HashSet<uint> forceKey = new();
    readonly Thread thread;
    volatile bool stopping;
    bool needKeyframe = true;
    string? encoderName;
    string? decoderName;
    int decodeErrors;
    AVBufferRef* gpuDevice;
    AVFrame* transferred;   // a GPU picture copied to memory (NV12) for scaling and the encoders
    int pictureFormat = -1;
    bool noEncoder;

    AVCodecContext* decoder;
    AVPacket* inPacket, outPacket;
    AVFrame* decoded;
    int sourceW, sourceH;
    readonly Dictionary<uint, Copy> copies = new();
    readonly Dictionary<long, PacketHeader> headers = new();
    // recent picture spacing, for the encoders' rate control (it budgets bits per frame from the frame rate)
    readonly long[] gaps = new long[31];
    int gapCount;
    long lastPictureTs = -1;

    sealed class Copy
    {
        internal uint Bps;
        internal AVCodecContext* Codec;
        internal AVFrame* Frame;
        internal SwsContext* Scaler;
        internal int W, H;
        internal long LastWanted;
        internal byte[]? ParameterSets;   // SPS + PPS of this encoder, put in front of a keyframe that lacks them
        internal long LastPts = long.MinValue;
        internal int Fps;
    }

    internal string Status { get { lock (gate) return noEncoder ? "no hardware H.264 encoder" : encoderName is null ? "idle" : $"{decoderName ?? "h264"} -> {encoderName}"; } }
    internal int CopyCount { get { lock (gate) return copies.Count; } }
    // time spent per stage since start (ticks), for the copy test and the bridge log
    internal long DecodeTicks, ScaleTicks, EncodeTicks, Pictures, Dropped;

    internal ViewerTranscoder(Func<HashSet<uint>> wanted, Action<uint, ReceivedPacket, bool> deliver, Action requestConsoleKeyframe)
    {
        this.wanted = wanted; this.deliver = deliver; this.requestConsoleKeyframe = requestConsoleKeyframe;
        thread = new Thread(Work) { IsBackground = true, Name = "viewer copies" };
        thread.Start();
    }

    // USB reader thread, for every console video packet (borrowed: referenced while queued).
    internal void Feed(ReceivedPacket packet)
    {
        if (stopping || packet.Buffer is null || !packet.Header.IsVideo || packet.Header.IsScreenshot || packet.Header.IsError) return;
        lock (gate)
        {
            if (copies.Count == 0 && wanted().Count == 0) return;
            if (queue.Count >= (opening ? OpeningQueueLimit : QueueLimit))
            {
                Dropped += queue.Count;
                while (queue.Count > 0) queue.Dequeue().Buffer?.Free();
                needKeyframe = true;
                requestConsoleKeyframe();
            }
            packet.Buffer.Reference();
            queue.Enqueue(packet);
        }
        wake.Set();
    }

    // The next picture of this copy is encoded as a keyframe (a viewer joined it or asked for one).
    internal void ForceKeyframe(uint bps) { lock (gate) forceKey.Add(bps); wake.Set(); }

    void Work()
    {
        while (!stopping)
        {
            ReceivedPacket? next = null;
            lock (gate) if (queue.Count > 0) next = queue.Dequeue();
            try
            {
                SyncCopies();
                if (next is { } packet)
                {
                    try { Decode(packet); }
                    finally { packet.Buffer?.Free(); }
                }
                else wake.WaitOne(100);
            }
            catch (Exception ex)
            {
                Program.LogError("bridge", "viewer copy failed: " + ex.Message);
                lock (gate) needKeyframe = true;
                CloseAll();
                Thread.Sleep(500);
            }
        }
        lock (gate) while (queue.Count > 0) queue.Dequeue().Buffer?.Free();
        CloseAll();
    }

    void SyncCopies()
    {
        var want = wanted();
        long now = Environment.TickCount64;
        bool starting = false;
        lock (gate)
        {
            foreach (var bps in want)
            {
                if (copies.TryGetValue(bps, out var c)) c.LastWanted = now;
                else if (!noEncoder) { copies[bps] = new Copy { Bps = bps, LastWanted = now }; starting = true; }
            }
            var idle = new List<uint>();
            foreach (var (bps, c) in copies) if (!want.Contains(bps) && now - c.LastWanted > IdleCloseMs) idle.Add(bps);
            foreach (var bps in idle) { FreeCopy(copies[bps]); copies.Remove(bps); }
            if (copies.Count == 0 && decoder != null) { FreeDecoder(); needKeyframe = true; }
        }
        if (starting && decoder == null) requestConsoleKeyframe();
    }

    void Decode(ReceivedPacket packet)
    {
        bool key = IsKeyframe(packet.Buffer!.Span);
        lock (gate)
        {
            if (copies.Count == 0) return;
            if (needKeyframe && !key) return;
            needKeyframe = false;
        }
        // `opening` stays set until a copy delivers a picture with the queue caught up: the GPU decoder sets itself up on the first packet it
        // decodes and an encoder on the first picture it encodes, each long enough to overflow the normal queue
        if (decoder == null) { opening = true; try { OpenDecoder(); } catch { opening = false; throw; } }
        // Behind (after an open, or a slow moment): decode every picture, the next ones need it, but encode only the newest,
        // so the copy catches up at once instead of carrying the delay.
        bool behind; lock (gate) behind = queue.Count > 1;
        long pts = (long)packet.Header.Timestamp;
        headers[pts] = packet.Header;
        if (headers.Count > 64) headers.Clear();
        if (Measuring)
        {
            if (measuredPackets.Count < 4 * MeasurePictures) measuredPackets.Add((packet.Buffer.Span.ToArray(), pts, key));
            else { measured = MeasurePictures; measuredPackets.Clear(); }   // no pictures come out: stop judging, stay on the CPU
        }
        int sent;
        long packetTicks;
        fixed (byte* data = packet.Buffer.Span)
        {
            inPacket->data = data; inPacket->size = packet.Buffer.Length;
            inPacket->pts = inPacket->dts = pts;
            inPacket->flags = key ? AV_PKT_FLAG_KEY : 0;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            sent = avcodec_send_packet(decoder, inPacket);
            packetTicks = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            DecodeTicks += packetTicks;
        }
        if (sent < 0 && sent != AVERROR(EAGAIN)) { DecodeFailed(); return; }
        while (true)
        {
            long r0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int got = avcodec_receive_frame(decoder, decoded);
            DecodeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - r0;
            if (got == AVERROR(EAGAIN) || got == AVERROR_EOF) break;
            if (got < 0) { DecodeFailed(); break; }
            decodeErrors = 0;
            if ((decoded->flags & AV_FRAME_FLAG_CORRUPT) != 0) { av_frame_unref(decoded); continue; }
            if (!gpuDecode && CpuTooSlow(packetTicks)) { av_frame_unref(decoded); return; }
            if (behind) { headers.Remove(NoteSpacing(decoded)); av_frame_unref(decoded); continue; }
            if (decoded->hw_frames_ctx != null)
            {
                long x0 = System.Diagnostics.Stopwatch.GetTimestamp();
                int moved = av_hwframe_transfer_data(transferred, decoded, 0);
                DecodeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - x0;
                if (moved < 0) { av_frame_unref(transferred); av_frame_unref(decoded); DecodeFailed(); break; }
                transferred->pts = decoded->pts; transferred->best_effort_timestamp = decoded->best_effort_timestamp;
                EncodeAll(transferred);
                av_frame_unref(transferred);
            }
            else EncodeAll(decoded);
            av_frame_unref(decoded);
        }
    }

    bool Measuring => !gpuDecode && !gpuBroken && measured < MeasurePictures;

    // Judges the CPU decoder over its first pictures (and again whenever the stream restarts); copies are encoded meanwhile.
    // Too slow: the GPU decoder takes over, fed the packets since the last keyframe, so no console keyframe is waited for.
    // The first picture (the keyframe) is not counted; packets are not judged by their NAL types, which decided nothing in
    // an earlier Bridge Mode test: the measurement never ended and, as it held encoding back, no copy ever started.
    bool CpuTooSlow(long ticks)
    {
        if (!Measuring) return false;
        if (measuredFirst++ == 0) return false;
        measureTicks += ticks;
        if (++measured < MeasurePictures) return false;
        int fps = Math.Max(FrameRate(), 30);
        double perPictureMs = measureTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / MeasurePictures;
        var packets = measuredPackets.ToArray();
        measuredPackets.Clear();
        if (perPictureMs <= SlowShare * 1000.0 / fps) return false;
        Program.LogError("bridge", $"viewer copies: CPU decoding takes {perPictureMs:F1} ms per {decoded->width}x{decoded->height} picture at {fps} fps; using the graphics card's video decoder");
        gpuDecode = true;
        FreeDecoder();
        OpenDecoder();
        if (!gpuDecode) return true;   // no GPU decoder opened: back on the CPU, not measured again
        foreach (var (data, pts, k) in packets)
        {
            int sent;
            fixed (byte* d = data)
            {
                inPacket->data = d; inPacket->size = data.Length;
                inPacket->pts = inPacket->dts = pts;
                inPacket->flags = k ? AV_PKT_FLAG_KEY : 0;
                sent = avcodec_send_packet(decoder, inPacket);
            }
            if (sent < 0 && sent != AVERROR(EAGAIN)) { UseDecoder(gpu: true); return true; }
            while (avcodec_receive_frame(decoder, decoded) >= 0) { NoteSpacing(decoded); av_frame_unref(decoded); }
        }
        return true;
    }

    // A GPU decoder that keeps failing is given up for the CPU one until the bridge restarts.
    void DecodeFailed()
    {
        lock (gate) needKeyframe = true;
        requestConsoleKeyframe();
        if (++decodeErrors >= 5 && gpuDecode)
        {
            Program.LogError("bridge", $"viewer copy decoder {decoderName} keeps failing; decoding on the CPU");
            gpuBroken = true;
            UseDecoder(gpu: false);
        }
    }

    void UseDecoder(bool gpu)
    {
        gpuDecode = gpu; decodeErrors = 0;
        FreeDecoder();
        lock (gate) { needKeyframe = true; foreach (var c in copies.Values) FreeEncoder(c); }   // another picture format follows
        requestConsoleKeyframe();
    }

    void OpenDecoder()
    {
        var codec = avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
        if (codec == null) throw new Exception("no H.264 decoder");
        foreach (bool gpu in gpuDecode && !gpuBroken ? new[] { true, false } : new[] { false })
        {
            var c = avcodec_alloc_context3(codec);
            c->flags |= AV_CODEC_FLAG_LOW_DELAY;
            if (gpu)
            {
                // With a device set, FFmpeg's default format choice picks D3D11 decoding; one thread, as hardware decoding needs.
                AVBufferRef* device = null;
                if (av_hwdevice_ctx_create(&device, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0) < 0) { avcodec_free_context(&c); continue; }
                gpuDevice = device;
                c->hw_device_ctx = av_buffer_ref(device);
                c->thread_count = 1;
            }
            else
            {
                c->thread_type = FF_THREAD_SLICE;   // frame threads would add a frame of delay per thread
                c->thread_count = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
            }
            if (avcodec_open2(c, codec, null) != 0)
            {
                avcodec_free_context(&c);
                if (gpuDevice != null) { var d = gpuDevice; av_buffer_unref(&d); gpuDevice = null; }
                continue;
            }
            decoder = c;
            if (gpuDecode && !gpu) gpuBroken = true;   // asked for the GPU decoder, none opened
            gpuDecode = gpu;
            if (!gpu) { measured = measuredFirst = 0; measureTicks = 0; measuredPackets.Clear(); }
            lock (gate) decoderName = gpu ? "h264 d3d11va" : "h264";
            inPacket = av_packet_alloc(); outPacket = av_packet_alloc(); decoded = av_frame_alloc(); transferred = av_frame_alloc();
            return;
        }
        throw new Exception("no H.264 decoder");
    }

    void EncodeAll(AVFrame* picture)
    {
        if (picture->width != sourceW || picture->height != sourceH || picture->format != pictureFormat)
        {
            lock (gate) foreach (var c in copies.Values) FreeEncoder(c);
            sourceW = picture->width; sourceH = picture->height; pictureFormat = picture->format;
        }
        long pts = NoteSpacing(picture);
        int fps = FrameRate();
        headers.TryGetValue(pts, out var header);
        headers.Remove(pts);
        // The first pictures only measure the frame rate: an encoder opened at a guessed 30 fps was opened again at 60 a few
        // pictures later, each open taking long enough to overflow the queue and wait for another console keyframe.
        if (fps == 0) return;
        List<Copy> current; lock (gate) current = new List<Copy>(copies.Values);
        foreach (var c in current)
        {
            // the console switched between 30 and 60 fps: open the copy again for the new rate
            if (c.Codec != null && Math.Abs(c.Fps - fps) * 5 > c.Fps) FreeEncoder(c);
            if (c.Codec == null)
            {
                opening = true;
                if (!OpenEncoder(c, fps)) { opening = false; continue; }
            }
            bool force; lock (gate) force = forceKey.Remove(c.Bps);
            av_frame_make_writable(c.Frame);
            long s0 = System.Diagnostics.Stopwatch.GetTimestamp();
            // Same size and format (an NV12 GPU picture for a full-size copy): copied as is. This FFmpeg's swscale turned
            // NV12 -> NV12 at the same size into a picture with no colour (green on the viewer).
            if (c.W == picture->width && c.H == picture->height && picture->format == (int)AVPixelFormat.AV_PIX_FMT_NV12) av_frame_copy(c.Frame, picture);
            else sws_scale(c.Scaler, picture->data, picture->linesize, 0, picture->height, c.Frame->data, c.Frame->linesize);
            long framePts = pts <= c.LastPts ? c.LastPts + 1 : pts;
            c.LastPts = framePts;
            c.Frame->pts = framePts;
            c.Frame->pict_type = force ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
            c.Frame->key_frame = force ? 1 : 0;
            long e0 = System.Diagnostics.Stopwatch.GetTimestamp();
            ScaleTicks += e0 - s0;
            if (avcodec_send_frame(c.Codec, c.Frame) < 0) { FreeEncoder(c); continue; }
            while (avcodec_receive_packet(c.Codec, outPacket) == 0)
            {
                Deliver(c, header, pts);
                av_packet_unref(outPacket);
            }
            EncodeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - e0;
            Pictures++;
        }
    }

    long NoteSpacing(AVFrame* picture)
    {
        long pts = picture->best_effort_timestamp != AV_NOPTS_VALUE ? picture->best_effort_timestamp : picture->pts;
        if (lastPictureTs >= 0 && pts > lastPictureTs) gaps[gapCount++ % gaps.Length] = pts - lastPictureTs;
        lastPictureTs = pts;
        return pts;
    }

    // Frame rate from the median spacing of the last pictures (0 until four are seen), snapped to 30 or 60 when close.
    int FrameRate()
    {
        int n = Math.Min(gapCount, gaps.Length);
        if (n < 4) return 0;
        var sorted = gaps[..n]; Array.Sort(sorted);
        long median = sorted[n / 2];
        int fps = (int)Math.Clamp(Math.Round(1_000_000.0 / Math.Max(1, median)), 10, 120);
        if (Math.Abs(fps - 30) <= 3) return 30;
        if (Math.Abs(fps - 60) <= 6) return 60;
        return fps;
    }

    bool OpenEncoder(Copy c, int fps)
    {
        int h = sourceH, w = sourceW;
        if (c.Bps <= 4_500_000 && h > SmallCopyHeight) { w = (int)((long)w * SmallCopyHeight / h); h = SmallCopyHeight; }
        w &= ~1; h &= ~1;
        if (w < 16 || h < 16) return false;
        IEnumerable<string> names = encoderName is null ? Encoders : new[] { encoderName };
        foreach (var name in names)
        {
            var encoder = avcodec_find_encoder_by_name(name);
            if (encoder == null) continue;
            var e = avcodec_alloc_context3(encoder);
            e->width = w; e->height = h;
            e->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
            e->time_base = new AVRational { num = 1, den = 1_000_000 };   // console capture timestamps, microseconds
            e->framerate = new AVRational { num = fps, den = 1 };
            e->bit_rate = c.Bps; e->rc_max_rate = c.Bps;
            e->rc_buffer_size = (int)(c.Bps / Math.Min(fps, 30) * 2);   // two frames at 30 fps: low delay over a narrow link
            e->gop_size = 240;
            e->max_b_frames = 0;
            e->flags |= AV_CODEC_FLAG_LOW_DELAY;
            LowDelayOptions(name, e->priv_data);
            if (avcodec_open2(e, encoder, null) == 0)
            {
                c.Codec = e; c.W = w; c.H = h; c.Fps = fps;
                c.Frame = av_frame_alloc();
                c.Frame->format = (int)AVPixelFormat.AV_PIX_FMT_NV12; c.Frame->width = w; c.Frame->height = h;
                if (av_frame_get_buffer(c.Frame, 0) != 0) { FreeEncoder(c); return false; }
                c.Scaler = sws_getContext(sourceW, sourceH, (AVPixelFormat)pictureFormat, w, h, AVPixelFormat.AV_PIX_FMT_NV12, SWS_BILINEAR, null, null, null);
                if (c.Scaler == null) { FreeEncoder(c); return false; }
                lock (gate) { encoderName = name; forceKey.Add(c.Bps); }
                return true;
            }
            avcodec_free_context(&e);
        }
        lock (gate) { noEncoder = true; foreach (var copy in copies.Values) FreeCopy(copy); copies.Clear(); }
        Program.LogError("bridge", "viewer copies: no hardware H.264 encoder opened; every viewer keeps the console's stream");
        return false;
    }

    static void LowDelayOptions(string name, void* options)
    {
        void Set(string key, string value) => av_opt_set(options, key, value, 0);
        // A picture marked I on a viewer's keyframe request must come out as an IDR: without forced IDR the encoders make a
        // plain I picture, which a viewer that lost packets cannot start from, so it waited for the next IDR of the 240-picture
        // GOP (2.2 s of frozen picture on the phone).
        switch (name)
        {
            case "h264_nvenc": Set("preset", "p2"); Set("tune", "ull"); Set("rc", "cbr"); Set("zerolatency", "1"); Set("delay", "0"); Set("forced-idr", "1"); break;
            case "h264_amf": Set("usage", "ultralowlatency"); Set("rc", "cbr"); Set("forced_idr", "1"); break;
            case "h264_qsv": Set("preset", "veryfast"); Set("async_depth", "1"); Set("forced_idr", "1"); break;
            case "h264_mf": Set("rate_control", "cbr"); Set("scenario", "display_remoting"); break;
        }
    }

    void Deliver(Copy c, PacketHeader source, long pts)
    {
        // the start-up backlog is worked off (behind: decoded, only the newest encoded) before the normal limit applies
        if (opening) lock (gate) if (queue.Count <= 1) opening = false;
        bool key = (outPacket->flags & AV_PKT_FLAG_KEY) != 0;
        var bytes = new ReadOnlySpan<byte>(outPacket->data, outPacket->size);
        if (key)
        {
            var sets = ParameterSets(bytes);
            if (sets.Length > 0) c.ParameterSets = sets;
        }
        byte[]? prefix = key && c.ParameterSets is { } ps && !HasNal(bytes, 7) ? ps : null;
        int size = (prefix?.Length ?? 0) + bytes.Length;
        var buffer = PoolBuffer.Rent(size);
        var raw = buffer.GetRawArray();
        prefix?.CopyTo(raw, 0);
        bytes.CopyTo(raw.AsSpan(prefix?.Length ?? 0));
        var header = source;
        header.Magic = PacketHeader.MagicResponse;
        header.Flags = (byte)((source.Flags == 0 ? PacketHeader.MetaIsVideo : source.Flags) & ~(PacketHeader.MetaIsHash | PacketHeader.MetaIsScreenshot));
        header.ReplaySlot = 0;
        header.DataSize = size;
        header.Timestamp = (ulong)Math.Max(0, pts);
        try { deliver(c.Bps, new ReceivedPacket(header, buffer), key); }
        finally { buffer.Free(); }
    }

    // An IDR slice or SPS in the first 512 bytes of the payload (the console puts SPS/PPS in front of IDRs).
    internal static bool IsKeyframe(ReadOnlySpan<byte> payload)
    {
        int n = Math.Min(payload.Length, 512);
        for (int i = 0; i + 3 < n; i++)
        {
            if (payload[i] != 0 || payload[i + 1] != 0 || payload[i + 2] != 1) continue;
            int t = payload[i + 3] & 0x1F;
            if (t == 5 || t == 7) return true;
            if (t == 1) return false;
        }
        return false;
    }
    static bool HasNal(ReadOnlySpan<byte> bytes, int type)
    {
        for (int i = 0; i + 3 < bytes.Length; i++)
            if (bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 1 && (bytes[i + 3] & 0x1F) == type) return true;
        return false;
    }
    // The SPS and PPS NAL units (with their start codes) of an Annex B access unit.
    internal static byte[] ParameterSets(ReadOnlySpan<byte> bytes)
    {
        var result = new List<byte>();
        int i = 0;
        while (i + 3 < bytes.Length)
        {
            if (!(bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 1)) { i++; continue; }
            int start = i > 0 && bytes[i - 1] == 0 ? i - 1 : i;
            int type = bytes[i + 3] & 0x1F;
            int j = i + 3;
            while (j + 2 < bytes.Length && !(bytes[j] == 0 && bytes[j + 1] == 0 && (bytes[j + 2] == 1 || j + 3 < bytes.Length && bytes[j + 2] == 0 && bytes[j + 3] == 1))) j++;
            int end = j + 2 < bytes.Length ? j : bytes.Length;
            if (type is 7 or 8) result.AddRange(bytes[start..end].ToArray());
            i = end;
        }
        return result.ToArray();
    }

    void FreeEncoder(Copy c)
    {
        if (c.Scaler != null) { sws_freeContext(c.Scaler); c.Scaler = null; }
        if (c.Frame != null) { var f = c.Frame; av_frame_free(&f); c.Frame = null; }
        if (c.Codec != null) { var e = c.Codec; avcodec_free_context(&e); c.Codec = null; }
        c.LastPts = long.MinValue;
    }
    void FreeCopy(Copy c) => FreeEncoder(c);
    void FreeDecoder()
    {
        if (decoder != null) { var d = decoder; avcodec_free_context(&d); decoder = null; }
        if (gpuDevice != null) { var g = gpuDevice; av_buffer_unref(&g); gpuDevice = null; }
        if (transferred != null) { var t = transferred; av_frame_free(&t); transferred = null; }
        if (inPacket != null) { var p = inPacket; av_packet_free(&p); inPacket = null; }
        if (outPacket != null) { var p = outPacket; av_packet_free(&p); outPacket = null; }
        if (decoded != null) { var f = decoded; av_frame_free(&f); decoded = null; }
        headers.Clear(); sourceW = sourceH = 0; gapCount = 0; lastPictureTs = -1;
    }
    void CloseAll()
    {
        lock (gate) { foreach (var c in copies.Values) FreeCopy(c); copies.Clear(); }
        FreeDecoder();
    }

    public void Dispose()
    {
        stopping = true;
        wake.Set();
        thread.Join(3000);
        wake.Dispose();
    }
}
