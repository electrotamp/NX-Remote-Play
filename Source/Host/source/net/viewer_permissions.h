#pragma once
#include <stdint.h>
#include <string.h>
#include "device_id.h"
#include "viewer_name.h"

// Per-viewer permissions the console owner sets on the NRO's Viewers screen: may this viewer use its controller (and the
// touchscreen), and may it press HOME. Remembered per device ID when the viewer sent one, otherwise per name, in
// /config/nxremoteplay/viewer_permissions.txt as one line per viewer: "<key>\t<controls 0/1>\t<home 0/1>\n", where key is
// "id:<32 hex>" or "name:<cleaned name>". Names are cleaned to printable text (no tabs or newlines), so a line always
// splits cleanly. Pure functions, no console types, so the host test can compile them natively.
#define VP_MAX_ENTRIES 32
#define VP_KEY_SIZE (5 + VN_BUFFER_SIZE) // "name:" + name
#define VP_FILE_MAX (VP_MAX_ENTRIES * (VP_KEY_SIZE + 5))

typedef struct
{
    char key[VP_KEY_SIZE];
    uint8_t controls, home; // 1 = allowed
} VpEntry;

typedef struct
{
    VpEntry e[VP_MAX_ENTRIES];
    int count;
} VpTable;

// The key a viewer is remembered by: its device ID when it has one, else its name; empty (no key) for a nameless viewer
// without an ID, whose permissions then last only for its session.
static inline void VpKey(char *out, const char *idHex, const char *name)
{
    out[0] = 0;
    if (idHex && idHex[0])
    {
        strcpy(out, "id:");
        strncat(out, idHex, VP_KEY_SIZE - 4);
    }
    else if (name && name[0])
    {
        strcpy(out, "name:");
        strncat(out, name, VP_KEY_SIZE - 6);
    }
}

static inline const VpEntry *VpFind(const VpTable *t, const char *key)
{
    if (!key[0])
        return 0;
    for (int i = 0; i < t->count; i++)
        if (strcmp(t->e[i].key, key) == 0)
            return &t->e[i];
    return 0;
}

// Sets (or, when both are allowed again, removes) the entry for key. The newest entry goes last; when the table is full
// the oldest is dropped. Returns 1 when the table changed.
static inline int VpSet(VpTable *t, const char *key, int controls, int home)
{
    if (!key[0])
        return 0;
    int at = -1;
    for (int i = 0; i < t->count; i++)
        if (strcmp(t->e[i].key, key) == 0)
            at = i;
    if (at >= 0)
    {
        if (t->e[at].controls == (controls != 0) && t->e[at].home == (home != 0))
            return 0;
        memmove(&t->e[at], &t->e[at + 1], (size_t)(t->count - at - 1) * sizeof(VpEntry));
        t->count--;
    }
    if (controls && home)
        return at >= 0; // everything allowed is the default: nothing to remember
    if (t->count == VP_MAX_ENTRIES)
    {
        memmove(&t->e[0], &t->e[1], (size_t)(VP_MAX_ENTRIES - 1) * sizeof(VpEntry));
        t->count--;
    }
    VpEntry *e = &t->e[t->count++];
    strncpy(e->key, key, VP_KEY_SIZE - 1);
    e->key[VP_KEY_SIZE - 1] = 0;
    e->controls = controls != 0;
    e->home = home != 0;
    return 1;
}

// Reads the file's text (n bytes, not NUL-terminated). Malformed lines are skipped.
static inline void VpParse(VpTable *t, const char *text, uint32_t n)
{
    t->count = 0;
    uint32_t start = 0;
    while (start < n)
    {
        uint32_t end = start;
        while (end < n && text[end] != '\n')
            end++;
        // "<key>\t<c>\t<h>": the last four characters are "\t0\t1" style
        const uint32_t len = end - start;
        const char *line = text + start;
        if (len >= 6 && len - 4 < VP_KEY_SIZE && line[len - 4] == '\t' && line[len - 2] == '\t' &&
            (line[len - 3] == '0' || line[len - 3] == '1') && (line[len - 1] == '0' || line[len - 1] == '1') &&
            (strncmp(line, "id:", 3) == 0 || strncmp(line, "name:", 5) == 0))
        {
            char key[VP_KEY_SIZE];
            memcpy(key, line, len - 4);
            key[len - 4] = 0;
            VpSet(t, key, line[len - 3] == '1', line[len - 1] == '1');
        }
        start = end + 1;
    }
}

// Writes the table as file text into out (VP_FILE_MAX bytes); returns the byte count.
static inline uint32_t VpFormat(const VpTable *t, char *out)
{
    uint32_t used = 0;
    for (int i = 0; i < t->count; i++)
    {
        const size_t k = strlen(t->e[i].key);
        memcpy(out + used, t->e[i].key, k);
        used += (uint32_t)k;
        out[used++] = '\t';
        out[used++] = t->e[i].controls ? '1' : '0';
        out[used++] = '\t';
        out[used++] = t->e[i].home ? '1' : '0';
        out[used++] = '\n';
    }
    return used;
}
