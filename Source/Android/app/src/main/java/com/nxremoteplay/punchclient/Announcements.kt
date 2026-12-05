package com.nxremoteplay.punchclient

import java.io.ByteArrayOutputStream
import java.net.InetSocketAddress
import java.net.Socket

/**
 * The messages the rendezvous server announces to this app ("ANNOUNCE android" over TCP), shown in the scrolling banner
 * on the home screen. Same request and reply as the desktop and Switch apps; see COMPATIBILITY.md "Announcements".
 */
object Announcements {
    const val IntervalMs = 60_000L
    private const val TimeoutMs = 3_000
    private const val MaxReply = 1 shl 20 // a sanity bound only; announcements have no length limit

    /** "OK" -> none; "OK a\tb" -> "a • b". Anything else (ERR BADCMD from an older server) -> none. */
    fun parse(reply: String): String =
        if (reply.startsWith("OK "))
            reply.substring(3).split('\t').map { it.trim() }.filter { it.isNotEmpty() }.joinToString("{/}   •   ")
        else ""

    private val Colors =
        mapOf(
            "red" to 0xFF5A61L, "green" to 0x40E073L, "yellow" to 0xFFDB4DL, "orange" to 0xFF9E38L,
            "blue" to 0x6BC2FFL, "white" to 0xFFFFFFL)

    /**
     * Colour marks: {red} {green} {yellow} {orange} {blue} {white} or {#RRGGBB} start a colour, {/} returns to the
     * normal one; other text in braces is shown as written. Returns (text, 0xRRGGBB or null = normal) runs.
     */
    fun segments(text: String): List<Pair<String, Long?>> {
        val parts = mutableListOf<Pair<String, Long?>>()
        val run = StringBuilder()
        var rgb: Long? = null
        var i = 0
        while (i < text.length) {
            val close = if (text[i] == '{') text.indexOf('}', i) else -1
            val name = if (close > i) text.substring(i + 1, close).lowercase() else null
            val next: Long? = name?.let { Colors[it] ?: if (it.length == 7 && it[0] == '#') it.substring(1).toLongOrNull(16) else null }
            if (name != null && (name == "/" || next != null)) {
                if (run.isNotEmpty()) parts.add(run.toString() to rgb).also { run.clear() }
                rgb = next
                i = close + 1
            } else run.append(text[i++])
        }
        if (run.isNotEmpty()) parts.add(run.toString() to rgb)
        return parts
    }

    /** Blocking; call off the main thread. Null when the server could not be asked. */
    fun ask(server: Pair<String, Int>): String? =
        try {
            Socket().use { socket ->
                socket.connect(InetSocketAddress(server.first, server.second), TimeoutMs)
                socket.soTimeout = TimeoutMs
                socket.getOutputStream().write("ANNOUNCE android$RENDEZVOUS_TAG\n".toByteArray(Charsets.US_ASCII))
                val input = socket.getInputStream()
                val line = ByteArrayOutputStream()
                while (line.size() < MaxReply) {
                    val b = input.read()
                    if (b < 0) return null
                    if (b == '\n'.code) break
                    line.write(b)
                }
                line.toString(Charsets.UTF_8.name()).trimEnd('\r')
            }
        } catch (_: Exception) {
            null
        }
}
