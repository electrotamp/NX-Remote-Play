using System;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace NxRemotePlay.Client.Sources;

// Device keys (same contract as the console's net/device_key.h, the NRO's DeviceKey.hpp and Android's DeviceKey.kt). A host that
// checks keys writes Ack into response bytes 48..51 and a fresh random challenge into bytes 56..71; a viewer that sees it sends
// [PacketType][65-byte P-256 public key][64-byte signature r||s] over SHA-256(Domain || challenge). The key ID (first 16 bytes of
// SHA-256 of the public key, as hex) is what a host remembers and trusts; a copied packet fails on the next join's new challenge.
internal static class DeviceKey
{
    internal const uint Ack = 0x59454b44; // "DKEY"
    internal const int AckOffset = 48, ChallengeOffset = 56, ChallengeBytes = 16;
    internal const byte PacketType = 0x7b;
    internal const int PacketSize = 1 + 65 + 64;
    static readonly byte[] Domain = Encoding.ASCII.GetBytes("NXRP-DEVKEY-1");
    const string StoreName = "NX Remote Play device key";

    internal static byte[] Message(ReadOnlySpan<byte> challenge) => [.. Domain, .. challenge[..ChallengeBytes]];

    internal static string KeyId(ReadOnlySpan<byte> publicPoint) => Convert.ToHexString(SHA256.HashData(publicPoint)[..16]).ToLowerInvariant();

    // The key ID when the packet carries a valid signature over this challenge, else null.
    internal static string? Verify(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> challenge)
    {
        if (packet.Length != PacketSize || packet[0] != PacketType || packet[1] != 4 || challenge.Length != ChallengeBytes) return null;
        try
        {
            using var key = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = packet[2..34].ToArray(), Y = packet[34..66].ToArray() },
            });
            return key.VerifyData(Message(challenge), packet[66..], HashAlgorithmName.SHA256) ? KeyId(packet[1..66]) : null;
        }
        // A point that is not on the curve is not always reported as a CryptographicException; whatever the reason,
        // a bad key only means "not proved" and must never end the viewer's connection.
        catch (Exception) { return null; }
    }

    // Builds the packet for a key; the signature is IEEE P1363 (r || s), the wire form.
    internal static byte[] Build(ECDsa key, ReadOnlySpan<byte> challenge)
    {
        var q = key.ExportParameters(false).Q;
        var packet = new byte[PacketSize];
        packet[0] = PacketType; packet[1] = 4;
        q.X!.CopyTo(packet, 2); q.Y!.CopyTo(packet, 34);
        key.SignData(Message(challenge), HashAlgorithmName.SHA256).CopyTo(packet, 66);
        return packet;
    }

    // This computer's key message for a challenge, or null when no key can be made or used.
    internal static byte[]? Packet(ReadOnlySpan<byte> challenge)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = WindowsKey();
            return Build(key, challenge);
        }
        catch (CryptographicException) { return null; }
    }

    // One P-256 key made once in the user's Windows key store; its private half cannot be exported.
    [SupportedOSPlatform("windows")]
    static ECDsa WindowsKey()
    {
        using var stored = CngKey.Exists(StoreName)
            ? CngKey.Open(StoreName)
            : CngKey.Create(CngAlgorithm.ECDsaP256, StoreName, new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.None });
        return new ECDsaCng(stored);
    }
}
