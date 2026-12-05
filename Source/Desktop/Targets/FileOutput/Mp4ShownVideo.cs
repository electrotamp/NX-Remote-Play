using FFmpeg.AutoGen;
using NxRemotePlay.Client.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using static FFmpeg.AutoGen.ffmpeg;
using static SDL2.SDL;

namespace NxRemotePlay.Client.Targets.FileOutput
{
    // Records the picture as it is shown, after upscaling and without the interface drawn over it. (Mp4VideoTarget instead
    // copies the received stream unchanged.) The draw thread reads the picture off the graphics card and leaves it for a
    // worker, which converts it and encodes it with a hardware H.264 encoder. A picture that arrives while the worker
    // still holds two is not recorded, so a slow encoder costs recorded pictures and never holds up the stream.
    unsafe sealed class Mp4ShownVideoTarget
    {
        static readonly string[] Encoders = { "h264_nvenc", "h264_amf", "h264_qsv", "h264_mf" };
        const long MinGapUs = 8000;   // the caller asks once per new stream picture; this only bounds a faster stream
        const int TimeBase = 90000;

        // the recording in progress, for the draw thread
        public static volatile Mp4ShownVideoTarget? Current;

        readonly int width, height;
        readonly object gate = new();
        readonly Queue<(byte[] Pixels, int W, int H, long Us)> waiting = new();
        readonly Stack<byte[]> free = new();
        readonly AutoResetEvent wake = new(false);
        readonly Stopwatch clock = new();
        Thread? thread;
        volatile bool running;
        long lastCaptureUs = -MinGapUs, lastPts = -1;

        AVFormatContext* outCtx;
        AVStream* stream;
        StreamsSyncObject? writeLock;
        AVCodecContext* codec;
        AVFrame* frame;
        AVPacket* packet;
        SwsContext* scaler;
        int scalerW, scalerH;

        public string EncoderName { get; private set; } = "";
        public int Dropped { get; private set; }
        public int Captured { get; private set; }
        public double WorstCaptureMs { get; private set; }
        public string? Failure { get; private set; }

        public Mp4ShownVideoTarget(int width, int height)
        {
            this.width = Math.Max(2, width & ~1);
            this.height = Math.Max(2, height & ~1);
        }

        public void OpenEncoder(AVFormatContext* ctx, StreamsSyncObject sync, int id)
        {
            outCtx = ctx;
            writeLock = sync;
            stream = ctx->streams[id];
            foreach (var name in Encoders)
            {
                var encoder = avcodec_find_encoder_by_name(name);
                if (encoder == null) continue;
                var c = avcodec_alloc_context3(encoder);
                c->width = width;
                c->height = height;
                c->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
                c->time_base = new AVRational { num = 1, den = TimeBase };
                c->framerate = new AVRational { num = 60, den = 1 };
                c->bit_rate = (long)width * height * 12;   // 11 Mbps at 720p, 44 Mbps at 1440p
                c->gop_size = 120;
                c->max_b_frames = 0;
                if ((ctx->oformat->flags & AVFMT_GLOBALHEADER) != 0) c->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
                if (avcodec_open2(c, encoder, null) == 0) { codec = c; EncoderName = name; break; }
                avcodec_free_context(&c);
            }
            if (codec == null) throw new Exception("no hardware H.264 encoder could be opened");

            avcodec_parameters_from_context(stream->codecpar, codec).AssertNotNeg();
            stream->time_base = codec->time_base;
            frame = av_frame_alloc();
            frame->format = (int)codec->pix_fmt;
            frame->width = width;
            frame->height = height;
            av_frame_get_buffer(frame, 0).AssertZero();
            packet = av_packet_alloc();

            running = true;
            clock.Restart();
            thread = new Thread(Work) { IsBackground = true, Name = "recording encoder" };
            thread.Start();
        }

        // Draw thread, right after the stream picture was drawn into `area` and before the interface is drawn over it.
        public void Capture(nint renderer, SDL_Rect area)
        {
            if (!running) return;
            long us = clock.ElapsedTicks * 1000000 / Stopwatch.Frequency;
            if (us - lastCaptureUs < MinGapUs) return;
            SDL_GetRendererOutputSize(renderer, out int outW, out int outH);
            if (area.x < 0) { area.w += area.x; area.x = 0; }
            if (area.y < 0) { area.h += area.y; area.y = 0; }
            area.w = Math.Min(area.w, outW - area.x) & ~1;
            area.h = Math.Min(area.h, outH - area.y) & ~1;
            if (area.w < 2 || area.h < 2) return;

            byte[]? pixels = null;
            int bytes = area.w * area.h * 4;
            lock (gate)
            {
                if (waiting.Count >= 2) { Dropped++; return; }
                while (free.Count > 0 && pixels is null)
                    if (free.Pop() is { } spare && spare.Length == bytes) pixels = spare;
            }
            pixels ??= GC.AllocateUninitializedArray<byte>(bytes, pinned: true);
            fixed (byte* p = pixels)
                if (SDL_RenderReadPixels(renderer, ref area, SDL_PIXELFORMAT_ABGR8888, (nint)p, area.w * 4) != 0) return;
            lastCaptureUs = us;
            Captured++;
            WorstCaptureMs = Math.Max(WorstCaptureMs, (clock.ElapsedTicks * 1000000 / Stopwatch.Frequency - us) / 1000.0);
            lock (gate) waiting.Enqueue((pixels, area.w, area.h, us));
            wake.Set();
        }

        void Work()
        {
            try
            {
                while (true)
                {
                    (byte[] Pixels, int W, int H, long Us) item;
                    lock (gate)
                    {
                        if (waiting.Count == 0)
                        {
                            if (!running) break;
                            item = default;
                        }
                        else item = waiting.Dequeue();
                    }
                    if (item.Pixels is null) { wake.WaitOne(100); continue; }
                    Encode(item.Pixels, item.W, item.H, item.Us);
                    lock (gate) free.Push(item.Pixels);
                }
                avcodec_send_frame(codec, null);   // flush
                WritePackets();
            }
            catch (Exception ex)
            {
                running = false;
                Failure = ex.Message;
                Program.LogError("recording", "the shown picture could not be encoded: " + ex);
            }
        }

        void Encode(byte[] pixels, int w, int h, long us)
        {
            if (scaler == null || scalerW != w || scalerH != h)
            {
                if (scaler != null) sws_freeContext(scaler);
                scaler = sws_getContext(w, h, AVPixelFormat.AV_PIX_FMT_RGBA, width, height, codec->pix_fmt, SWS_FAST_BILINEAR, null, null, null);
                if (scaler == null) throw new Exception("no picture converter");
                scalerW = w; scalerH = h;
            }
            av_frame_make_writable(frame).AssertZero();
            fixed (byte* p = pixels)
                sws_scale(scaler, new[] { p }, new[] { w * 4 }, 0, h, frame->data, frame->linesize);
            long pts = us * TimeBase / 1000000;
            if (pts <= lastPts) pts = lastPts + 1;
            frame->pts = lastPts = pts;
            avcodec_send_frame(codec, frame).AssertZero();
            WritePackets();
        }

        void WritePackets()
        {
            while (avcodec_receive_packet(codec, packet) == 0)
            {
                av_packet_rescale_ts(packet, codec->time_base, stream->time_base);
                packet->stream_index = stream->index;
                lock (writeLock!)
                    av_interleaved_write_frame(outCtx, packet).AssertNotNeg();
                av_packet_unref(packet);
            }
        }

        // Finishes the pictures still waiting and the encoder's own; call before the file's trailer is written.
        public void Stop()
        {
            if (thread is null) return;
            running = false;
            wake.Set();
            thread.Join(5000);
            thread = null;

            if (scaler != null) { sws_freeContext(scaler); scaler = null; }
            var f = frame; av_frame_free(&f); frame = null;
            var p = packet; av_packet_free(&p); packet = null;
            var c = codec; avcodec_free_context(&c); codec = null;
            outCtx = null;
        }
    }
}
