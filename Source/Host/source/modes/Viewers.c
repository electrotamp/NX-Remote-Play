#include <string.h>
#include <stdlib.h>
#include <stdatomic.h>
#include "Viewers.h"
#include "OpusAudio.h"
#include "pcm_accum.h"
#include "UdpmVideo.h"
#include "modes.h"
#include "ClientInput.h"
#include "proto.h"
#include "../core.h"
#include "../nxrp_video.h"
#include "../net/sockets.h"
#include "../net/delivery_control.h"
#include "../net/viewer_name.h"
#include "../net/device_id.h"
#include "../net/viewer_permissions.h"
#include "../net/device_key.h"
#include <mbedtls/ecdsa.h>

// Each viewer owns a queue fed directly by the video producer.

// Place 0 (the first viewer, the one that is there in every ordinary session) keeps a ring as large as the old
// single-viewer path had (768 KiB: a long cellular stall must not cost more resyncs than before); the extra places get
// 384 KiB each.
#define VIEWER_RING0_SIZE 0xC0000u
#define VIEWER_RINGN_SIZE 0x60000u
#define VIEWER_SEND_MAX (VbufSz + sizeof(PacketHeader)) // a complete capture AU plus its wire header
// Opus encodes on this stack, which needs far more room than sending does.
#define VIEWER_STACK_SIZE (0x16000 + LOGGING_STACK_BOOST)
#define VIEWER_STALE_NS (20ULL * 1000 * 1000 * 1000)

// ---- variable-size record FIFO (same algorithm as capture.c's g_vring, per viewer) ---------------------
typedef struct
{
    u32 size; // ring capacity in bytes
    u32 head, tail, used, count;
} VQ;

typedef struct
{
    const void *data;
    u32 size;
} Part;

#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Warray-bounds"
#pragma GCC diagnostic ignored "-Wstringop-overflow"
static void VqCopyIn(VQ *q, u8 *ring, const void *src, u32 n)
{
    const u8 *s = (const u8 *)src;
    const u32 t = q->tail % q->size;
    u32 first = q->size - t;
    if (first > n)
        first = n;
    memcpy(ring + t, s, first);
    if (n > first)
        memcpy(ring, s + first, n - first);
    q->tail = (q->tail + n) % q->size;
}

static void VqCopyOut(VQ *q, const u8 *ring, void *dst, u32 n)
{
    u8 *d = (u8 *)dst;
    const u32 h = q->head % q->size;
    u32 first = q->size - h;
    if (first > n)
        first = n;
    memcpy(d, ring + h, first);
    if (n > first)
        memcpy(d + first, ring, n - first);
    q->head = (q->head + n) % q->size;
}

static bool VqPush(VQ *q, u8 *ring, const Part *parts, int np, u32 wireLen)
{
    const u32 need = 4 + wireLen;
    if (need > q->size || q->size - q->used < need)
        return false;
    VqCopyIn(q, ring, &wireLen, 4);
    for (int i = 0; i < np; i++)
        VqCopyIn(q, ring, parts[i].data, parts[i].size);
    q->used += need;
    q->count++;
    return true;
}

static bool VqPop(VQ *q, const u8 *ring, u8 *dst, u32 *wireLen)
{
    if (q->count == 0)
        return false;
    u32 len = 0;
    VqCopyOut(q, ring, &len, 4);
    VqCopyOut(q, ring, dst, len);
    q->used -= 4 + len;
    q->count--;
    *wireLen = len;
    return true;
}

static void VqClear(VQ *q)
{
    q->head = q->tail = q->used = q->count = 0;
}

// Drops everything queued before the newest queued IDR (a decodable run: the IDR and the P-frames after it).

#pragma GCC diagnostic pop

// ---- viewers --------------------------------------------------------------------------------------------
struct Viewer
{
    int slot;
    ViewerKind kind;
    bool reserved;      // guarded by g_gate
    volatile bool kick; // a USB host took the console: end this session (set by Viewers_KickAll, cleared on reserve)
    bool punchPhase;    // guarded by g_gate: a punch attempt that is registering / waiting for its connector
    bool streaming;     // guarded by lock
    int socket;
    char name[VN_BUFFER_SIZE]; // guarded by g_gate: the name the viewer sent (empty when none)
    char deviceId[DI_HEX_SIZE]; // guarded by g_gate: the device ID it sent, as hex (empty when none)
    char keyId[DI_HEX_SIZE];    // guarded by g_gate: its device key's ID once it proved the key (empty when not)
    u8 challenge[DK_CHALLENGE_BYTES]; // the challenge its handshake answer carried (set before input starts)
    volatile bool trusted;      // guarded by g_gate (read without it on the input path): a trusted device
    // Permissions (guarded by g_gate; read without it on the input path, where a stale read lasts one packet).
    volatile bool noControls, noHome;
    // Input path only: how far held input was already let go because of a block (0 none, 1 neutral pad, 2 pad released)
    // and whether a held HOME was released.
    u8 padLetGo;
    bool homeLetGo;
    u64 attachTick;            // guarded by g_gate: when it started streaming
    u32 origin;                // guarded by g_gate: its network address (host byte order, 0 = unknown)

    Thread thread;
    bool threadStarted;

    Mutex lock; // guards the queue and streaming state
    CondVar cv;
    VQ q;
    bool needIdr, dropUntilIdr;

    bool wantAudio;
    int batching;
    u64 audioCursor;
    OpusAudio *opus; // set while this viewer takes Opus audio
    PcmAccum pcm;

    u8 inBuf[DK_PACKET_SIZE > VN_PACKET_MAX ? DK_PACKET_SIZE : VN_PACKET_MAX]; // the longest message: a device key
    bool deliveryFeedback;
    bool udpVideo; // guarded by lock;  feedback is consumed but not applied on UDP
    NqControl deliveryControl;
    u32 inHave;
    u64 lastKeys;

    // one queued AU plus the immutable packet currently being sent.
    // Ticket counters are protected by lock; input worker lifetime by atomics.
    u64 queuedTicket, sendingTicket, completedTicket, completedNs;
    atomic_bool inputRunning, inputAlive;
    Thread inputThread;
    bool inputStarted;
};

#include "../nxrp_host_budget.h"
static Viewer g_viewers[VIEWER_MAX];

u32 Viewers_VideoBudgetBps(void)
{
    u32 viewers = 0, audio = 0;
    for (int i = 0; i < VIEWER_MAX; ++i)
    {
        Viewer *v = &g_viewers[i];
        mutexLock(&v->lock);
        if (v->streaming)
        {
            ++viewers;
            if (v->wantAudio)
                ++audio;
        }
        mutexUnlock(&v->lock);
    }
    const u32 ceiling = NxrpHostVideoBudgetBps(viewers, audio);
    u32 target = ceiling;
    for (int i = 0; i < VIEWER_MAX; ++i)
    {
        Viewer *v = &g_viewers[i];
        mutexLock(&v->lock);
        if (v->streaming && (v->udpVideo || v->deliveryControl.target_bps))
        {
            const u32 limit = NqClamp(v->udpVideo ? UdpmVideo_TargetBps() : v->deliveryControl.target_bps, ceiling);
            if (limit < target)
                target = limit;
        }
        mutexUnlock(&v->lock);
    }
    return target;
}

static Mutex g_deliveryBudgetLock;
static NqBucket g_deliveryBucket;
static u32 g_deliveryWaiting;
static int g_deliveryLastSlot = -1;
static u32 DeliveryPayloadRate(void)
{
    const u32 video = Viewers_VideoBudgetBps();
    u32 viewers = 0, audio = 0;
    for (int i = 0; i < VIEWER_MAX; ++i)
    {
        Viewer *v = &g_viewers[i];
        mutexLock(&v->lock);
        if (v->streaming)
        {
            ++viewers;
            if (v->wantAudio)
                ++audio;
        }
        mutexUnlock(&v->lock);
    }
    const u64 rate = (u64)video * viewers + (u64)audio * 1536000u;
    return rate > 9000000u ? 9000000u : (u32)rate;
}
static u32 DeliveryReserve(void *context, u32 wanted)
{
    Viewer *v = context;
    const u32 rate = DeliveryPayloadRate();
    if (!rate)
        return 0;
    const u64 now = armTicksToNs(svcGetSystemTick()) / 1000;
    mutexLock(&g_deliveryBudgetLock);
    NqBucketUpdate(&g_deliveryBucket, now, rate);
    g_deliveryWaiting |= 1u << v->slot;
    int selected = -1;
    for (int n = 1; n <= VIEWER_MAX; ++n)
    {
        const int slot = (g_deliveryLastSlot + n) % VIEWER_MAX;
        if (g_deliveryWaiting & (1u << slot))
        {
            selected = slot;
            break;
        }
    }
    const u32 grant = selected == v->slot ? NqBucketGrant(&g_deliveryBucket, wanted) : 0;
    if (grant)
    {
        g_deliveryWaiting &= ~(1u << v->slot);
        g_deliveryLastSlot = v->slot;
    }
    mutexUnlock(&g_deliveryBudgetLock);
    return grant;
}
static void DeliveryRefund(void *context, u32 unused, u32 accepted)
{
    (void)context;
    mutexLock(&g_deliveryBudgetLock);
    NqBucketRefund(&g_deliveryBucket, unused, accepted);
    mutexUnlock(&g_deliveryBudgetLock);
}
void Viewers_EnableFeedback(Viewer *v, bool enabled, bool udp)
{
    mutexLock(&v->lock);
    v->deliveryFeedback = enabled;
    v->udpVideo = udp;
    NqReset(&v->deliveryControl);
    mutexUnlock(&v->lock);
}
static u8 g_ring0[VIEWER_RING0_SIZE];
static u8 g_ringN[VIEWER_MAX - 1][VIEWER_RINGN_SIZE];
static u8 *RingOf(int i)
{
    return i == 0 ? g_ring0 : g_ringN[i - 1];
}
static u32 RingSizeOf(int i)
{
    return i == 0 ? VIEWER_RING0_SIZE : VIEWER_RINGN_SIZE;
}
static u8 g_send[VIEWER_MAX][VIEWER_SEND_MAX];
static AudioPacket g_audio[VIEWER_MAX];
static u8 alignas(0x1000) g_stacks[VIEWER_MAX][VIEWER_STACK_SIZE];
static u8 alignas(0x1000) g_inputStacks[VIEWER_MAX][0x6000 + LOGGING_STACK_BOOST];

static Mutex g_gate;
static bool g_usbActive;
static const int g_max = VIEWER_MAX;
static bool g_inited;

static atomic_int g_streamingCount;
static volatile u64 g_lastFrameTick;
static u64 g_videoTicket, g_videoWaitTicket;
static u32 g_videoWaitMask;
static u64 g_videoResyncNs;

static int ViewerIndex(const Viewer *v)
{
    return (int)(v - g_viewers);
}

int Viewers_Slot(const Viewer *v)
{
    return v->slot;
}
Thread *Viewers_Thread(Viewer *v)
{
    return &v->thread;
}
void *Viewers_StackBase(Viewer *v)
{
    return g_stacks[ViewerIndex(v)];
}
u32 Viewers_StackSize(void)
{
    return VIEWER_STACK_SIZE;
}
bool Viewers_ThreadStarted(const Viewer *v)
{
    return v->threadStarted;
}
void Viewers_MarkThreadStarted(Viewer *v)
{
    v->threadStarted = true;
}
int Viewers_Max(void)
{
    return g_max;
}

// pace raw capture to the fastest active viewer. A frame already popped
// for TCP may still be sending; allow one successor, but do not encode a backlog
// that would then need repeated IDRs. Slower secondary viewers retain their
// independent capacity/IDR recovery. No viewer here means the separate raw TCP
// consumer owns pacing through the capture ring instead.
bool Viewers_VideoCanProduce(void)
{
    bool active = false;
    for (int i = 0; i < VIEWER_MAX; ++i)
    {
        Viewer *v = &g_viewers[i];
        mutexLock(&v->lock);
        const bool streaming = v->streaming;
        const bool ready = streaming && v->q.count == 0;
        mutexUnlock(&v->lock);
        if (ready)
            return true;
        active |= streaming;
    }
    return !active;
}

bool Viewers_VideoActive(void)
{
    return atomic_load(&g_streamingCount) != 0;
}

// Direct network . Existing wire header and in-band SPS/PPS are retained.
// There is no capture FIFO or hub hop for this route. Each viewer owns its copy;
// a slow secondary viewer cannot retain an encoder staging buffer indefinitely.
bool Viewers_VideoSubmit(const void *data, u32 size, u64 timestamp)
{
    const u64 ticket = ++g_videoTicket;
    u32 mask = 0;
    bool resync = false;
    const bool idr = CaptureVideoHasIdr(data, size);
    PacketHeader header = {.Magic = STREAM_PACKET_HEADER,
                           .DataSize = size,
                           .Timestamp = timestamp,
                           .MetaData = PacketMeta_Type_Video | PacketMeta_Content_Data | PacketMeta_Content_MultiNal,
                           .ReplaySlot = 0xFF};
    const Part parts[] = {{&header, sizeof(header)}, {data, size}};
    for (int i = 0; i < VIEWER_MAX; ++i)
    {
        Viewer *v = &g_viewers[i];
        mutexLock(&v->lock);
        if (!v->streaming)
        {
            mutexUnlock(&v->lock);
            continue;
        }
        if (v->q.count != 0)
        {
            // The primary is completion-paced. Only a lagging secondary should
            // reach this bound: never skip a reference then send a dependent P.
            VqClear(&v->q);
            v->queuedTicket = 0;
            v->dropUntilIdr = true;
            resync = true;
        }
        if ((v->needIdr || v->dropUntilIdr) && !idr)
        {
            mutexUnlock(&v->lock);
            continue;
        }
        if (VqPush(&v->q, RingOf(i), parts, 2, sizeof(header) + size))
        {
            v->queuedTicket = ticket;
            v->needIdr = v->dropUntilIdr = false;
            mask |= 1u << i;
            condvarWakeOne(&v->cv);
        }
        else
        {
            v->dropUntilIdr = true;
            resync = true;
        }
        mutexUnlock(&v->lock);
    }
    g_videoWaitTicket = ticket;
    g_videoWaitMask = mask;
    g_lastFrameTick = svcGetSystemTick();
    // Bound exceptional secondary resyncs; never reproduce the age-reset storm.
    const u64 now = armTicksToNs(svcGetSystemTick());
    if (resync && (!g_videoResyncNs || now - g_videoResyncNs >= 1000000000ULL))
    {
        g_videoResyncNs = now;
        NxrpVideo_RequestKeyframe();
    }
    return Viewers_VideoActive();
}

bool Viewers_VideoWaitDelivery(void)
{
    // One outstanding ticket, as upstream's one outstanding payload. Allow the
    // next raw capture/VIC/encode to overlap this send; don't wait before capture.
    for (;;)
    {
        bool pending = false;
        int winner = -1;
        u64 first = UINT64_MAX;
        for (int i = 0; i < VIEWER_MAX; ++i)
        {
            if (!(g_videoWaitMask & (1u << i)))
                continue;
            Viewer *v = &g_viewers[i];
            mutexLock(&v->lock);
            if (v->streaming && !v->kick)
            {
                if (v->completedTicket >= g_videoWaitTicket && v->completedNs < first)
                {
                    winner = i;
                    first = v->completedNs;
                }
                pending |= v->queuedTicket == g_videoWaitTicket || v->sendingTicket == g_videoWaitTicket;
            }
            mutexUnlock(&v->lock);
        }
        if (winner >= 0)
        {
            return true;
        }
        if (!pending)
            return Viewers_VideoActive(); // cohort left; next AU starts/rejoins on IDR
        if (!Viewers_VideoActive())
            return false;
        svcSleepThread(1000000ULL);
    }
}

// ---- offering frames -----------------------------------------------------------------------------------

bool Viewers_StreamStale(void)
{
    if (atomic_load(&g_streamingCount) == 0)
        return false;
    return armTicksToNs(svcGetSystemTick() - g_lastFrameTick) > VIEWER_STALE_NS;
}

// ---- input -----------------------------------------------------------------------------------------------
// touch input, tunneled over the SAME punched socket the video already flows over (client -> console
// direction). Two packet kinds (touch 5 bytes, controller 17 bytes), told apart by the first byte; HOME is the 5-byte
// system packet. Non-blocking: costs at most SocketRecv's own EAGAIN sleep when nothing is pending. Accumulates partial
// packets across calls since TCP may deliver them split up.
// drains EVERYTHING that has arrived, not one packet per call (a client sends a controller packet on every
// stick/button change, up to ~60/s; handling one per pass built a backlog and "stuck buttons"). Button changes are
// applied immediately and in order; consecutive stick-only changes are coalesced into the newest one. : state
// is per viewer and the controller packets drive this viewer's own virtual pad (its slot).
// Bytes the message at the start of the input buffer needs (0 = invalid). Until its first byte has arrived every message is
// read as the shortest one.
static void SetDeviceId(Viewer *v, const u8 *id);
static void CheckDeviceKey(Viewer *v, const u8 *packet);

static u32 InputWant(const Viewer *v)
{
    if (!v->inHave)
        return TOUCH_PACKET_SIZE;
    if (v->inBuf[0] == VN_PACKET_TYPE)
        return VnPacketSize(v->inBuf, v->inHave);
    if (v->inBuf[0] == DI_PACKET_TYPE)
        return DI_PACKET_SIZE;
    if (v->inBuf[0] == DK_PACKET_TYPE)
        return DK_PACKET_SIZE;
    return NqInputSize(v->inBuf[0], v->deliveryFeedback);
}

static bool PollInput(Viewer *v)
{
    u8 pendingCtrl[CTRL_PACKET_SIZE] = {0};
    bool havePending = false;
    bool alive = true;

    for (int budget = 0; budget < 256; budget++)
    {
        u32 want = InputWant(v);
        if (!want)
            return false;
        // A name message shorter than the first 5-byte read leaves the start of the next message in the buffer: it is
        // already there, so only read when the buffer does not hold a whole message yet.
        if (v->inHave < want)
        {
            s32 r = SocketTryRecv(v->socket, v->inBuf + v->inHave, want - v->inHave);
            if (r < 0)
            {
                v->inHave = 0;
                alive = false;
                break;
            }
            if (r == 0)
                break; // nothing more waiting

            v->inHave += (u32)r;
            want = InputWant(v);
            if (!want)
                return false;
        }
        if (v->inBuf[0] == NQ_TYPE && v->inHave >= 4 && (v->inBuf[1] != 1 || v->inBuf[2] != NQ_SIZE || v->inBuf[3]))
            return false;
        if (v->inHave < want)
            continue;
        if (v->inBuf[0] == VN_PACKET_TYPE)
        {
            Viewers_SetName(v, v->inBuf + 2, want - 2);
            v->inHave -= want;
            memmove(v->inBuf, v->inBuf + want, v->inHave);
            continue;
        }
        if (v->inBuf[0] == DI_PACKET_TYPE)
        {
            SetDeviceId(v, v->inBuf + 1);
            v->inHave -= want;
            memmove(v->inBuf, v->inBuf + want, v->inHave);
            continue;
        }
        if (v->inBuf[0] == DK_PACKET_TYPE)
        {
            CheckDeviceKey(v, v->inBuf);
            v->inHave -= want;
            memmove(v->inBuf, v->inBuf + want, v->inHave);
            continue;
        }
        if (v->inBuf[0] == NQ_TYPE)
        {
            NqReport report;
            if (!NqDecode(v->inBuf, v->inHave, &report))
                return false;
            // Compute the shared ceiling without recursively taking this viewer lock.
            u32 viewers = 0, audio = 0;
            for (int i = 0; i < VIEWER_MAX; ++i)
            {
                Viewer *other = &g_viewers[i];
                mutexLock(&other->lock);
                if (other->streaming)
                {
                    ++viewers;
                    if (other->wantAudio)
                        ++audio;
                }
                mutexUnlock(&other->lock);
            }
            const u32 ceiling = NxrpHostVideoBudgetBps(viewers, audio);
            const u64 now_us = armTicksToNs(svcGetSystemTick()) / 1000;
            mutexLock(&v->lock);
            const bool accepted = !v->udpVideo && NqApply(&v->deliveryControl, &report, now_us, ceiling);
            mutexUnlock(&v->lock);
            if (!accepted)
            {
                v->inHave = 0;
                continue;
            } // stale/replayed report is not a media failure
            v->inHave = 0;
            continue;
        }

        const u8 type = v->inBuf[0];
        const bool nroFront = !v->trusted && Viewers_NroFrontBlocking();
        const bool isHome = type == SYS_PACKET_TYPE;
        const bool isPad = type == CTRL_PACKET_TYPE || (want == TOUCH_PACKET_SIZE && type <= 1);
        if (!v->trusted && ((isPad && (v->noControls || nroFront)) || (isHome && (v->noHome || nroFront))))
        {
            // Not allowed now (Viewers screen permission, or the NRO is in front): read and dropped.
            v->inHave = 0;
            continue;
        }
        if (type == CTRL_PACKET_TYPE)
        {
            u64 keys;
            memcpy(&keys, v->inBuf + 1, 8);
            keys &= 0xFFFFull;
            if (keys != v->lastKeys)
            {
                // a button changed: apply this (and only this) state now, keeping order
                ClientInputApplySlot(v->slot, v->inBuf, CTRL_PACKET_SIZE);
                v->lastKeys = keys;
                havePending = false;
            }
            else
            {
                memcpy(pendingCtrl, v->inBuf, CTRL_PACKET_SIZE); // stick-only: keep just the newest
                havePending = true;
            }
        }
        else
            ClientInputApplySlot(v->slot, v->inBuf, TOUCH_PACKET_SIZE);
        v->inHave = 0;
    }

    if (havePending)
        ClientInputApplySlot(v->slot, pendingCtrl, CTRL_PACKET_SIZE);
    return alive;
}

bool Viewers_ServiceInput(Viewer *v)
{
    if (v->kick)
        return false;
    {
        // A block that just started lets go of what this viewer still holds: Controls off frees its player place (like
        // Controller: Off on the viewer), the NRO in front only centres the pad so player places stay as they are.
        // A trusted device is never blocked.
        const bool trusted = v->trusted;
        const bool nroFront = !trusted && Viewers_NroFrontBlocking();
        const u8 padWant = trusted ? 0 : v->noControls ? 2 : nroFront ? 1 : 0;
        if (padWant > v->padLetGo)
            ClientInputLetGo(v->slot, padWant, false);
        v->padLetGo = padWant;
        const bool homeWant = !trusted && (v->noHome || nroFront);
        if (homeWant && !v->homeLetGo)
            ClientInputLetGo(v->slot, 0, true);
        v->homeLetGo = homeWant;
    }
    if (!PollInput(v))
        return false;
    ClientInputService();
    return true;
}

// Called from inside the socket send helper when a send is backed up: services the owning viewer's input so neither stalls for
// the duration of a multi-second frame, and reports peer closure. Any other socket is not a viewer's: nothing to do.
static bool ViewerSendHook(int socket)
{
    for (int i = 0; i < VIEWER_MAX; i++)
    {
        Viewer *v = &g_viewers[i];
        if (v->streaming && v->socket == socket)
            return Viewers_ServiceInput(v);
    }
    return true;
}

static void NxrpInputThread(void *arg)
{
    Viewer *v = arg;
    while (atomic_load(&v->inputRunning))
    {
        if (!Viewers_ServiceInput(v))
        {
            atomic_store(&v->inputAlive, false);
            break;
        }
        svcSleepThread(2000000ULL);
    }
}

bool Viewers_VideoStartInput(Viewer *v)
{
    atomic_store(&v->inputAlive, true);
    atomic_store(&v->inputRunning, true);
    const Result rc = threadCreate(&v->inputThread, NxrpInputThread, v, g_inputStacks[ViewerIndex(v)],
                                   sizeof(g_inputStacks[0]), 0x2C, 3);
    if (R_FAILED(rc))
    {
        atomic_store(&v->inputRunning, false);
        return false;
    }
    const Result start = threadStart(&v->inputThread);
    if (R_FAILED(start))
    {
        threadClose(&v->inputThread);
        atomic_store(&v->inputRunning, false);
        return false;
    }
    v->inputStarted = true;
    return true;
}

static bool NxrpSendAlive(void *arg)
{
    Viewer *v = arg;
    return !v->kick && atomic_load(&v->inputAlive);
}

bool Viewers_VideoInputAlive(Viewer *v)
{
    return NxrpSendAlive(v);
}

bool Viewers_VideoSend(Viewer *v, const void *wire, u32 size, bool video)
{
    const u64 start = armTicksToNs(svcGetSystemTick());
    const SocketMediaBudget budget = {DeliveryReserve, DeliveryRefund};
    u64 pacingNs = 0;
    const bool ok = SocketSendMediaPaced(v->socket, wire, size, NxrpSendAlive, v, &budget, &pacingNs);
    mutexLock(&g_deliveryBudgetLock);
    g_deliveryWaiting &= ~(1u << v->slot);
    mutexUnlock(&g_deliveryBudgetLock);
    const u64 end = armTicksToNs(svcGetSystemTick());
    // Real transport work only: deliberate pacing must not trigger congestion.
    const u64 elapsed = end - start;
    const u64 transport_us = (elapsed > pacingNs ? elapsed - pacingNs : 0) / 1000;
    u32 viewers = 0, audio = 0;
    for (int i = 0; i < VIEWER_MAX; ++i)
    {
        Viewer *other = &g_viewers[i];
        mutexLock(&other->lock);
        if (other->streaming)
        {
            ++viewers;
            if (other->wantAudio)
                ++audio;
        }
        mutexUnlock(&other->lock);
    }
    const u32 ceiling = NxrpHostVideoBudgetBps(viewers, audio);
    mutexLock(&v->lock);
    if (!v->udpVideo)
        NqLocal(&v->deliveryControl, end / 1000, transport_us > UINT32_MAX ? UINT32_MAX : (u32)transport_us, ceiling);
    if (video)
    {
        if (ok)
        {
            v->completedTicket = v->sendingTicket;
            v->completedNs = end;
        }
        v->sendingTicket = 0;
    }
    mutexUnlock(&v->lock);
    return ok;
}

bool Viewers_VideoSendUdp(Viewer *v, const void *wire, u32 size)
{
    u64 pacingNs = 0;
    // UDP media bypasses the shared TCP token ledger; it is paced by the UDPM sender itself.
    const bool ok = UdpmVideo_Send((const u8 *)wire, size, &pacingNs);
    const u64 end = armTicksToNs(svcGetSystemTick());
    mutexLock(&v->lock);
    if (ok)
    {
        v->completedTicket = v->sendingTicket;
        v->completedNs = end;
    }
    v->sendingTicket = 0;
    mutexUnlock(&v->lock);
    return ok;
}

// ---- places ------------------------------------------------------------------------------------------------
void Viewers_Init(void)
{
    if (g_inited)
        return;
    g_inited = true;
    NqBucketInit(&g_deliveryBucket, armTicksToNs(svcGetSystemTick()) / 1000, 9000000u);
    g_deliveryWaiting = 0;
    g_deliveryLastSlot = -1;
    for (int i = 0; i < VIEWER_MAX; i++)
    {
        g_viewers[i].slot = i;
        g_viewers[i].socket = SOCKET_INVALID;
        g_viewers[i].q.size = RingSizeOf(i);
    }
    SocketSendReadableHook = ViewerSendHook;
}

static void LoadPermissions(FsFileSystem *sd);
static void LoadTrusted(FsFileSystem *sd);

void Viewers_LoadConfig(FsFileSystem *sd)
{
    Viewers_Init();
    LoadPermissions(sd);
    LoadTrusted(sd);
}

bool Viewers_UsbTryAcquire(void)
{
    Viewers_Init();
    mutexLock(&g_gate);
    bool ok = !g_usbActive;
    for (int i = 0; i < VIEWER_MAX && ok; i++)
        if (g_viewers[i].reserved)
            ok = false;
    if (ok)
        g_usbActive = true;
    mutexUnlock(&g_gate);
    return ok;
}

void Viewers_UsbRelease(void)
{
    mutexLock(&g_gate);
    g_usbActive = false;
    mutexUnlock(&g_gate);
}

void Viewers_KickAll(void)
{
    mutexLock(&g_gate);
    for (int i = 0; i < VIEWER_MAX; i++)
        if (g_viewers[i].reserved)
            g_viewers[i].kick = true;
    mutexUnlock(&g_gate);
}

Viewer *Viewers_Reserve(ViewerKind kind)
{
    Viewers_Init();
    Viewer *found = NULL;
    mutexLock(&g_gate);
    int used = 0;
    bool punching = false;
    for (int i = 0; i < VIEWER_MAX; i++)
    {
        if (g_viewers[i].reserved)
            used++;
        if (g_viewers[i].punchPhase)
            punching = true;
    }
    if (!g_usbActive && used < g_max && !(kind == ViewerKind_Punch && punching))
    {
        for (int i = 0; i < VIEWER_MAX; i++)
        {
            if (!g_viewers[i].reserved)
            {
                found = &g_viewers[i];
                found->reserved = true;
                found->kick = false;
                found->kind = kind;
                found->punchPhase = (kind == ViewerKind_Punch);
                found->streaming = false;
                break;
            }
        }
    }
    mutexUnlock(&g_gate);
    return found;
}

void Viewers_PunchPhaseDone(Viewer *v)
{
    mutexLock(&g_gate);
    v->punchPhase = false;
    mutexUnlock(&g_gate);
}

bool Viewers_PunchWaiting(void)
{
    bool waiting = false;
    mutexLock(&g_gate);
    for (int i = 0; i < VIEWER_MAX; i++)
        if (g_viewers[i].punchPhase)
            waiting = true;
    mutexUnlock(&g_gate);
    return waiting;
}

int Viewers_Count(void)
{
    int used = 0;
    mutexLock(&g_gate);
    for (int i = 0; i < VIEWER_MAX; i++)
        if (g_viewers[i].reserved)
            used++;
    mutexUnlock(&g_gate);
    return used;
}

// ---- names, who is connected, kick -----------------------------------------------------------------------
// Addresses that were kicked recently; checked before a new connection's handshake is answered.
#define KICK_MEMORY 6
static struct
{
    u32 ip;
    u64 untilNs;
} g_kicked[KICK_MEMORY]; // guarded by g_gate

static u64 NowNs(void)
{
    return armTicksToNs(svcGetSystemTick());
}

// The address (host byte order) on the other end of this connection, 0 when it cannot be read.
static u32 OriginOf(int socket)
{
    struct sockaddr_in peer = {0};
    socklen_t length = sizeof(peer);
    return bsdGetPeerName(socket, (struct sockaddr *)&peer, &length) == 0 ? ntohl(peer.sin_addr.s_addr) : 0;
}

// ---- permissions (net/viewer_permissions.h) --------------------------------------------------------------
#define PERMISSIONS_PATH "/config/nxremoteplay/viewer_permissions.txt"
static FsFileSystem *g_sd;
static VpTable g_permissions; // guarded by g_gate

static void LoadPermissions(FsFileSystem *sd)
{
    g_sd = sd;
    FsFile file;
    if (sd == NULL || R_FAILED(fsFsOpenFile(sd, PERMISSIONS_PATH, FsOpenMode_Read, &file)))
        return;
    static char text[VP_FILE_MAX];
    u64 got = 0;
    const Result rc = fsFileRead(&file, 0, text, sizeof(text), FsReadOption_None, &got);
    fsFileClose(&file);
    if (R_FAILED(rc))
        return;
    mutexLock(&g_gate);
    VpParse(&g_permissions, text, (u32)got);
    mutexUnlock(&g_gate);
}

// g_gate must NOT be held (file I/O).
static void SavePermissions(void)
{
    if (!g_sd)
        return;
    static char text[VP_FILE_MAX];
    mutexLock(&g_gate);
    const u32 n = VpFormat(&g_permissions, text);
    mutexUnlock(&g_gate);
    fsFsDeleteFile(g_sd, PERMISSIONS_PATH);
    if (R_FAILED(fsFsCreateFile(g_sd, PERMISSIONS_PATH, n, 0)))
        return;
    FsFile file;
    if (R_FAILED(fsFsOpenFile(g_sd, PERMISSIONS_PATH, FsOpenMode_Write, &file)))
        return;
    if (n)
        fsFileWrite(&file, 0, text, n, FsWriteOption_Flush);
    fsFileClose(&file);
}

// g_gate must be held. Applies the remembered permissions for this viewer's key (device ID, else name).
static void ApplyRememberedLocked(Viewer *v)
{
    char key[VP_KEY_SIZE];
    VpKey(key, v->deviceId, v->name);
    const VpEntry *e = VpFind(&g_permissions, key);
    if (e)
    {
        v->noControls = !e->controls;
        v->noHome = !e->home;
    }
}

static TdTable g_trusted; // guarded by g_gate
static void SaveTrusted(void);

void Viewers_SetName(Viewer *v, const u8 *name, u32 length)
{
    char clean[VN_BUFFER_SIZE];
    VnClean(clean, name, length);
    mutexLock(&g_gate);
    memcpy(v->name, clean, sizeof(v->name));
    ApplyRememberedLocked(v);
    // a trusted device is listed under the name it last joined with
    const bool renamed = v->trusted && v->keyId[0] && TdRename(&g_trusted, v->keyId, v->name);
    mutexUnlock(&g_gate);
    if (renamed)
        SaveTrusted();
}

static void SetDeviceId(Viewer *v, const u8 *id)
{
    if (!DiValid(id))
        return;
    mutexLock(&g_gate);
    DiToHex(v->deviceId, id);
    ApplyRememberedLocked(v);
    mutexUnlock(&g_gate);
}

bool Viewers_SetPermissions(int slot, u32 flags)
{
    if (slot < 0 || slot >= VIEWER_MAX)
        return false;
    Viewer *v = &g_viewers[slot];
    mutexLock(&v->lock);
    const bool streaming = v->streaming;
    mutexUnlock(&v->lock);
    if (!streaming)
        return false;
    mutexLock(&g_gate);
    v->noControls = (flags & VIEWER_FLAG_NO_CONTROLS) != 0;
    v->noHome = (flags & VIEWER_FLAG_NO_HOME) != 0;
    char key[VP_KEY_SIZE];
    VpKey(key, v->deviceId, v->name);
    const bool changed = VpSet(&g_permissions, key, !v->noControls, !v->noHome);
    mutexUnlock(&g_gate);
    if (changed)
        SavePermissions();
    return true;
}

// ---- device keys and trusted devices (net/device_key.h) ------------------------------------------------------------
#define TRUSTED_PATH "/config/nxremoteplay/trusted_devices.txt"

static void LoadTrusted(FsFileSystem *sd)
{
    FsFile file;
    if (sd == NULL || R_FAILED(fsFsOpenFile(sd, TRUSTED_PATH, FsOpenMode_Read, &file)))
        return;
    static char text[TD_FILE_MAX];
    u64 got = 0;
    const Result rc = fsFileRead(&file, 0, text, sizeof(text), FsReadOption_None, &got);
    fsFileClose(&file);
    if (R_FAILED(rc))
        return;
    mutexLock(&g_gate);
    TdParse(&g_trusted, text, (u32)got);
    mutexUnlock(&g_gate);
}

// g_gate must NOT be held (file I/O).
static void SaveTrusted(void)
{
    if (!g_sd)
        return;
    static char text[TD_FILE_MAX];
    mutexLock(&g_gate);
    const u32 n = TdFormat(&g_trusted, text);
    mutexUnlock(&g_gate);
    fsFsDeleteFile(g_sd, TRUSTED_PATH);
    if (!n || R_FAILED(fsFsCreateFile(g_sd, TRUSTED_PATH, n, 0)))
        return;
    FsFile file;
    if (R_FAILED(fsFsOpenFile(g_sd, TRUSTED_PATH, FsOpenMode_Write, &file)))
        return;
    fsFileWrite(&file, 0, text, n, FsWriteOption_Flush);
    fsFileClose(&file);
}

void Viewers_SetChallenge(Viewer *v, const u8 *challenge)
{
    memcpy(v->challenge, challenge, DK_CHALLENGE_BYTES);
}

// True when signature (r||s) is a valid P-256 signature by publicKey (uncompressed point) over the message.
static bool VerifyKey(const u8 *publicKey, const u8 *signature, const u8 *message, u32 length)
{
    u8 digest[32];
    sha256CalculateHash(digest, message, length);
    mbedtls_ecp_group group;
    mbedtls_ecp_point q;
    mbedtls_mpi r, s;
    mbedtls_ecp_group_init(&group);
    mbedtls_ecp_point_init(&q);
    mbedtls_mpi_init(&r);
    mbedtls_mpi_init(&s);
    const bool ok = mbedtls_ecp_group_load(&group, MBEDTLS_ECP_DP_SECP256R1) == 0 &&
                    mbedtls_ecp_point_read_binary(&group, &q, publicKey, DK_PUBLIC_BYTES) == 0 &&
                    mbedtls_ecp_check_pubkey(&group, &q) == 0 && mbedtls_mpi_read_binary(&r, signature, 32) == 0 &&
                    mbedtls_mpi_read_binary(&s, signature + 32, 32) == 0 &&
                    mbedtls_ecdsa_verify(&group, digest, sizeof(digest), &q, &r, &s) == 0;
    mbedtls_mpi_free(&s);
    mbedtls_mpi_free(&r);
    mbedtls_ecp_point_free(&q);
    mbedtls_ecp_group_free(&group);
    return ok;
}

static void CheckDeviceKey(Viewer *v, const u8 *packet)
{
    u8 message[DK_MESSAGE_BYTES];
    DkMessage(message, v->challenge);
    if (!VerifyKey(packet + 1, packet + 1 + DK_PUBLIC_BYTES, message, sizeof(message)))
    {
        return;
    }
    u8 hash[32];
    sha256CalculateHash(hash, packet + 1, DK_PUBLIC_BYTES);
    mutexLock(&g_gate);
    DiToHex(v->keyId, hash);
    // A viewer without a separate device ID (the phone) is remembered by its key for Controls/HOME too.
    if (!v->deviceId[0])
    {
        memcpy(v->deviceId, v->keyId, sizeof(v->deviceId));
        ApplyRememberedLocked(v);
    }
    v->trusted = TdFind(&g_trusted, v->keyId) >= 0;
    const bool trusted = v->trusted;
    const bool renamed = trusted && TdRename(&g_trusted, v->keyId, v->name);
    mutexUnlock(&g_gate);
    if (renamed)
        SaveTrusted();
}

bool Viewers_SetTrusted(int slot, bool on)
{
    if (slot < 0 || slot >= VIEWER_MAX)
        return false;
    Viewer *v = &g_viewers[slot];
    mutexLock(&v->lock);
    const bool streaming = v->streaming;
    mutexUnlock(&v->lock);
    if (!streaming)
        return false;
    mutexLock(&g_gate);
    if (!v->keyId[0])
    {
        mutexUnlock(&g_gate);
        return false;
    }
    bool changed;
    if (on)
        changed = TdAdd(&g_trusted, v->keyId, v->name) != 0;
    else
    {
        const int at = TdFind(&g_trusted, v->keyId);
        changed = at >= 0;
        if (changed)
            TdRemoveAt(&g_trusted, at);
    }
    v->trusted = on;
    mutexUnlock(&g_gate);
    if (changed)
        SaveTrusted();
    return true;
}

void Viewers_TrustedInfo(u32 index, TrustedInfo *out)
{
    memset(out, 0, sizeof(*out));
    mutexLock(&g_gate);
    if (index < (u32)g_trusted.count)
    {
        out->present = 1;
        memcpy(out->key, g_trusted.e[index].key, sizeof(out->key));
        strncpy(out->name, g_trusted.e[index].name, sizeof(out->name) - 1);
    }
    mutexUnlock(&g_gate);
}

bool Viewers_ForgetTrusted(const char *key)
{
    mutexLock(&g_gate);
    const int at = TdFind(&g_trusted, key);
    if (at >= 0)
    {
        TdRemoveAt(&g_trusted, at);
        for (int i = 0; i < VIEWER_MAX; i++)
            if (strcmp(g_viewers[i].keyId, key) == 0)
                g_viewers[i].trusted = false;
    }
    mutexUnlock(&g_gate);
    if (at < 0)
        return false;
    SaveTrusted();
    return true;
}

// ---- the NRO in front: no remote input -----------------------------------------------------------------------------
#define NRO_FRONT_TIMEOUT_NS (3ULL * 1000 * 1000 * 1000)
static _Atomic u64 g_nroFrontTick; // last CMD_NRO_FRONT with the NRO in focus, 0 = not in front

void Viewers_NroFront(bool front)
{
    atomic_store(&g_nroFrontTick, front ? svcGetSystemTick() : 0);
}

bool Viewers_NroFrontBlocking(void)
{
    const u64 tick = atomic_load(&g_nroFrontTick);
    return tick && armTicksToNs(svcGetSystemTick() - tick) < NRO_FRONT_TIMEOUT_NS;
}

void Viewers_Info(int slot, ViewerInfo *out)
{
    memset(out, 0, sizeof(*out));
    if (slot < 0 || slot >= VIEWER_MAX)
        return;
    Viewer *v = &g_viewers[slot];
    mutexLock(&v->lock);
    const bool streaming = v->streaming;
    mutexUnlock(&v->lock);
    if (!streaming)
        return;
    mutexLock(&g_gate);
    out->present = 1;
    out->slot = slot;
    out->kind = v->kind == ViewerKind_Lan ? ViewerInfoKind_Local : ViewerInfoKind_Remote;
    out->seconds = (u32)((NowNs() - v->attachTick) / 1000000000ULL);
    memcpy(out->name, v->name, sizeof(out->name));
    out->flags = VIEWER_FLAG_SUPPORTED | (v->noControls ? VIEWER_FLAG_NO_CONTROLS : 0) |
                 (v->noHome ? VIEWER_FLAG_NO_HOME : 0) | (v->deviceId[0] ? VIEWER_FLAG_HAS_DEVICE_ID : 0) |
                 (v->keyId[0] ? VIEWER_FLAG_HAS_KEY : 0) | (v->trusted ? VIEWER_FLAG_TRUSTED : 0);
    mutexUnlock(&g_gate);
}

bool Viewers_Kick(int slot)
{
    if (slot < 0 || slot >= VIEWER_MAX)
        return false;
    Viewer *v = &g_viewers[slot];
    mutexLock(&v->lock);
    const bool streaming = v->streaming;
    mutexUnlock(&v->lock);
    if (!streaming)
        return false;
    mutexLock(&g_gate);
    const u64 now = NowNs();
    if (v->origin)
    {
        int use = 0;
        for (int i = 0; i < KICK_MEMORY; i++)
        {
            if (g_kicked[i].ip == v->origin)
            {
                use = i; // the same address again: extend its entry
                break;
            }
            if (g_kicked[i].untilNs < g_kicked[use].untilNs)
                use = i; // otherwise replace the entry that expires first
        }
        g_kicked[use].ip = v->origin;
        g_kicked[use].untilNs = now + (u64)KICK_COOLDOWN_SECONDS * 1000000000ULL;
    }
    v->kick = true;
    mutexUnlock(&g_gate);
    return true;
}

bool Viewers_OriginRefused(int socket)
{
    const u32 ip = OriginOf(socket);
    if (!ip)
        return false;
    bool refused = false;
    mutexLock(&g_gate);
    const u64 now = NowNs();
    for (int i = 0; i < KICK_MEMORY; i++)
        if (g_kicked[i].ip == ip && g_kicked[i].untilNs > now)
            refused = true;
    mutexUnlock(&g_gate);
    return refused;
}

void Viewers_Attach(Viewer *v, int socket, bool wantAudio, int audioBatching, bool opusAudio)
{
    const int index = ViewerIndex(v);

    v->socket = socket;
    v->wantAudio = wantAudio;
    v->batching = audioBatching;
    v->audioCursor = CaptureAudioCursorNow();
    OpusAudio_Destroy(v->opus);
    v->opus = NULL;
    PcmAccumReset(&v->pcm);
    if (wantAudio && opusAudio)
    {
        v->opus = OpusAudio_Create();
    }
    v->inHave = 0;
    v->deliveryFeedback = false;
    v->udpVideo = false;
    NqReset(&v->deliveryControl);
    v->lastKeys = 0;
    memset(&g_audio[index], 0, sizeof(g_audio[index]));

    mutexLock(&g_gate);
    v->name[0] = 0;
    v->deviceId[0] = 0;
    v->keyId[0] = 0;
    v->trusted = false;
    v->noControls = v->noHome = false;
    v->padLetGo = 0;
    v->homeLetGo = false;
    v->attachTick = NowNs();
    v->origin = OriginOf(socket);
    mutexUnlock(&g_gate);

    mutexLock(&v->lock);
    VqClear(&v->q);
    v->needIdr = true;
    v->dropUntilIdr = false;
    v->queuedTicket = v->sendingTicket = v->completedTicket = v->completedNs = 0;
    v->streaming = true;
    mutexUnlock(&v->lock);

    atomic_fetch_add(&g_streamingCount, 1);
    {
        g_lastFrameTick = svcGetSystemTick();
        NxrpVideo_RequestKeyframe();
    }
}

void Viewers_Detach(Viewer *v)
{
    // Stop/join the sole reader before the socket or controller slot is released.
    if (v->inputStarted)
    {
        atomic_store(&v->inputRunning, false);
        JoinThread(&v->inputThread);
        v->inputStarted = false;
    }
    mutexLock(&v->lock);
    const bool was = v->streaming;
    v->streaming = false;
    v->deliveryFeedback = false;
    v->udpVideo = false;
    NqReset(&v->deliveryControl);
    VqClear(&v->q);
    v->queuedTicket = v->sendingTicket = 0;
    mutexUnlock(&v->lock);
    if (was)
    {
        atomic_fetch_sub(&g_streamingCount, 1);
    }
    v->socket = SOCKET_INVALID;
    OpusAudio_Destroy(v->opus);
    v->opus = NULL;
    if (was)
        ClientInputReleaseSlot(v->slot); // its pad and HOME (and the touchscreen if it held it)
}

void Viewers_Release(Viewer *v)
{
    Viewers_Detach(v);
    mutexLock(&g_gate);
    v->reserved = false;
    v->punchPhase = false;
    mutexUnlock(&g_gate);
}

bool Viewers_NextVideo(Viewer *v, const u8 **wire, u32 *wireSize, u32 waitMs)
{
    const int index = ViewerIndex(v);
    mutexLock(&v->lock);
    if (v->q.count == 0 && waitMs != 0)
        condvarWaitTimeout(&v->cv, &v->lock, (u64)waitMs * 1000000ULL);
    u32 len = 0;
    const bool ok = VqPop(&v->q, RingOf(index), g_send[index], &len);
    if ((ok))
    {
        v->sendingTicket = v->queuedTicket;
        v->queuedTicket = 0;
    }
    mutexUnlock(&v->lock);
    if (!ok)
        return false;
    *wire = g_send[index];
    *wireSize = len;
    return true;
}

bool Viewers_NextAudio(Viewer *v, const u8 **wire, u32 *wireSize)
{
    if (!v->wantAudio)
        return false;
    AudioPacket *pkt = &g_audio[ViewerIndex(v)];
    if (v->opus)
    {
        // Gather ring chunks until a whole 20 ms frame is there, then send it as one Opus packet.
        while (!PcmAccumHasFrame(&v->pcm))
        {
            if (!CaptureTryReadAudioFor(&v->audioCursor, v->batching, pkt))
                return false;
            PcmAccumAdd(&v->pcm, pkt->Data, pkt->Header.DataSize);
            pkt->Header.DataSize = 0;
        }
        const u64 timestamp = pkt->Header.Timestamp;
        UdpmVideo_NoteAudioPcm(PcmAccumFrame(&v->pcm), PCM_FRAME_BYTES);
        const u32 n = OpusAudio_Encode(v->opus, PcmAccumFrame(&v->pcm), pkt->Data, 1275u);
        PcmAccumPop(&v->pcm);
        if (!n)
            return false;
        pkt->Header.Magic = STREAM_PACKET_HEADER;
        pkt->Header.MetaData = PacketMeta_Type_Audio | PacketMeta_Content_Data | PacketMeta_Audio_Opus;
        pkt->Header.ReplaySlot = 0xFF;
        pkt->Header.DataSize = n;
        pkt->Header.Timestamp = timestamp;
        *wire = (const u8 *)pkt;
        *wireSize = sizeof(PacketHeader) + n;
        return true;
    }
    if (!CaptureTryReadAudioFor(&v->audioCursor, v->batching, pkt))
        return false;
    *wire = (const u8 *)pkt;
    *wireSize = sizeof(PacketHeader) + pkt->Header.DataSize;
    return true;
}
