#pragma once
#include <stdint.h>

// Shared between the sysmodule (modes/Viewers.c, which owns the data) and the NRO (which asks with CMD_GET_VIEWER and acts
// with CMD_KICK_VIEWER and CMD_SET_VIEWER_PERMS). Its own tiny header with no <switch.h> so the NRO's preview builds can include it too.

// 60 seconds, as on the desktop host.
#define KICK_COOLDOWN_SECONDS 60

#define VIEWER_INFO_NAME_SIZE 97 // up to 96 UTF-8 bytes plus NUL
#define VIEWER_INFO_SLOTS 3      // the host's VIEWER_MAX

typedef enum
{
    ViewerInfoKind_Local,  // same network as the console
    ViewerInfoKind_Remote, // came through the rendezvous server
} ViewerInfoKind;

// One viewer place. CMD_GET_VIEWER takes the slot number (u32) and answers with this; present is 0 when nobody is streaming
// in that slot (the rest is then zero). One slot per call keeps the answer inside the small IPC buffer.
typedef struct
{
    int32_t present;
    int32_t slot;
    int32_t kind;     // ViewerInfoKind
    uint32_t seconds; // how long this viewer has been streaming
    char name[VIEWER_INFO_NAME_SIZE]; // empty when the viewer sent none
    // VIEWER_FLAG_* (permissions set with CMD_SET_VIEWER_PERMS). This byte was padding, so the struct size is unchanged and
    // a host from before permissions answers 0 here.
    uint8_t flags;
    uint8_t pad[2];
} ViewerInfo;

#define VIEWER_FLAG_NO_CONTROLS 1u   // this viewer's controller and touch input are ignored
#define VIEWER_FLAG_NO_HOME 2u       // this viewer's HOME presses are ignored
#define VIEWER_FLAG_HAS_DEVICE_ID 4u // the viewer sent a device ID: its permissions follow the device, not the name
#define VIEWER_FLAG_SUPPORTED 8u     // the host understands permissions (an older host never sets any bit)
#define VIEWER_FLAG_HAS_KEY 16u      // the viewer proved its device key this session: it can be trusted
#define VIEWER_FLAG_TRUSTED 32u      // trusted device: its input is never blocked (permissions and NRO-in-front don't apply)

// One trusted device (net/device_key.h). CMD_GET_TRUSTED takes an index (u32 0..15) and answers with this; present is 0
// past the end of the list. key is the 32-hex key ID CMD_FORGET_TRUSTED takes back.
#define TRUSTED_INFO_KEY_SIZE 33
typedef struct
{
    int32_t present;
    char key[TRUSTED_INFO_KEY_SIZE];
    char name[VIEWER_INFO_NAME_SIZE];
    uint8_t pad[2];
} TrustedInfo;
