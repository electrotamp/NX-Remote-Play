#include "DeviceKey.hpp"
#include <cstring>
#include <fstream>
#include <mutex>
#include <sstream>

#include <switch.h>
#include <mbedtls/ecdsa.h>

namespace DeviceKey
{
namespace
{
constexpr char Domain[] = "NXRP-DEVKEY-1";
std::mutex g_mutex;
bool g_ready = false;
uint8_t g_private[32];
uint8_t g_public[65];

int Random(void *, unsigned char *out, size_t length)
{
    randomGet(out, length);
    return 0;
}

std::string ToHex(const uint8_t *bytes, size_t n)
{
    static const char digits[] = "0123456789abcdef";
    std::string text;
    for (size_t i = 0; i < n; i++)
    {
        text += digits[bytes[i] >> 4];
        text += digits[bytes[i] & 15];
    }
    return text;
}

bool FromHex(const std::string &text, uint8_t *out, size_t n)
{
    size_t start = text.find_first_not_of(" \t\r\n");
    if (start == std::string::npos || text.size() - start < n * 2)
        return false;
    for (size_t i = 0; i < n * 2; i++)
    {
        const char c = text[start + i];
        int v = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
        if (v < 0)
            return false;
        out[i / 2] = (uint8_t)(i % 2 ? (out[i / 2] << 4) | v : v);
    }
    return true;
}

// Fills g_public from g_private; false when the private key is not a valid P-256 scalar.
bool DerivePublic(mbedtls_ecp_group &group)
{
    mbedtls_mpi d;
    mbedtls_ecp_point q;
    mbedtls_mpi_init(&d);
    mbedtls_ecp_point_init(&q);
    size_t length = 0;
    const bool ok = mbedtls_mpi_read_binary(&d, g_private, sizeof(g_private)) == 0 &&
                    mbedtls_ecp_check_privkey(&group, &d) == 0 &&
                    mbedtls_ecp_mul(&group, &q, &d, &group.G, Random, nullptr) == 0 &&
                    mbedtls_ecp_point_write_binary(&group, &q, MBEDTLS_ECP_PF_UNCOMPRESSED, &length, g_public,
                                                   sizeof(g_public)) == 0 &&
                    length == sizeof(g_public);
    mbedtls_ecp_point_free(&q);
    mbedtls_mpi_free(&d);
    return ok;
}
} // namespace

bool Load(const std::string &path)
{
    std::lock_guard<std::mutex> lock(g_mutex);
    mbedtls_ecp_group group;
    mbedtls_ecp_group_init(&group);
    bool ok = mbedtls_ecp_group_load(&group, MBEDTLS_ECP_DP_SECP256R1) == 0;
    std::string text;
    {
        std::ifstream in(path);
        std::stringstream buffer;
        buffer << in.rdbuf();
        text = buffer.str();
    }
    g_ready = ok && FromHex(text, g_private, sizeof(g_private)) && DerivePublic(group);
    if (ok && !g_ready)
    {
        // none yet (or unreadable): make one and keep it
        mbedtls_mpi d;
        mbedtls_ecp_point q;
        mbedtls_mpi_init(&d);
        mbedtls_ecp_point_init(&q);
        g_ready = mbedtls_ecp_gen_keypair(&group, &d, &q, Random, nullptr) == 0 &&
                  mbedtls_mpi_write_binary(&d, g_private, sizeof(g_private)) == 0 && DerivePublic(group);
        mbedtls_ecp_point_free(&q);
        mbedtls_mpi_free(&d);
        if (g_ready)
        {
            std::ofstream out(path, std::ios::trunc);
            out << ToHex(g_private, sizeof(g_private)) << "\n";
        }
    }
    mbedtls_ecp_group_free(&group);
    return g_ready;
}

bool Packet(const uint8_t *challenge, uint8_t *out)
{
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!g_ready)
        return false;
    uint8_t message[sizeof(Domain) - 1 + ChallengeBytes];
    memcpy(message, Domain, sizeof(Domain) - 1);
    memcpy(message + sizeof(Domain) - 1, challenge, ChallengeBytes);
    uint8_t digest[32];
    sha256CalculateHash(digest, message, sizeof(message));

    mbedtls_ecp_group group;
    mbedtls_mpi d, r, s;
    mbedtls_ecp_group_init(&group);
    mbedtls_mpi_init(&d);
    mbedtls_mpi_init(&r);
    mbedtls_mpi_init(&s);
    out[0] = PacketType;
    memcpy(out + 1, g_public, sizeof(g_public));
    const bool ok = mbedtls_ecp_group_load(&group, MBEDTLS_ECP_DP_SECP256R1) == 0 &&
                    mbedtls_mpi_read_binary(&d, g_private, sizeof(g_private)) == 0 &&
                    mbedtls_ecdsa_sign(&group, &r, &s, &d, digest, sizeof(digest), Random, nullptr) == 0 &&
                    mbedtls_mpi_write_binary(&r, out + 66, 32) == 0 && mbedtls_mpi_write_binary(&s, out + 98, 32) == 0;
    mbedtls_mpi_free(&s);
    mbedtls_mpi_free(&r);
    mbedtls_mpi_free(&d);
    mbedtls_ecp_group_free(&group);
    return ok;
}
} // namespace DeviceKey
