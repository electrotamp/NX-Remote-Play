#pragma once
#include <stdint.h>

// A viewer's own device ID, so the host can remember per-device choices (viewer permissions) for viewers that may share
// a name. A host that understands it writes DI_ACK into handshake response bytes 44..47 (the high half of
// MemoryPools.SystemSize, which only a memory report fills), and only a viewer that sees it sends the 17-byte
// [DI_PACKET_TYPE][16 random bytes] on the TCP input stream. The ID is made once per install and is not a secret: it
// identifies, it does not authenticate. An older host never announces it; it would misread the 17 bytes as a 5-byte
// message, so the announcement is required. Mirrors the NRO's Network/DeviceId.hpp.
#define DI_ACK 0x4449444eu // "NDID"
#define DI_ACK_OFFSET 44
#define DI_PACKET_TYPE 0x7cu // 0x7d is the name message, 0x7e the delivery feedback report
#define DI_ID_BYTES 16
#define DI_PACKET_SIZE (1 + DI_ID_BYTES)
#define DI_HEX_SIZE (DI_ID_BYTES * 2 + 1)

// Lower-case hex of the ID; out must hold DI_HEX_SIZE bytes.
static inline void DiToHex(char *out, const uint8_t *id)
{
    static const char digits[] = "0123456789abcdef";
    for (int i = 0; i < DI_ID_BYTES; i++)
    {
        out[i * 2] = digits[id[i] >> 4];
        out[i * 2 + 1] = digits[id[i] & 15];
    }
    out[DI_ID_BYTES * 2] = 0;
}

// An all-zero ID is never valid (a viewer that failed to make one sends nothing instead).
static inline int DiValid(const uint8_t *id)
{
    for (int i = 0; i < DI_ID_BYTES; i++)
        if (id[i])
            return 1;
    return 0;
}
