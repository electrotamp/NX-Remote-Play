#pragma once
#include <stdint.h>
#include <string.h>
#include "device_id.h"
#include "viewer_name.h"

// Device keys and trusted devices. Each viewer install makes one P-256 key pair; the private key never leaves
// it. A host that checks keys writes DK_ACK into handshake response bytes 48..51 and a fresh random challenge into bytes
// 56..71 (bytes only a memory report fills). Only a viewer that sees DK_ACK sends
//   [DK_PACKET_TYPE][65-byte uncompressed public key][64-byte ECDSA P-256 signature r||s]
// on the TCP input stream, signing SHA-256(DK_DOMAIN || challenge). A fresh challenge per join means a copied packet is
// useless on the next join. The key ID (first 16 bytes of SHA-256(public key)) is what the trusted list remembers.
// A trusted device's input is never blocked or limited (Viewers screen permissions, the NRO in front).
#define DK_ACK 0x59454b44u // "DKEY"
#define DK_ACK_OFFSET 48
#define DK_CHALLENGE_OFFSET 56
#define DK_CHALLENGE_BYTES 16
#define DK_PACKET_TYPE 0x7bu // 0x7c device ID, 0x7d name, 0x7e delivery feedback
#define DK_PUBLIC_BYTES 65
#define DK_SIGNATURE_BYTES 64
#define DK_PACKET_SIZE (1 + DK_PUBLIC_BYTES + DK_SIGNATURE_BYTES)
#define DK_DOMAIN "NXRP-DEVKEY-1"
#define DK_DOMAIN_BYTES 13
#define DK_MESSAGE_BYTES (DK_DOMAIN_BYTES + DK_CHALLENGE_BYTES)

// The signed message for a challenge; out must hold DK_MESSAGE_BYTES.
static inline void DkMessage(uint8_t *out, const uint8_t *challenge)
{
    memcpy(out, DK_DOMAIN, DK_DOMAIN_BYTES);
    memcpy(out + DK_DOMAIN_BYTES, challenge, DK_CHALLENGE_BYTES);
}

// Trusted devices, in /config/nxremoteplay/trusted_devices.txt: one "<32 hex key ID>\t<name>\n" line each. The name is
// the viewer's name when it was trusted, only for showing the list.
#define TD_MAX 16
#define TD_FILE_MAX (TD_MAX * (DI_HEX_SIZE + VN_BUFFER_SIZE + 1))

typedef struct
{
    char key[DI_HEX_SIZE];
    char name[VN_BUFFER_SIZE];
} TdEntry;

typedef struct
{
    TdEntry e[TD_MAX];
    int count;
} TdTable;

static inline int TdFind(const TdTable *t, const char *key)
{
    if (!key[0])
        return -1;
    for (int i = 0; i < t->count; i++)
        if (strcmp(t->e[i].key, key) == 0)
            return i;
    return -1;
}

static inline void TdRemoveAt(TdTable *t, int at)
{
    memmove(&t->e[at], &t->e[at + 1], (size_t)(t->count - at - 1) * sizeof(TdEntry));
    t->count--;
}

// Adds (or renames) key; the newest goes last and a full table drops its oldest. Returns 1 when the table changed.
static inline int TdAdd(TdTable *t, const char *key, const char *name)
{
    if (strlen(key) != DI_HEX_SIZE - 1)
        return 0;
    const int at = TdFind(t, key);
    if (at >= 0)
    {
        if (strcmp(t->e[at].name, name) == 0)
            return 0;
        TdRemoveAt(t, at);
    }
    else if (t->count == TD_MAX)
        TdRemoveAt(t, 0);
    TdEntry *e = &t->e[t->count++];
    memcpy(e->key, key, DI_HEX_SIZE);
    strncpy(e->name, name, VN_BUFFER_SIZE - 1);
    e->name[VN_BUFFER_SIZE - 1] = 0;
    return 1;
}

// The name a trusted device last joined with, kept in its place in the list. Returns 1 when the name changed.
static inline int TdRename(TdTable *t, const char *key, const char *name)
{
    const int at = TdFind(t, key);
    if (at < 0 || !name[0] || strncmp(t->e[at].name, name, VN_BUFFER_SIZE - 1) == 0)
        return 0;
    strncpy(t->e[at].name, name, VN_BUFFER_SIZE - 1);
    t->e[at].name[VN_BUFFER_SIZE - 1] = 0;
    return 1;
}

static inline int TdIsHexKey(const char *s, uint32_t n)
{
    if (n != DI_HEX_SIZE - 1)
        return 0;
    for (uint32_t i = 0; i < n; i++)
        if (!((s[i] >= '0' && s[i] <= '9') || (s[i] >= 'a' && s[i] <= 'f')))
            return 0;
    return 1;
}

// Reads the file's text (n bytes, not NUL-terminated). Malformed lines are skipped.
static inline void TdParse(TdTable *t, const char *text, uint32_t n)
{
    t->count = 0;
    uint32_t start = 0;
    while (start < n)
    {
        uint32_t end = start;
        while (end < n && text[end] != '\n')
            end++;
        const char *line = text + start;
        const uint32_t len = end - start;
        const uint32_t keyLen = DI_HEX_SIZE - 1;
        if (len > keyLen && line[keyLen] == '\t' && TdIsHexKey(line, keyLen) && len - keyLen - 1 < VN_BUFFER_SIZE)
        {
            char key[DI_HEX_SIZE], name[VN_BUFFER_SIZE];
            memcpy(key, line, keyLen);
            key[keyLen] = 0;
            memcpy(name, line + keyLen + 1, len - keyLen - 1);
            name[len - keyLen - 1] = 0;
            for (char *c = name; *c; c++)
                if (*c == '\t' || *c == '\r')
                    *c = ' ';
            TdAdd(t, key, name);
        }
        start = end + 1;
    }
}

// Writes the table as file text into out (TD_FILE_MAX bytes); returns the byte count.
static inline uint32_t TdFormat(const TdTable *t, char *out)
{
    uint32_t used = 0;
    for (int i = 0; i < t->count; i++)
    {
        memcpy(out + used, t->e[i].key, DI_HEX_SIZE - 1);
        used += DI_HEX_SIZE - 1;
        out[used++] = '\t';
        const size_t k = strlen(t->e[i].name);
        memcpy(out + used, t->e[i].name, k);
        used += (uint32_t)k;
        out[used++] = '\n';
    }
    return used;
}
