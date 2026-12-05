#pragma once
#include <stdint.h>
#include <stddef.h>
#include <string.h>

// The name a viewer gives itself so the host can list and kick it. Pure functions, no console types, so the host test can
// compile them natively.
//
// Every bit of request byte 9 is taken, so the viewer asks for nothing: a host that understands names writes VN_ACK into
// handshake response bytes 36..39, and only a viewer that sees it sends [VN_PACKET_TYPE][byte count][UTF-8 name] on the
// TCP stream. An older host leaves those bytes zero and never receives the message. Mirrors Desktop\Sources\ViewerName.cs.
#define VN_ACK 0x4d414e4eu
#define VN_ACK_OFFSET 36
#define VN_PACKET_TYPE 0x7du
#define VN_MAX_CHARS 24
#define VN_MAX_BYTES 96
#define VN_BUFFER_SIZE (VN_MAX_BYTES + 1)
#define VN_PACKET_MAX (2 + VN_MAX_BYTES)

// Bytes the packet at the start of buf occupies, given the bytes read so far; 0 when the length byte is out of range.
// Fewer than two bytes read: the header is still incomplete, so ask for the two header bytes.
static inline uint32_t VnPacketSize(const uint8_t *buf, uint32_t have)
{
    if (have < 2)
        return 2;
    return buf[1] > VN_MAX_BYTES ? 0 : 2u + buf[1];
}

// Keeps printable text: control characters are dropped, surrounding spaces are trimmed, at most VN_MAX_CHARS characters
// (UTF-8 lead bytes are counted, so a character is never cut in half). Returns the cleaned length; out is NUL-terminated
// and must hold VN_BUFFER_SIZE bytes.
static inline uint32_t VnClean(char *out, const uint8_t *in, uint32_t n)
{
    uint32_t used = 0, chars = 0;
    for (uint32_t i = 0; i < n; i++)
    {
        const uint8_t c = in[i];
        if (c < 0x20 || c == 0x7f)
            continue;
        if ((c & 0xC0) != 0x80)
        {
            if (chars == VN_MAX_CHARS)
                break;
            if (used == 0 && c == ' ')
                continue; // leading space
            chars++;
        }
        else if (used == 0 || chars == 0)
            continue; // stray continuation byte
        if (used < VN_MAX_BYTES)
            out[used++] = (char)c;
    }
    while (used > 0 && out[used - 1] == ' ')
        used--;
    out[used] = 0;
    return used;
}
