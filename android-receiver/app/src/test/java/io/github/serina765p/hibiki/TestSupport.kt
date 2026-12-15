package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.audio.PlaybackAction
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.AudioPacket
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue

/**
 * Loads the repository's golden protocol vectors directly from the JVM test classpath.
 *
 * `app/build.gradle.kts` adds `<repo>/docs` to the `test` source set resources, so the
 * repository file appears as the classpath resource `/test-vectors.json`. Nothing is
 * copied into the Android project, so the vectors can never go stale.
 */
object TestVectors {
    private val root: JSONObject by lazy { load() }

    val protocolVersion: Int get() = root.getInt("protocolVersion")
    val constants: JSONObject get() = root.getJSONObject("constants")
    val audioPackets: JSONArray get() = root.getJSONArray("audioPackets")
    val nackPackets: JSONArray get() = root.getJSONArray("nackPackets")
    val discoveryMessages: JSONArray get() = root.getJSONArray("discoveryMessages")
    val controlMessages: JSONArray get() = root.getJSONArray("controlMessages")

    fun audioPacket(name: String): JSONObject = find(audioPackets, name)
    fun nackPacket(name: String): JSONObject = find(nackPackets, name)
    fun discoveryMessage(name: String): JSONObject = find(discoveryMessages, name)
    fun controlMessage(name: String): JSONObject = find(controlMessages, name)

    private fun find(array: JSONArray, name: String): JSONObject {
        for (index in 0 until array.length()) {
            val item = array.getJSONObject(index)
            if (item.getString("name") == name) return item
        }
        throw AssertionError("Test vector '$name' not found")
    }

    private fun load(): JSONObject {
        val stream = TestVectors::class.java.getResourceAsStream("/test-vectors.json")
            ?: throw AssertionError(
                "Missing /test-vectors.json on the test classpath; " +
                    "expected Gradle test resources to include <repo>/docs",
            )
        return stream.use { input ->
            JSONObject(String(input.readBytes(), Charsets.UTF_8))
        }
    }
}

private const val HEX_DIGITS = "0123456789abcdef"

fun hexToBytes(hex: String): ByteArray {
    require(hex.length % 2 == 0) { "Hex string must have an even length, got ${hex.length}" }
    val out = ByteArray(hex.length / 2)
    for (i in out.indices) {
        val high = Character.digit(hex[i * 2], 16)
        val low = Character.digit(hex[i * 2 + 1], 16)
        require(high >= 0 && low >= 0) { "Invalid hex character in '$hex'" }
        out[i] = ((high shl 4) or low).toByte()
    }
    return out
}

fun ByteArray.toHex(): String {
    val sb = StringBuilder(size * 2)
    for (byte in this) {
        val value = byte.toInt() and 0xFF
        sb.append(HEX_DIGITS[value ushr 4]).append(HEX_DIGITS[value and 0x0F])
    }
    return sb.toString()
}

fun JSONArray.toStringList(): List<String> = (0 until length()).map { getString(it) }

fun JSONArray.toLongList(): List<Long> = (0 until length()).map { getLong(it) }

fun JSONArray.toIntList(): List<Int> = (0 until length()).map { getInt(it) }

/** Shared default session id used by synthetic audio packets (matches a vector session). */
const val TEST_SESSION_ID: Long = 0x12345678L

fun makePacket(
    mode: AudioMode,
    sequence: Long,
    sessionId: Long = TEST_SESSION_ID,
    flags: Int = 0,
    payload: ByteArray = ByteArray(mode.payloadBytes),
): AudioPacket {
    return AudioPacket.build(
        mode = mode,
        sessionId = sessionId,
        sequence = sequence,
        timestampUs = sequence * mode.packetMs.toLong() * 1000L,
        flags = flags,
        payload = payload,
    )
}

/** Deterministic fake monotonic clock for JitterBuffer tests. */
class FakeClock(var nowMs: Long = 0L) {
    fun advance(deltaMs: Long): Long {
        nowMs += deltaMs
        return nowMs
    }
}

inline fun <reified T : Throwable> expectThrows(block: () -> Unit): T {
    try {
        block()
    } catch (t: Throwable) {
        if (t is T) return t
        throw AssertionError(
            "Expected ${T::class.java.simpleName} but got ${t.javaClass.name}: ${t.message}",
            t,
        )
    }
    throw AssertionError("Expected ${T::class.java.simpleName} but nothing was thrown")
}

fun assertPlay(action: PlaybackAction, expectedSequence: Long) {
    assertTrue("Expected Play action but was $action", action is PlaybackAction.Play)
    val play = action as PlaybackAction.Play
    assertFalse("Expected real audio for sequence $expectedSequence, not concealment", play.concealed)
    assertEquals(expectedSequence, play.sequence)
    val packet = play.packet
    assertNotNull("Real Play action must carry the audio packet", packet)
    assertEquals(expectedSequence, packet!!.sequence)
}

fun assertConceal(action: PlaybackAction, expectedSequence: Long) {
    assertTrue("Expected Play(concealed) but was $action", action is PlaybackAction.Play)
    val play = action as PlaybackAction.Play
    assertTrue("Expected concealment for sequence $expectedSequence", play.concealed)
    assertEquals(expectedSequence, play.sequence)
    assertNull(play.packet)
}

fun assertNone(action: PlaybackAction) {
    assertTrue("Expected no output but was $action", action is PlaybackAction.None)
}

fun assertRebuffer(action: PlaybackAction) {
    assertTrue("Expected Rebuffer but was $action", action is PlaybackAction.Rebuffer)
}
