// SPDX-License-Identifier: GPL-2.0-only
// Adapted from hardware capture's validated Default-display source, not its encoder.
// These are raw pixels obtained THROUGH caps:sc, not direct framebuffer reads.
#include "core.h"
#include "nxrp_source.h"
#include "modes/UdpmVideo.h"
#include <stdatomic.h>
#include <string.h>
#include <stdlib.h>

enum
{
    FrameBytes = 1280 * 720 * 4
};
static atomic_bool gateBusy;
static bool gateHealthy = true;
static bool sourceFailed;
static u32 frames, budgetFrames;
static u64 totalCaptureNs, totalOpenNs, totalReadNs, totalGateNs;
// init, install, open, IPC read, CPU copy, close, restore, exit/free
static u32 stageMaxUs[8], slowFrames, slowLogged;

bool NxrpGateBusy(void)
{
    return atomic_load_explicit(&gateBusy, memory_order_acquire);
}
u32 NxrpSourceState(void)
{
    return (!gateHealthy ? 2u : 0u) | (sourceFailed ? 4u : 0u);
}
bool NxrpSourceDone(void)
{
    return NxrpSourceState() != 0;
}
void NxrpSourceReset(void)
{
    // A failed restore is never cleared by reconnecting. Reboot/recovery required.
    if (!gateHealthy)
        return;
    sourceFailed = false;
    frames = budgetFrames = 0;
    memset(stageMaxUs, 0, sizeof(stageMaxUs));
    slowFrames = slowLogged = 0;
    totalCaptureNs = totalOpenNs = totalReadNs = totalGateNs = 0;
}

// vi's composition gate: a one-byte accessor (ldrb w0,[x0,#1]; ret) that is
// forced to return 1 while the raw screenshot stream is open. It is located by
// its code plus the function that follows it, not by a firmware-specific
// offset, and only a single exact match in vi's main code is accepted.
static const u32 gateOriginal[2] = {0x39400400, 0xD65F03C0};
static const u32 gateEnabled[2] = {0x52800020, 0xD65F03C0};
static const u32 gateFollowing[5] = {0xb9400c08, 0x72001c3f, 0x52800069, 0x1a880120, 0xd65f03c0};
enum
{
    GateWords = 10 // accessor, up to three alignment words, following function
};
static bool gateSearched;
static u64 gateOffset, gateMapSize;

static bool GateMatches(const u32 *words, const u32 *head)
{
    if (words[0] != head[0] || words[1] != head[1])
        return false;
    u32 pad = 0;
    while (pad < 3 && words[2 + pad] == 0)
        ++pad;
    return !memcmp(words + 2 + pad, gateFollowing, sizeof(gateFollowing));
}

static bool Gate(bool install, void *scratch, size_t capacity)
{
    const u64 viProgram = 0x010000000000002DULL;
    const u32 *expected = install ? gateOriginal : gateEnabled;
    const u32 *desired = install ? gateEnabled : gateOriginal;
    u64 pid = 0, address = 0, scan = 0, codeBase = 0, codeSize = 0;
    u32 matches = 0;
    bool searchedNow = false;
    Handle debug = INVALID_HANDLE;
    bool ok = false, attempted = false, rollbackOk = true;
    if (gateSearched && !gateOffset)
        return false; // already searched this boot without a match
    if (!gateSearched && (!install || !scratch))
        return false;
    Result rc = pmdmntInitialize();
    if (R_FAILED(rc))
        return false;
    rc = pmdmntGetProcessId(&pid, viProgram);
    if (R_FAILED(rc))
    {
        pmdmntExit();
        return false;
    }
    atomic_store_explicit(&gateBusy, true, memory_order_release);
    rc = svcDebugActiveProcess(&debug, pid);
    if (R_FAILED(rc))
        goto done;
    // No filesystem/network logging while a foreign process is suspended.
    for (u32 i = 0; i < 512; ++i)
    {
        MemoryInfo mi = {0};
        u32 page = 0;
        rc = svcQueryDebugProcessMemory(&mi, &page, debug, scan);
        if (R_FAILED(rc) || !mi.size)
            break;
        if ((mi.type & 0xff) == MemType_CodeStatic && (mi.perm & Perm_X))
        {
            // The first executable static map is vi's main code.
            codeBase = mi.addr;
            codeSize = mi.size;
            break;
        }
        if (mi.addr + mi.size <= scan)
            break;
        scan = mi.addr + mi.size;
    }
    if (!codeSize)
        goto done;
    if (!gateSearched)
    {
        gateSearched = searchedNow = true;
        if (codeSize > capacity)
            goto done;
        rc = svcReadDebugProcessMemory(scratch, debug, codeBase, codeSize);
        if (R_FAILED(rc))
            goto done;
        const u32 *code = scratch;
        u64 found = 0;
        for (u64 w = 0; w + GateWords <= codeSize / 4; ++w)
        {
            if (GateMatches(code + w, gateOriginal))
            {
                found = w * 4;
                ++matches;
            }
        }
        if (matches != 1)
            goto done;
        gateOffset = found;
        gateMapSize = codeSize;
    }
    if (codeSize == gateMapSize)
    {
        u32 words[GateWords] = {0};
        rc = svcReadDebugProcessMemory(words, debug, codeBase + gateOffset, sizeof(words));
        if (R_SUCCEEDED(rc) && GateMatches(words, expected))
            address = codeBase + gateOffset;
    }
    if (address)
    {
        u32 after[2] = {0};
        attempted = true;
        rc = svcWriteDebugProcessMemory(debug, (void *)desired, address, 8);
        Result verify = svcReadDebugProcessMemory(after, debug, address, 8);
        ok = R_SUCCEEDED(rc) && R_SUCCEEDED(verify) && !memcmp(after, desired, 8);
        if (!ok)
        {
            // On install failure, return to original; on restore failure, retry original.
            Result rollback = svcWriteDebugProcessMemory(debug, (void *)gateOriginal, address, 8);
            verify = svcReadDebugProcessMemory(after, debug, address, 8);
            rollbackOk = R_SUCCEEDED(rollback) && R_SUCCEEDED(verify) && !memcmp(after, gateOriginal, 8);
            if (!install && rollbackOk)
                ok = true;
        }
    }
done:
    if (debug != INVALID_HANDLE)
        svcCloseHandle(debug); // detach/resume on every path
    atomic_store_explicit(&gateBusy, false, memory_order_release);
    pmdmntExit();
    if (searchedNow)
    {
        CaptureSupportLine("screenshot gate search firmware=%x code_size=%x matches=%u offset=%x", hosversionGet(),
                           (u32)codeSize, matches, (u32)gateOffset);
    }
    if ((!install && !ok) || (attempted && !rollbackOk))
        gateHealthy = false;
    return ok;
}

bool NxrpReadFrame(void *pixels, size_t capacity, uint64_t *elapsed_ns, uint64_t *capture_tick)
{
    if (!pixels || capacity < FrameBytes || !elapsed_ns || !capture_tick || NxrpSourceDone())
        return false;
    const u64 begin = svcGetSystemTick();
    bool caps = false, gate = false, opened = false, ok = false;
    enum
    {
        ChunkBytes = 256 * 1024
    };
    u8 *stage = aligned_alloc(0x1000, ChunkBytes);
    if (!stage)
    {
        sourceFailed = true;
        return false;
    }
    u32 phase = 0;
    u64 traceNs[8] = {0};
    u64 bytes = 0, width = 0, height = 0, read = 0, started = 0;
    Result rc = capsscInitialize();
    traceNs[0] = armTicksToNs(svcGetSystemTick() - begin);
    if (R_FAILED(rc))
        goto cleanup;
    caps = true;
    started = svcGetSystemTick();
    phase = 1;
    gate = Gate(true, pixels, capacity);
    traceNs[1] = armTicksToNs(svcGetSystemTick() - started);
    totalGateNs += traceNs[1];
    if (!gate)
        goto cleanup;
    started = svcGetSystemTick();
    phase = 2;
    rc = capsscOpenRawScreenShotReadStream(&bytes, &width, &height, ViLayerStack_Default, 1000000000ULL);
    traceNs[2] = armTicksToNs(svcGetSystemTick() - started);
    totalOpenNs += traceNs[2];
    if (R_FAILED(rc))
        goto cleanup;
    opened = true;
    if (bytes != FrameBytes || width != 1280 || height != 720)
        goto cleanup;
    started = svcGetSystemTick();
    phase = 3;
    // Normal IPC rejects device-shared mappings. Keep the service buffer in
    // ordinary heap memory, then copy into our owned GPU-visible destination.
    for (u64 done = 0; done < FrameBytes;)
    {
        const u64 want = FrameBytes - done < ChunkBytes ? FrameBytes - done : ChunkBytes;
        u64 got = 0;
        u64 chunkBegin = svcGetSystemTick();
        rc = capsscReadRawScreenShotReadStream(&got, stage, want, done);
        traceNs[3] += armTicksToNs(svcGetSystemTick() - chunkBegin);
        if (R_FAILED(rc) || got == 0 || got > want)
            break;
        chunkBegin = svcGetSystemTick();
        memcpy((u8 *)pixels + done, stage, (size_t)got);
        traceNs[4] += armTicksToNs(svcGetSystemTick() - chunkBegin);
        done += got;
        read = done;
    }
    totalReadNs += armTicksToNs(svcGetSystemTick() - started);
    ok = R_SUCCEEDED(rc) && read == FrameBytes;
cleanup:
    if (opened)
    {
        u64 closeBegin = svcGetSystemTick();
        Result close = capsscCloseRawScreenShotReadStream();
        traceNs[5] = armTicksToNs(svcGetSystemTick() - closeBegin);
        ok = ok && R_SUCCEEDED(close);
    }
    if (gate)
    {
        started = svcGetSystemTick();
        const bool restored = Gate(false, NULL, 0);
        traceNs[6] = armTicksToNs(svcGetSystemTick() - started);
        totalGateNs += traceNs[6];
        ok = ok && restored;
    }
    u64 finishBegin = svcGetSystemTick();
    if (caps)
        capsscExit();
    free(stage);
    traceNs[7] = armTicksToNs(svcGetSystemTick() - finishBegin);
    *elapsed_ns = armTicksToNs(svcGetSystemTick() - begin);
    *capture_tick = begin; // acquisition begin, NOT an observed display-present timestamp
    totalCaptureNs += *elapsed_ns;
    u32 us[8];
    for (u32 i = 0; i < 8; i++)
    {
        us[i] = (u32)(traceNs[i] / 1000);
        if (us[i] > stageMaxUs[i])
            stageMaxUs[i] = us[i];
    }
    if (*elapsed_ns > 50000000ULL)
    {
        ++slowFrames;
        // All debug handles are closed and the gate restored before logging.
        if (slowLogged++ < 16)
        {
            CaptureSupportLine("slow screenshot frame=%u total_us=%u init=%u install=%u open=%u ipc=%u copy=%u close=%u restore=%u finish=%u",
                               frames, (u32)(*elapsed_ns / 1000), us[0], us[1], us[2], us[3], us[4], us[5], us[6], us[7]);
        }
    }
    if (!ok)
    {
        // capsscInitialize 0x615 is the single shared session being busy.
        // No gate was touched at phase zero. Keep it retryable so the worker
        // may hand over to a newly focused game. All later failures still park.
        const bool retryable = phase == 0 && rc == 0x615 && gateHealthy;
        sourceFailed = !retryable;
        return false;
    }
    armDCacheFlush(pixels, FrameBytes); // CPU-written owned source, before VIC reads
    ++frames;
    ++budgetFrames;
    if (frames % 120 == 0 || !ok)
    {
        // the SD log gets the maxima only when a new slow frame happened since the last time
        static u32 slowReported = 0;
        if (slowFrames != slowReported)
        {
            slowReported = slowFrames;
            CaptureSupportLine("screenshot maxima frame=%u slow=%u init=%u install=%u open=%u ipc=%u copy=%u close=%u restore=%u finish=%u",
                               frames, slowFrames, stageMaxUs[0], stageMaxUs[1], stageMaxUs[2], stageMaxUs[3],
                               stageMaxUs[4], stageMaxUs[5], stageMaxUs[6], stageMaxUs[7]);
        }
    }
    return true;
}

void NxrpGameFrameCaptured(uint32_t skipped_presents)
{
    ++budgetFrames;
    UdpmVideo_NoteCapture(skipped_presents);
}
