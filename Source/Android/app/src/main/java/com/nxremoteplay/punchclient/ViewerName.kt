package com.nxremoteplay.punchclient

import android.content.Context
import android.os.Build
import android.provider.Settings

// The name this phone gives itself so the host can show and kick it (same wire contract as the
// desktop's ViewerName.cs and the host's viewer_name.h). A host that understands names writes Ack
// into handshake response bytes 36..39; only then is [PacketType][byte count][UTF-8 name] sent on
// the TCP stream. An older host leaves those bytes zero and never receives the message.
object ViewerName {
    const val ACK = 0x4d414e4e
    const val ACK_OFFSET = 36
    const val PACKET_TYPE = 0x7d
    const val MAX_CHARS = 24

    // Printable text only, at most MAX_CHARS characters; empty when nothing usable is left.
    fun clean(name: String?): String {
        if (name.isNullOrBlank()) return ""
        val text = StringBuilder()
        for (c in name.trim()) {
            if (c.isISOControl()) continue
            if (text.length >= MAX_CHARS) break
            text.append(c)
        }
        return text.toString().trimEnd()
    }

    // The phone's own name unless the user chose another one in Settings.
    fun local(context: Context): String =
        clean(Prefs.getViewerNickname(context)).ifEmpty { deviceName(context) }

    fun deviceName(context: Context): String =
        clean(
                if (Build.VERSION.SDK_INT >= 25)
                    Settings.Global.getString(context.contentResolver, Settings.Global.DEVICE_NAME)
                else null)
            .ifEmpty { clean(Build.MODEL) }

    fun packet(name: String): ByteArray {
        val bytes = clean(name).toByteArray(Charsets.UTF_8) // 24 characters are at most 96 bytes
        return byteArrayOf(PACKET_TYPE.toByte(), bytes.size.toByte()) + bytes
    }
}
