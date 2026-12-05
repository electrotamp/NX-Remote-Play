#pragma once

#include <switch.h>

#ifdef __cplusplus
extern "C"
{
#endif
#include "HostProtocol/defines.h"
#include "HostProtocol/HostingSnapshot.h"
#include "HostProtocol/ViewersWire.h"

    // Live hosting/configuration IPC; service availability is checked before connecting.
    Result NxRemotePlayConnect();
    void NxRemotePlayClose();

    // Session-hosting IPC - see
    // sysmodule/source/modes/SessionHosting.h. NxRemotePlayGetHostingState reads
    // the sysmodule's live, real Session ID/Password (the "connect anytime"
    // feature, on by default) instead of the NRO doing its own independent
    // REGISTER networking. NxRemotePlayRequestNewCode is the manual-refresh button.
    Result NxRemotePlayGetHostingState(HostingSnapshot *out);
    Result NxRemotePlayRequestNewCode();

    // Turns the sysmodule's "connect anytime" background feature fully
    // on/off (Settings screen toggle, ) - persisted across
    // reboots on the real sysmodule; a preview-only in-memory flag in the
    // non-Switch stub build.
    Result NxRemotePlaySetHostingEnabled(bool enabled);

    // Rendezvous server ("host:port", 64-byte NUL-terminated buffer) the sysmodule registers
    // with. NxRemotePlaySetServer fails (nonzero) if the sysmodule rejects the
    // value (malformed host or port); on success it persists it and re-registers.
    Result NxRemotePlayGetServer(char out[64]);
    Result NxRemotePlaySetServer(const char in[64]);

    // Viewer list: one slot per call (0 .. VIEWER_INFO_SLOTS - 1). ViewerInfo.present is 0 for an empty slot. A host from before
    // the viewer list answers an error: the Viewers screen then says the host cannot list viewers.
    Result NxRemotePlayGetViewer(int slot, ViewerInfo *out);
    // Ends that viewer's session; the host refuses its address for KICK_COOLDOWN_SECONDS.
    Result NxRemotePlayKickViewer(int slot);
    // VIEWER_FLAG_NO_CONTROLS / VIEWER_FLAG_NO_HOME for the viewer in that slot; the host remembers them for that device.
    Result NxRemotePlaySetViewerPermissions(int slot, u32 flags);
    // Tells the host whether the NRO is the app in front (while it is, viewers' input is ignored).
    Result NxRemotePlaySetNroFront(bool front);
    // Trusted devices: a viewer with VIEWER_FLAG_HAS_KEY can be trusted (its input is then never blocked). The list is read
    // one entry per call (present 0 past the end) and an entry is removed by its 32-hex key ID. Older hosts answer an error.
    Result NxRemotePlaySetViewerTrusted(int slot, bool on);
    Result NxRemotePlayGetTrusted(int index, TrustedInfo *out);
    Result NxRemotePlayForgetTrusted(const char *key);
#ifdef __cplusplus
}
#endif
