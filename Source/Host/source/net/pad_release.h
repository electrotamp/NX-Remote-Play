#pragma once

// "Controller: Off" on a viewer: the viewer asks the host to let go of its virtual pad, so it stops holding a player
// place, without leaving the stream. A host that understands this writes PR_ACK into handshake response bytes 40..43
// (the low half of MemoryPools.SystemSize, which only a memory report fills), and only a viewer that sees it sends the
// 5-byte [PR_PACKET_TYPE][0][0][0][0] on the TCP input stream. Older Switch hosts would ignore the packet anyway (any
// unknown 5-byte type), but a desktop acting as host drops a viewer that sends one, so the announcement is required.
// The viewer's next controller packet attaches a pad again. Mirrors Desktop\Sources\PadRelease.cs and the Android
// PadRelease object.
#define PR_ACK 0x4c524450u // "PDRL"
#define PR_ACK_OFFSET 40
#define PR_PACKET_TYPE 0x04u
