#pragma once
#include <array>
#include <cstdint>
#include <string>

// This Switch's own device ID as a viewer, so a host can remember per-device choices (viewer permissions) even when
// two viewers share a name. Made once per install and kept in /config/nxremoteplay/device_id.txt as 32 hex digits.
// Sent as [PacketType][16 bytes] after the stream handshake, only when the host wrote Ack into response bytes 44..47
// (an older host would misread the 17 bytes). It identifies, it does not authenticate. Mirrors the host's
// net/device_id.h.
namespace DeviceId
{
constexpr uint32_t Ack = 0x4449444e; // "NDID"
constexpr int AckOffset = 44;
constexpr uint8_t PacketType = 0x7c; // 0x7d is the name message, 0x7e the delivery feedback report
constexpr size_t Bytes = 16;
using Id = std::array<uint8_t, Bytes>;

inline bool Valid(const Id &id)
{
    for (uint8_t b : id)
        if (b)
            return true;
    return false;
}

// Reads the file text: 32 hex digits, surrounding whitespace allowed. False (and id untouched) otherwise.
inline bool Parse(const std::string &text, Id &id)
{
    size_t start = 0, end = text.size();
    while (start < end && (text[start] == ' ' || text[start] == '\t' || text[start] == '\r' || text[start] == '\n'))
        start++;
    while (end > start && (text[end - 1] == ' ' || text[end - 1] == '\t' || text[end - 1] == '\r' || text[end - 1] == '\n'))
        end--;
    if (end - start != Bytes * 2)
        return false;
    Id parsed{};
    for (size_t i = 0; i < Bytes * 2; i++)
    {
        const char c = text[start + i];
        int v;
        if (c >= '0' && c <= '9')
            v = c - '0';
        else if (c >= 'a' && c <= 'f')
            v = c - 'a' + 10;
        else if (c >= 'A' && c <= 'F')
            v = c - 'A' + 10;
        else
            return false;
        parsed[i / 2] = (uint8_t)(parsed[i / 2] << 4 | v);
    }
    if (!Valid(parsed))
        return false;
    id = parsed;
    return true;
}

inline std::string Format(const Id &id)
{
    static const char digits[] = "0123456789abcdef";
    std::string out;
    for (uint8_t b : id)
    {
        out += digits[b >> 4];
        out += digits[b & 15];
    }
    return out;
}
} // namespace DeviceId
