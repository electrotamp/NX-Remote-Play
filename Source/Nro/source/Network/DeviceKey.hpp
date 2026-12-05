#pragma once
#include <cstddef>
#include <cstdint>
#include <string>

// This Switch's device key as a viewer: one P-256 key pair made once per install, so a host can trust this Switch
// without anyone being able to copy its identity from the wire. The private key stays in
// /config/nxremoteplay/device_key.txt (64 hex digits). After the handshake, only when the host wrote Ack into response
// bytes 48..51, the viewer sends [PacketType][65-byte public key][64-byte signature r||s] over SHA-256(Domain ||
// challenge), where the challenge is response bytes 56..71. Mirrors the host's net/device_key.h.
namespace DeviceKey
{
constexpr uint32_t Ack = 0x59454b44; // "DKEY"
constexpr int AckOffset = 48;
constexpr int ChallengeOffset = 56;
constexpr size_t ChallengeBytes = 16;
constexpr uint8_t PacketType = 0x7b;
constexpr size_t PacketSize = 1 + 65 + 64;

// Reads the key from path, or makes one and saves it there. False when no key could be made (nothing is sent then).
bool Load(const std::string &path);
// The key message for this handshake's challenge; false without a key.
bool Packet(const uint8_t *challenge, uint8_t *out);
} // namespace DeviceKey
