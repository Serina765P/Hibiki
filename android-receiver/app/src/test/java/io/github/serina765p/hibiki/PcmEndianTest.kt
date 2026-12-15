package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.audio.PcmEndian
import io.github.serina765p.hibiki.protocol.AudioMode
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Verifies the wire big-endian -> Android little-endian PCM conversion using both golden
 * vector payloads and numeric interpretation of every sample.
 */
class PcmEndianTest {
    @Test
    fun pcm16VectorPayloadIsByteSwappedToNativeOrder() {
        val payload = hexToBytes(TestVectors.audioPacket("low_pcm16_stereo").getString("payloadHex"))
        val nativeOrder = PcmEndian.toLittleEndianPayload(payload, AudioMode.LOW)

        assertEquals(960, payload.size)
        assertEquals(960, nativeOrder.size)
        // First stereo frame: BE 0x8000, 0x83e8 -> LE bytes 00 80 e8 83.
        assertEquals("0080e8838380e984", nativeOrder.copyOfRange(0, 8).toHex())
        // Source wire bytes remain big-endian and are not mutated.
        assertEquals("800083e8808384e9", payload.copyOfRange(0, 8).toHex())

        val bigEndian = ByteBuffer.wrap(payload).order(ByteOrder.BIG_ENDIAN)
        val littleEndian = ByteBuffer.wrap(nativeOrder).order(ByteOrder.LITTLE_ENDIAN)
        for (sample in 0 until payload.size / 2) {
            assertEquals(
                "sample $sample",
                bigEndian.getShort(sample * 2).toInt(),
                littleEndian.getShort(sample * 2).toInt(),
            )
        }
        assertEquals((-32768).toShort().toInt(), littleEndian.getShort(0).toInt())
        assertTrue(littleEndian.getShort(2) < 0)

        // Balanced uses the same PCM16 encoding for its larger payload.
        val balanced = hexToBytes(TestVectors.audioPacket("balanced_pcm16_stereo").getString("payloadHex"))
        val balancedNative = PcmEndian.toLittleEndianPayload(balanced, AudioMode.BALANCED)
        assertEquals(1920, balancedNative.size)
        assertEquals("0080e8838380e984", balancedNative.copyOfRange(0, 8).toHex())
    }

    @Test
    fun float32VectorPayloadIsByteSwappedToNativeOrder() {
        val payload = hexToBytes(TestVectors.audioPacket("music_float32_stereo").getString("payloadHex"))
        val nativeOrder = PcmEndian.toLittleEndianPayload(payload, AudioMode.MUSIC)

        assertEquals(7680, payload.size)
        assertEquals(7680, nativeOrder.size)
        // First four samples (L0, R0, L1, R1) = 0.0, 0.5, 0.5, -1.0 in little-endian bytes.
        assertEquals("000000000000003f0000003f000080bf", nativeOrder.copyOfRange(0, 16).toHex())
        assertEquals("000000003f0000003f000000bf800000", payload.copyOfRange(0, 16).toHex())

        val bigEndian = ByteBuffer.wrap(payload).order(ByteOrder.BIG_ENDIAN)
        val littleEndian = ByteBuffer.wrap(nativeOrder).order(ByteOrder.LITTLE_ENDIAN)
        for (sample in 0 until payload.size / 4) {
            // Bit-exact comparison across every float sample.
            assertEquals(
                "float sample $sample",
                bigEndian.getInt(sample * 4),
                littleEndian.getInt(sample * 4),
            )
        }
        assertEquals(0.0, littleEndian.getFloat(0).toDouble(), 0.0)
        assertEquals(0.5, littleEndian.getFloat(4).toDouble(), 0.0)
        assertEquals(0.5, littleEndian.getFloat(8).toDouble(), 0.0)
        assertEquals(-1.0, littleEndian.getFloat(12).toDouble(), 0.0)
    }

    @Test
    fun swappingTwiceRestoresEveryVectorPayload() {
        for (index in 0 until TestVectors.audioPackets.length()) {
            val vector = TestVectors.audioPackets.getJSONObject(index)
            val mode = AudioMode.fromJson(vector.getString("mode"))!!
            val payload = hexToBytes(vector.getString("payloadHex"))
            val nativeOrder = PcmEndian.toLittleEndianPayload(payload, mode)
            val restored = if (mode.formatId == 1) {
                PcmEndian.swap16Copy(nativeOrder)
            } else {
                PcmEndian.swap32Copy(nativeOrder)
            }
            assertArrayEquals(vector.getString("name"), payload, restored)
        }
    }

    @Test
    fun inPlaceHelpersRespectRangesAndLeaveSourcesUntouched() {
        val bytes = byteArrayOf(0, 1, 2, 3, 4, 5, 6, 7)
        PcmEndian.swap16InPlace(bytes, 2, 4)
        assertArrayEquals(byteArrayOf(0, 1, 3, 2, 5, 4, 6, 7), bytes)
        PcmEndian.swap16InPlace(bytes, 2, 4)
        assertArrayEquals(byteArrayOf(0, 1, 2, 3, 4, 5, 6, 7), bytes)

        // Odd tails are left alone rather than shifting data.
        val odd = byteArrayOf(1, 2, 3)
        PcmEndian.swap16InPlace(odd)
        assertArrayEquals(byteArrayOf(2, 1, 3), odd)

        val six = byteArrayOf(1, 2, 3, 4, 5, 6)
        PcmEndian.swap32InPlace(six)
        assertArrayEquals(byteArrayOf(4, 3, 2, 1, 5, 6), six)

        expectThrows<IllegalArgumentException> { PcmEndian.swap16InPlace(ByteArray(4), 3, 2) }
        expectThrows<IllegalArgumentException> { PcmEndian.swap32InPlace(ByteArray(4), -1, 2) }

        val source = byteArrayOf(1, 2, 3, 4)
        val swapped = PcmEndian.swap32Copy(source)
        assertArrayEquals(byteArrayOf(4, 3, 2, 1), swapped)
        assertArrayEquals(byteArrayOf(1, 2, 3, 4), source)
    }

    @Test
    fun silencePayloadMatchesModeSizeAndIsAllZero() {
        for (mode in AudioMode.entries) {
            val silence = PcmEndian.silencePayload(mode)
            assertEquals(mode.payloadBytes, silence.size)
            assertTrue("mode ${mode.jsonName}", silence.all { it == 0.toByte() })
            assertArrayEquals(silence, PcmEndian.toLittleEndianPayload(silence, mode))
        }
    }

    @Test
    fun float32WirePayloadConvertsToNativeFloatsForAudioTrack() {
        val payload = hexToBytes(TestVectors.audioPacket("music_float32_stereo").getString("payloadHex"))
        val floats = PcmEndian.float32WireToNativeFloats(payload)

        assertEquals(payload.size / 4, floats.size)
        assertEquals(0.0f, floats[0], 0.0f)
        assertEquals(0.5f, floats[1], 0.0f)
        assertEquals(0.5f, floats[2], 0.0f)
        assertEquals(-1.0f, floats[3], 0.0f)

        // Every sample must be bit-exact with the big-endian wire float.
        val wire = ByteBuffer.wrap(payload).order(ByteOrder.BIG_ENDIAN).asFloatBuffer()
        for (i in floats.indices) {
            assertTrue(
                "float sample $i",
                java.lang.Float.floatToRawIntBits(wire.get(i)) == java.lang.Float.floatToRawIntBits(floats[i]),
            )
        }

        // Silence stays silent after conversion and the input is not mutated.
        val silence = ByteArray(AudioMode.MUSIC.payloadBytes)
        assertTrue(PcmEndian.float32WireToNativeFloats(silence).all { it == 0.0f })
        expectThrows<IllegalArgumentException> { PcmEndian.float32WireToNativeFloats(ByteArray(6)) }
        assertEquals("000000003f000000", payload.copyOfRange(0, 8).toHex())
    }
}
