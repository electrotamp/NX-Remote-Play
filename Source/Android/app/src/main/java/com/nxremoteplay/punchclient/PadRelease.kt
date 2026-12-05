package com.nxremoteplay.punchclient

// "Controller: Off" frees this viewer's player place without leaving the stream (same contract as the host's
// net/pad_release.h and the desktop's PadRelease.cs). A host that understands it writes ACK into handshake response
// bytes 40..43; only then is the 5-byte packet sent. A desktop acting as host drops a viewer that sends an unknown
// input type, so the announcement is required.
object PadRelease {
    const val ACK = 0x4c524450
    const val ACK_OFFSET = 40
    const val PACKET_TYPE = 0x04

    fun packet(): ByteArray = byteArrayOf(PACKET_TYPE.toByte(), 0, 0, 0, 0)
}
