namespace NxRemotePlay.Client.Sources;

// "Controller: Off" frees this viewer's player place without leaving the stream (host net/pad_release.h, Android
// PadRelease.kt). A host that understands it writes Ack into handshake response bytes 40..43; only then is the 5-byte
// packet sent. A desktop acting as host drops a viewer that sends an unknown input type, so the announcement is required.
internal static class PadRelease
{
    internal const uint Ack = 0x4c524450;
    internal const int AckOffset = 40;
    internal const byte PacketType = 0x04;

    internal static byte[] Packet() => new byte[] { PacketType, 0, 0, 0, 0 };
}
