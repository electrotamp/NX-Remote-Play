#pragma once
#include <cstdint>
#include <string>

// The name this Switch gives itself when it watches another console, so that console can list and kick it
// (same wire contract as the host's net/viewer_name.h, the desktop's ViewerName.cs and Android's ViewerName.kt).
namespace ViewerName
{
constexpr uint8_t PacketType = 0x7d;
constexpr int MaxChars = 24;
constexpr int MaxBytes = 96; // 24 UTF-8 characters are at most 96 bytes

// Printable text only, at most MaxChars whole UTF-8 characters, surrounding spaces removed; empty when nothing
// usable is left. Bytes below 0x20 and DEL are dropped; a broken UTF-8 sequence is dropped byte by byte.
inline std::string Clean(const std::string &name)
{
    std::string out;
    int chars = 0;
    size_t i = 0;
    while (i < name.size() && chars < MaxChars)
    {
        const unsigned char c = (unsigned char)name[i];
        size_t len = c < 0x80 ? 1 : (c & 0xE0) == 0xC0 ? 2 : (c & 0xF0) == 0xE0 ? 3 : (c & 0xF8) == 0xF0 ? 4 : 0;
        bool valid = len != 0 && i + len <= name.size();
        for (size_t k = 1; valid && k < len; ++k)
            valid = ((unsigned char)name[i + k] & 0xC0) == 0x80;
        if (!valid)
        {
            ++i;
            continue;
        }
        if (len == 1 && (c < 0x20 || c == 0x7f))
        {
            ++i;
            continue;
        }
        if (len == 1 && c == ' ' && out.empty())
        {
            ++i;
            continue;
        }
        out.append(name, i, len);
        ++chars;
        i += len;
    }
    while (!out.empty() && out.back() == ' ')
        out.pop_back();
    return out;
}
} // namespace ViewerName
