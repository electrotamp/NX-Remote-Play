using NxRemotePlay.Client.Core;
using NxRemotePlay.Client.Sources;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers.Binary;
using System.Diagnostics;

namespace NxRemotePlay.Client.Bridge;

// Native media adapter only. Does not register/discover itself or claim bridge ownership.
// The coordinator must provide an acquired, normalized USB source and an authorized route.
// Capacity: up to ViewerLimits.MaxRemoteViewers remote viewers (shared with browser viewers through the
// ViewerRegistry), each with its own queue and, on a slot-capable console, its own virtual pad. Local
// viewing/input stays independent. A slow viewer is disconnected without affecting the others.
internal sealed class NativeForwarder : IAsyncDisposable
{
    readonly ViewerRegistry registry;
    readonly bool ownsRegistry;
    readonly string password;
    readonly object gate = new();
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim pendingSlots = new(4);
    readonly HashSet<Task> handlers = new();
    readonly Dictionary<IPAddress, (long Window, int Count)> attempts = new();
    readonly TcpListener listener;
    readonly int capacity;
    readonly Func<bool>? authorized;
    Task? accepting;
    readonly List<Peer> viewers = new();
    bool stopped;
    internal IPEndPoint Endpoint => (IPEndPoint)listener.LocalEndpoint;
    // Native viewers connected right now.
    internal int ViewerCount { get { lock (gate) return viewers.Count; } }
    // False once the shared (native + browser) viewer limit is reached; discovery then answers BUSY.
    internal bool HasRoom => !registry.Full;

    sealed class Peer : IDisposable
    {
        internal readonly TcpClient Client;
        internal readonly CancellationTokenSource Cancel;
        internal readonly NativeMediaQueue Queue;
        internal readonly bool Video, Audio;
        internal readonly ViewerLease Lease;
        // This viewer's own pad (or the host's shared pad on an older console); null = view-only.
        internal BridgeInputArbiter? Controls => Lease.Controls;
        internal bool Input => Lease.Controls is not null;
        internal Peer(TcpClient client, bool video, bool audio, ViewerLease lease, int capacity, CancellationToken cancel)
        { Client = client; Video = video; Audio = audio; Lease = lease; Queue = new(capacity); Cancel = CancellationTokenSource.CreateLinkedTokenSource(cancel); }
        // This viewer's UDP video place (null = TCP video). Released with the peer.
        internal UdpmViewerPlace.Session? Udp;
        // This viewer's own rate and stream; null without per-viewer video.
        internal ViewerLink? Link;
        internal void Stop() { Cancel.Cancel(); Client.Dispose(); }
        public void Dispose() { Stop(); Queue.Dispose(); Udp?.Dispose(); Link?.Dispose(); Cancel.Dispose(); }
    }

    // `controls` is the hosting desktop's pad: it is the shared pad an older console gives its first viewer.
    // Pass `registry` (owned by the coordinator, shared with the browser host) for per-viewer pads.
    // Request byte 9 feature bits and the acknowledgement word, as the Android/NRO receivers send and expect them.
    const byte FeedbackFeature = 0x10, UdpmFeature = 0x20;
    const uint FeedbackAck = 0x3346514e;
    // 0x7e: the receiver's delivery-feedback report (32 bytes) interleaved with its input packets on the TCP stream.
    const byte FeedbackReportType = 0x7e;
    const int FeedbackReportSize = 32;
    readonly UdpmViewerPlace? udpm;
    readonly ViewerVideo? video;

    internal NativeForwarder(string id, string password, IPAddress address, int port = 0, int queueCapacity = 96, Func<bool>? authorized = null, BridgeInputArbiter? controls = null, ViewerRegistry? registry = null, UdpmViewerPlace? udpm = null, ViewerVideo? video = null)
    {
        PunchSource.ValidateCredentials(id, password);
        this.udpm = udpm; this.video = video;
        this.password = password; capacity = queueCapacity;
        this.authorized = authorized;
        ownsRegistry = registry is null;
        this.registry = registry ?? new ViewerRegistry(null, controls);
        if (capacity is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        listener = new TcpListener(address, port);
    }
    internal void Start()
    {
        lock (gate)
        {
            if (accepting is not null || stopped) throw new InvalidOperationException("Forwarder cannot be restarted.");
            listener.Start(4); accepting = Accept();
        }
    }
    bool Allow(IPAddress address)
    {
        lock (gate)
        {
            long now = Environment.TickCount64;
            foreach (var key in new List<IPAddress>(attempts.Keys))
                if (now - attempts[key].Window >= 10000) attempts.Remove(key);
            if (!attempts.TryGetValue(address, out var entry)) entry = (now, 0);
            if (entry.Count >= 10 || attempts.Count >= 1024 && !attempts.ContainsKey(address)) return false;
            attempts[address] = (entry.Window, entry.Count + 1); return true;
        }
    }
    async Task Accept()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(lifetime.Token).ConfigureAwait(false);
                var endpoint = (IPEndPoint)client.Client.RemoteEndPoint;
                if (!Allow(endpoint.Address) || !pendingSlots.Wait(0)) { client.Dispose(); continue; }
                var handling = Handle(client);
                lock (gate) handlers.Add(handling);
                _ = handling.ContinueWith(task => { lock (gate) handlers.Remove(task); }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
    }
    internal Task AcceptPunched(TcpClient client)
    {
        lock (gate)
        {
            if (stopped || !pendingSlots.Wait(0)) { client.Dispose(); return Task.CompletedTask; }
            var handling = Handle(client, punched: true); handlers.Add(handling);
            _ = handling.ContinueWith(task => { lock (gate) handlers.Remove(task); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return handling;
        }
    }
    static string? Origin(TcpClient client) => (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString();
    static Task Line(Stream stream, string value, CancellationToken cancel) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(value + "\n"), cancel).AsTask();
    async Task Handle(TcpClient client, bool punched = false)
    {
        Peer? peer = null;
        ViewerLease? lease = null;
        UdpmViewerPlace.Session? udp = null;
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        setup.CancelAfter(10000);
        try
        {
            if (authorized is not null && !authorized()) return;
            client.NoDelay = true;
            Stream stream = client.GetStream();
            if (!punched)
            {
                string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                await Line(stream, "NXLAN1 CHALLENGE " + nonce, setup.Token);
                var auth = (await PunchSource.ReadLine(stream, setup.Token)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                bool valid = auth.Length == 4 && auth[0] == "NXLAN1" && auth[1] == "AUTH" && auth[2].Length == 16 && auth[3].Length == 64;
                if (valid)
                {
                    foreach (char c in auth[2] + auth[3]) if (!char.IsAsciiHexDigit(c)) valid = false;
                }
                if (valid)
                {
                    var expected = SHA256.HashData(Encoding.ASCII.GetBytes(password + ":" + nonce + ":" + auth[2]));
                    valid = CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(auth[3]));
                }
                if (!valid) { await Line(stream, "NXLAN1 ERR AUTH", setup.Token); return; }
                lease = registry.TryAcquire("", Origin(client)) ?? throw new IOException("Remote viewer limit reached.");
                await Line(stream, "NXLAN1 OK", setup.Token);
            }
            await stream.WriteAsync(Encoding.ASCII.GetBytes("NxRemotePlay|03\0"), setup.Token);
            var request = new byte[16]; await stream.ReadExactlyAsync(request, setup.Token);
            bool handshake = BinaryPrimitives.ReadUInt32LittleEndian(request) == 0xAAAAAAAA && request[4] == '0' && request[5] == '3' &&
                (request[6] & 3) != 0 && (request[6] & ~3) == 0 && (request[7] & ~7) == 0 &&
                request[8] <= StreamInfo.MaxAudioBatching;
            // byte 9 carries the Android feature bits (delivery feedback, UDP video). The desktop implements
            // none of them and does not acknowledge them (response bytes 4..7 stay 0), so the phone falls back to plain
            // TCP media; rejecting a non-zero byte made every current Android build fail its desktop join with code 2.
            // Bytes 10..15 carry the console's connection ticket. The desktop never issues tickets and has already
            // checked the password (LAN) or the address (punched), so they are ignored: Android keeps the last ticket
            // it got from the server and sent it on later LAN joins, which this host used to refuse with code 2.
            var response = new byte[72];
            BinaryPrimitives.WriteUInt32LittleEndian(response, handshake ? 6u : 2u);
            if (!handshake) { await stream.WriteAsync(response, setup.Token); return; }
            lease ??= registry.TryAcquire("", Origin(client)) ?? throw new IOException("Remote viewer limit reached.");
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(ViewerName.AckOffset), ViewerName.Ack);
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(DeviceKey.AckOffset), DeviceKey.Ack);
            lease.KeyChallenge.CopyTo(response, DeviceKey.ChallengeOffset);
            // A viewer with a pad of its own may give its player place back ("Controller: Off"), as on a console host.
            if (lease.Slot >= 1) BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(PadRelease.AckOffset), PadRelease.Ack);
            // Byte 9: delivery feedback (0x10) and UDP video (0x20), exactly as the console negotiates them. Feedback is
            // acknowledged in response bytes 4..7; the UDP offer (bit63 | port<<32 | token) follows in bytes 8..15.
            if ((request[9] & FeedbackFeature) != 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), FeedbackAck);
                if ((request[9] & UdpmFeature) != 0 && udpm is not null && ((IPEndPoint)client.Client.RemoteEndPoint!).Address is var viewerAddress)
                {
                    udp = udpm.Offer(viewerAddress, out ulong offer);
                    if (udp is not null) BinaryPrimitives.WriteUInt64LittleEndian(response.AsSpan(8), offer);
                }
            }
            peer = new Peer(client, (request[6] & 1) != 0, (request[6] & 2) != 0, lease, capacity, lifetime.Token);
            peer.Udp = udp; udp = null; // owned by the peer from here on
            if (video is not null)
            {
                var link = peer.Link = video.Rates.Add("native", UdpmViewerPlace.IsPrivate(((IPEndPoint)client.Client.RemoteEndPoint!).Address));
                if (peer.Udp is { } place)
                {
                    place.Delay = report => link.OnDelayReport(report.ExcessMinUs, report.ExcessMaxUs, report.Nacks);
                    place.KeyframeAsked = () => video.Keyframe(link.Active);
                }
            }
            lease.OnKick = peer.Stop;
            var letGoPeer = peer;
            lease.LetGo = () => _ = LetGo(letGoPeer);
            lock (gate)
            {
                if (stopped || authorized is not null && !authorized()) throw new IOException("Remote viewer unavailable.");
                viewers.Add(peer);
            }
            KeyframeRequests.Request("native viewer joined");
            await stream.WriteAsync(response, setup.Token);
            var sending = Send(peer, stream, video);
            var receiving = Monitor(peer, stream);
            var watching = WatchInput(peer);
            await Task.WhenAny(sending, receiving, watching);
            peer.Stop();
            try { await Task.WhenAll(sending, receiving, watching); } catch (Exception) { }
        }
        catch (Exception) when (!System.Diagnostics.Debugger.IsAttached) { }
        finally
        {
            lock (gate) if (peer is not null) viewers.Remove(peer);
            peer?.Dispose(); udp?.Dispose(); client.Dispose();
            if (lease is not null) try { await lease.DisposeAsync(); } catch (Exception) { }
            pendingSlots.Release();
        }
    }
    async Task Monitor(Peer peer, Stream stream)
    {
        byte[] type = new byte[1];
        while (!peer.Cancel.IsCancellationRequested)
        {
            await stream.ReadExactlyAsync(type, peer.Cancel.Token);
            if (type[0] == FeedbackReportType)
            {
                // Delivery feedback (version 1, length 32): the desktop does not drive an encoder, so it is validated and dropped.
                byte[] report = new byte[FeedbackReportSize - 1];
                await stream.ReadExactlyAsync(report, peer.Cancel.Token);
                if (report[0] != 1 || report[1] != FeedbackReportSize) throw new IOException("Invalid native feedback report.");
                continue;
            }
            if (type[0] == ViewerName.PacketType)
            {
                // The viewer's own name (only sent after this host acknowledged the feature): one length byte, then UTF-8.
                await stream.ReadExactlyAsync(type, peer.Cancel.Token);
                if (type[0] > ViewerName.MaxBytes) throw new IOException("Invalid viewer name.");
                byte[] text = new byte[type[0]];
                await stream.ReadExactlyAsync(text, peer.Cancel.Token);
                peer.Lease.Name = ViewerName.Clean(Encoding.UTF8.GetString(text));
                continue;
            }
            if (type[0] == DeviceKey.PacketType)
            {
                // The viewer's device key, signed over this join's challenge (only sent after this host acknowledged keys).
                byte[] key = new byte[DeviceKey.PacketSize]; key[0] = type[0];
                await stream.ReadExactlyAsync(key.AsMemory(1), peer.Cancel.Token);
                if (DeviceKey.Verify(key, peer.Lease.KeyChallenge) is { } id) peer.Lease.ProveKey(id);
                continue;
            }
            // A forwarder with no controller target at all rejects input; a viewer who simply has no pad
            // of its own (limit of an older console) is view-only and its input is read and ignored.
            if (!peer.Input && !registry.CanControl) throw new IOException("No controller target is attached.");
            int length = type[0] == 2 ? 17 : type[0] <= 3 || type[0] == PadRelease.PacketType && peer.Lease.Slot >= 1 ? 5
                : throw new IOException("Invalid native input type.");
            byte[] packet = new byte[length]; packet[0] = type[0];
            await stream.ReadExactlyAsync(packet.AsMemory(1), peer.Cancel.Token);
            packet = Limit(peer.Lease, packet);
            if (peer.Controls is not null && !await peer.Controls.NativeInput(packet)) throw new IOException("Invalid native input packet.");
        }
    }
    // The host's switches for this viewer: a blocked pad or touch becomes a released one, a blocked HOME a released HOME.
    internal static byte[] Limit(ViewerLease lease, byte[] packet)
    {
        if (lease.BlocksControls && packet[0] == 2) return PunchController.Packet(0, 0, 0, 0, 0);
        if (lease.BlocksControls && packet[0] <= 1) return PunchController.TouchPacket(false, 0, 0);
        if (lease.BlocksHome && packet[0] == 3) return new byte[] { 3, 0, 0, 0, 0 };
        return packet;
    }
    // A switch was turned off while the viewer may be holding something: release it now (a native viewer sends only changes).
    static async Task LetGo(Peer peer)
    {
        if (peer.Controls is null || peer.Cancel.IsCancellationRequested) return;
        try
        {
            if (peer.Lease.BlocksControls)
            {
                await peer.Controls.NativeInput(PunchController.Packet(0, 0, 0, 0, 0));
                await peer.Controls.NativeInput(PunchController.TouchPacket(false, 0, 0));
            }
            if (peer.Lease.BlocksHome) await peer.Controls.NativeInput(new byte[] { 3, 0, 0, 0, 0 });
        }
        catch (Exception) { }
    }
    async Task WatchInput(Peer peer)
    {
        try
        {
            while (!peer.Cancel.IsCancellationRequested)
            {
                await Task.Delay(50, peer.Cancel.Token);
                if (authorized is not null && !authorized()) peer.Stop();
            }
        }
        finally { if (peer.Controls is not null) try { await peer.Controls.NativeDisconnected(); } catch (Exception) { } }
    }
    static async Task Send(Peer peer, Stream stream, ViewerVideo? video)
    {
        byte[] header = new byte[18];
        using var flowLog = OpenFlowLog();
        var sample = Stopwatch.StartNew();
        int maxPending = 0, packets = 0, videoPackets = 0, audioPackets = 0, screenshotPackets = 0;
        long payloadBytes = 0;
        double maxWriteMs = 0, maxInterSendMs = 0, maxVideoSendGapMs = 0;
        double maxVideoPublishGapMs = 0, maxVideoCaptureGapMs = 0, maxPublishToSendMs = 0;
        long previousSendStart = 0, previousVideoSendStart = 0, previousVideoPublish = 0;
        ulong previousVideoCapture = 0;
        await foreach (var entry in peer.Queue.ReadTimed(peer.Cancel.Token))
        {
            var packet = entry.Packet;
            try
            {
                MemoryMarshal.Write(header, in packet.Header);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(peer.Cancel.Token);
                // A short gameplay burst can pause delivery for over two seconds;
                // keep the bounded queue alive through that transient gap.
                deadline.CancelAfter(5000);
                long writeStart = Stopwatch.GetTimestamp();
                if (previousSendStart != 0)
                    maxInterSendMs = Math.Max(maxInterSendMs, Stopwatch.GetElapsedTime(previousSendStart, writeStart).TotalMilliseconds);
                previousSendStart = writeStart;
                bool realVideo = packet.Header.IsVideo && !packet.Header.IsScreenshot && !packet.Header.IsReplay;
                if (realVideo)
                {
                    if (previousVideoSendStart != 0)
                        maxVideoSendGapMs = Math.Max(maxVideoSendGapMs, Stopwatch.GetElapsedTime(previousVideoSendStart, writeStart).TotalMilliseconds);
                    previousVideoSendStart = writeStart;
                    if (previousVideoPublish != 0)
                        maxVideoPublishGapMs = Math.Max(maxVideoPublishGapMs, Stopwatch.GetElapsedTime(previousVideoPublish, entry.PublishedAt).TotalMilliseconds);
                    previousVideoPublish = entry.PublishedAt;
                    if (previousVideoCapture != 0 && packet.Header.Timestamp >= previousVideoCapture)
                        maxVideoCaptureGapMs = Math.Max(maxVideoCaptureGapMs, (packet.Header.Timestamp - previousVideoCapture) / 1000.0);
                    previousVideoCapture = packet.Header.Timestamp;
                    double waited = Stopwatch.GetElapsedTime(entry.PublishedAt, writeStart).TotalMilliseconds;
                    maxPublishToSendMs = Math.Max(maxPublishToSendMs, waited);
                    peer.Link?.OnQueueAge(waited);
                    videoPackets++;
                }
                else if (packet.Header.IsScreenshot) screenshotPackets++;
                else if (packet.Header.IsAudio) audioPackets++;
                // Video and audio leave together as UDPM frames once this viewer's UDP place is bound; everything else stays on TCP.
                uint pace = Pace(peer, video);
                if (!((packet.Header.IsVideo || packet.Header.IsAudio) && peer.Udp is { } udp && await SendMediaUdp(peer, udp, header, packet, pace, deadline.Token)))
                {
                    await stream.WriteAsync(header, deadline.Token);
                    await stream.WriteAsync(packet.Buffer.Memory, deadline.Token);
                }
                if (realVideo) peer.Link?.OnSent(header.Length + packet.Header.DataSize);
                double writeMs = Stopwatch.GetElapsedTime(writeStart).TotalMilliseconds;
                maxWriteMs = Math.Max(maxWriteMs, writeMs);
                maxPending = Math.Max(maxPending, peer.Queue.Pending);
                packets++;
                payloadBytes += packet.Header.DataSize;
                if (sample.ElapsedMilliseconds >= 1000)
                {
                    try
                    {
                        flowLog?.WriteLine($"{DateTime.UtcNow:O},{sample.ElapsedMilliseconds},{peer.Queue.Pending},{maxPending},{packets},{payloadBytes},{maxWriteMs:F2},{videoPackets},{audioPackets},{screenshotPackets},{maxInterSendMs:F2},{maxVideoSendGapMs:F2},{maxVideoPublishGapMs:F2},{maxVideoCaptureGapMs:F2},{maxPublishToSendMs:F2}");
                        flowLog?.Flush();
                    }
                    catch (IOException) { /* Diagnostics must never interrupt media. */ }
                    sample.Restart(); maxPending = packets = videoPackets = audioPackets = screenshotPackets = 0; payloadBytes = 0; maxWriteMs = maxInterSendMs = maxVideoSendGapMs = maxVideoPublishGapMs = maxVideoCaptureGapMs = maxPublishToSendMs = 0;
                }
            }
            finally { packet.Buffer?.Free(); }
        }
    }
    const uint PaceNormalBps = 20_000_000; // as the console: 2x the 10 Mbps target
    // UDP pacing: twice the rate of the stream this viewer receives (the console paces at twice its target), never below the
    // console's 20 Mbps: pacing a 3-6 Mbps copy at 6-12 Mbps held frames back 150-450 ms per second (0396/0400, was 2-15 ms),
    // which the viewer felt as added latency. Without per-viewer video, 20 Mbps. Keyframes go 2.25x faster.
    static uint Pace(Peer peer, ViewerVideo? video)
    {
        if (peer.Link is not { } link || video is null) return PaceNormalBps;
        return (uint)Math.Clamp(2L * link.StreamBps(video.Rates.ConsoleBps), PaceNormalBps, 120_000_000);
    }
    // True when the packet went out over UDP; false = send it over TCP (UDP place never bound within its window).
    static async Task<bool> SendMediaUdp(Peer peer, UdpmViewerPlace.Session udp, byte[] header, ReceivedPacket packet, uint pace, CancellationToken token)
    {
        if (!udp.IsBound && !await udp.WaitBound(token)) { peer.Udp = null; udp.Dispose(); return false; }
        if (!udp.Alive) throw new IOException("UDP media viewer went silent.");
        int size = header.Length + packet.Buffer.Memory.Length;
        byte[] wire = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
        try
        {
            header.CopyTo(wire, 0); packet.Buffer.Memory.CopyTo(wire.AsMemory(header.Length));
            bool audio = packet.Header.IsAudio;
            bool key = !audio && (packet.Header.IsScreenshot || IsKeyframe(wire.AsSpan(0, size)));
            if (!audio) udp.Sender.SetPace(key ? (uint)Math.Min(270_000_000L, pace * 9L / 4) : pace);
            long id = await udp.Sender.SendFrame(audio ? UdpmWire.TypeAudio : UdpmWire.TypeVideo, wire.AsMemory(0, size), (ulong)MonotonicClock.MicrosecondsNow,
                key ? UdpmWire.FlagKeyframe : (byte)0, token);
            if (id < 0) throw new IOException("UDP media send failed.");
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(wire); }
        return true;
    }
    // An IDR slice or SPS in the first 512 bytes of the payload (the hub injects SPS/PPS before IDRs), as UdpmVideo.c.
    static bool IsKeyframe(ReadOnlySpan<byte> wire)
    {
        if (wire.Length < 18) return false;
        var p = wire[18..]; int n = Math.Min(p.Length, 512);
        for (int i = 0; i + 3 < n; i++)
        {
            if (p[i] == 0 && p[i + 1] == 0 && p[i + 2] == 1)
            {
                int t = p[i + 3] & 0x1F;
                if (t == 5 || t == 7) return true;
                if (t == 1) return false;
            }
        }
        return false;
    }
    static StreamWriter? OpenFlowLog()
    {
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NX-Remote-Play", "Diagnostics");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, $"native-flow-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.csv");
            var writer = new StreamWriter(path);
            writer.WriteLine("utc,window_ms,pending_after_send,max_pending,packets,payload_bytes,max_write_ms,video_packets,audio_packets,screenshot_packets,max_inter_send_ms,max_video_send_gap_ms,max_video_publish_gap_ms,max_video_capture_gap_ms,max_publish_to_send_ms");
            return writer;
        }
        catch (Exception) { return null; }
    }
    // Borrowed buffer: called synchronously on the capture reader after replay expansion.
    // Peers are stopped after the walk over `viewers`: Stop cancels the peer's token, which can run its Handle clean-up inline on
    // this thread, and that clean-up removes the peer from `viewers` (the lock is re-entrant), ending the walk with an exception.
    internal void Publish(ReceivedPacket packet)
    {
        List<Peer>? stopping = null;
        lock (gate)
        {
            if (authorized is not null && !authorized()) stopping = new List<Peer>(viewers);
            else if (packet.Buffer is not null)
            {
                // A viewer on a lower-rate copy does not get the console's video (audio and HOME pictures still go to everyone)
                bool stream = packet.Header.IsVideo && !packet.Header.IsScreenshot;
                bool key = stream && ViewerTranscoder.IsKeyframe(packet.Buffer.Span);
                foreach (var peer in viewers)
                {
                    if (packet.Header.IsVideo && !peer.Video || packet.Header.IsAudio && !peer.Audio) continue;
                    if (stream && peer.Link is { } link && !link.Accept(0, key)) continue;
                    if (!peer.Queue.TryPublish(packet)) (stopping ??= new()).Add(peer);
                }
            }
        }
        if (stopping is not null) foreach (var peer in stopping) peer.Stop();
    }
    // A lower-rate copy's packet, for the viewers on that copy (or moving to it at this keyframe).
    internal void PublishCopy(uint source, ReceivedPacket packet, bool keyframe)
    {
        List<Peer>? stopping = null;
        lock (gate)
        {
            if (packet.Buffer is null || authorized is not null && !authorized()) return;
            foreach (var peer in viewers)
                if (peer.Video && peer.Link is { } link && link.Accept(source, keyframe) && !peer.Queue.TryPublish(packet)) (stopping ??= new()).Add(peer);
        }
        if (stopping is not null) foreach (var peer in stopping) peer.Stop();
    }
    internal void DisconnectViewer()
    {
        List<Peer> all; lock (gate) all = new List<Peer>(viewers);
        foreach (var peer in all) peer.Stop();
    }
    public async ValueTask DisposeAsync()
    {
        Task? accept;
        List<Peer> all;
        lock (gate) { if (stopped) return; stopped = true; lifetime.Cancel(); listener.Stop(); all = new List<Peer>(viewers); accept = accepting; }
        foreach (var peer in all) peer.Stop();
        if (accept is not null) await accept.ConfigureAwait(false);
        Task[] pending; lock (gate) pending = new List<Task>(handlers).ToArray();
        await Task.WhenAll(pending).ConfigureAwait(false);
        if (ownsRegistry) await registry.DisposeAsync();
        lifetime.Dispose(); pendingSlots.Dispose();
    }
}
