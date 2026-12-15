package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.AudioPacket
import io.github.serina765p.hibiki.protocol.PacketFormatException
import io.github.serina765p.hibiki.protocol.Protocol
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Round-trip, field and rejection tests for the 28-byte big-endian UDP audio packet (§5.1). */
class AudioPacketTest {
    @Test
    fun everyVectorAudioPacketRoundTripsByteForByte() {
        assertEquals(5, TestVectors.audioPackets.length())

        for (index in 0 until TestVectors.audioPackets.length()) {
            val vector = TestVectors.audioPackets.getJSONObject(index)
            val name = vector.getString("name")
            val header = hexToBytes(vector.getString("headerHex"))
            val payload = hexToBytes(vector.getString("payloadHex"))
            val wire = hexToBytes(vector.getString("packetHex"))

            assertEquals("$name header length", Protocol.AUDIO_HEADER_BYTES, header.size)
            assertEquals("$name header+payload", wire.size, header.size + payload.size)
            assertEquals("$name packetBytes", vector.getInt("packetBytes"), wire.size)
            assertArrayEquals("$name header+payload vs packet", wire, header + payload)

            val parsed = AudioPacket.parse(wire)
            assertEquals(name, vector.getString("mode"), parsed.mode.jsonName)
            assertEquals(name, vector.getInt("modeId"), parsed.mode.id)
            assertEquals(name, vector.getString("format"), parsed.format.jsonName)
            assertEquals(name, vector.getInt("formatId"), parsed.format.id)
            assertEquals(name, vector.getInt("flags"), parsed.flags)
            assertEquals(name, vector.getLong("sessionId"), parsed.sessionId)
            assertEquals(name, vector.getLong("sequence"), parsed.sequence)
            assertEquals(name, vector.getLong("timestampUs"), parsed.timestampUs)
            assertEquals(name, vector.getInt("frameCount"), parsed.frameCount)
            assertEquals(name, vector.getInt("payloadLength"), parsed.payloadLength)
            assertArrayEquals("$name payload", payload, parsed.payload)

            val flags = vector.getInt("flags")
            assertEquals(name, (flags and Protocol.FLAG_SILENCE) != 0, parsed.isSilence)
            assertEquals(name, (flags and Protocol.FLAG_RETRANSMIT) != 0, parsed.isRetransmit)

            assertArrayEquals("$name headerBytes()", header, parsed.headerBytes())
            assertArrayEquals("$name toBytes()", wire, parsed.toBytes())
            assertTrue(name, parsed.isForSession(parsed.sessionId, parsed.mode))
            assertFalse(name, parsed.isForSession(parsed.sessionId + 1L, parsed.mode))

            // parse(header + payload) is identical to parse(packetHex).
            assertArrayEquals(wire, AudioPacket.parse(header + payload).toBytes())

            // Build from parsed fields reproduces every byte.
            val rebuilt = AudioPacket.build(
                mode = parsed.mode,
                sessionId = parsed.sessionId,
                sequence = parsed.sequence,
                timestampUs = parsed.timestampUs,
                flags = parsed.flags,
                payload = parsed.payload,
            )
            assertArrayEquals("$name rebuilt packet", wire, rebuilt.toBytes())
            assertArrayEquals("$name rebuilt header", header, rebuilt.headerBytes())
            assertEquals(name, parsed.sessionId, rebuilt.sessionId)
            assertEquals(name, parsed.sequence, rebuilt.sequence)
            assertEquals(name, parsed.timestampUs, rebuilt.timestampUs)
            assertEquals(name, parsed.flags, rebuilt.flags)
        }
    }

    @Test
    fun vectorMetadataHighlightsGoldenCases() {
        // Silence keep-alive packet: zero payload, FLAG_SILENCE, sequence 0.
        val silence = AudioPacket.parse(hexToBytes(TestVectors.audioPacket("low_silence_heartbeat").getString("packetHex")))
        assertTrue(silence.isSilence)
        assertFalse(silence.isRetransmit)
        assertEquals(0L, silence.sequence)
        assertEquals(0x12345678L, silence.sessionId)
        assertEquals(1_000_000L, silence.timestampUs)
        assertTrue(silence.payload.all { it == 0.toByte() })

        // sessionId above 2^31 must stay unsigned.
        val balanced = AudioPacket.parse(
            hexToBytes(TestVectors.audioPacket("balanced_pcm16_stereo").getString("packetHex")),
        )
        assertEquals(0xF1234567L, balanced.sessionId)
        assertTrue(balanced.sessionId > 0x7FFFFFFFL)
        assertEquals(77L, balanced.sequence)
        assertEquals(250_000L, balanced.timestampUs)
        assertEquals(AudioMode.BALANCED, balanced.mode)

        // 64-bit timestamp above Int.MAX_VALUE.
        val music = AudioPacket.parse(
            hexToBytes(TestVectors.audioPacket("music_float32_stereo").getString("packetHex")),
        )
        assertEquals(9_000_000_000L, music.timestampUs)
        assertTrue(music.timestampUs > Int.MAX_VALUE.toLong())
        assertEquals(1600L, music.sequence)

        // Retransmit flag.
        val retransmit = AudioPacket.parse(
            hexToBytes(TestVectors.audioPacket("music_float32_retransmit").getString("packetHex")),
        )
        assertTrue(retransmit.isRetransmit)
        assertFalse(retransmit.isSilence)
        assertEquals(Protocol.FLAG_RETRANSMIT, retransmit.flags)
        assertEquals(1599L, retransmit.sequence)
    }

    @Test
    fun unsignedSessionAndSequenceExtremesSurviveWireFormat() {
        val packet = makePacket(
            mode = AudioMode.LOW,
            sequence = 0xFFFFFFFFL,
            sessionId = 0xFFFFFFFFL,
            flags = 0,
        )
        val parsed = AudioPacket.parse(packet.toBytes())
        assertEquals(0xFFFFFFFFL, parsed.sessionId)
        assertEquals(0xFFFFFFFFL, parsed.sequence)
        assertArrayEquals(packet.toBytes(), parsed.toBytes())

        val zero = makePacket(mode = AudioMode.MUSIC, sequence = 0L, sessionId = 1L)
        val parsedZero = AudioPacket.parse(zero.toBytes())
        assertEquals(1L, parsedZero.sessionId)
        assertEquals(0L, parsedZero.sequence)
        assertEquals(960, parsedZero.frameCount)
        assertEquals(7680, parsedZero.payloadLength)
        assertEquals(7708, parsedZero.toBytes().size)
    }

    @Test
    fun rejectsMalformedAudioPackets() {
        val low = hexToBytes(TestVectors.audioPacket("low_pcm16_stereo").getString("packetHex"))
        val music = hexToBytes(TestVectors.audioPacket("music_float32_stereo").getString("packetHex"))

        fun mutated(source: ByteArray, block: (ByteArray) -> Unit): ByteArray =
            source.copyOf().also(block)

        // Wrong magic.
        expectThrows<PacketFormatException> { AudioPacket.parse(mutated(low) { it[0] = 'X'.code.toByte() }) }
        expectThrows<PacketFormatException> { AudioPacket.parse(mutated(low) { it[3] = 0.toByte() }) }
        // Wrong version.
        expectThrows<PacketFormatException> { AudioPacket.parse(mutated(low) { it[4] = 2.toByte() }) }
        expectThrows<PacketFormatException> { AudioPacket.parse(mutated(low) { it[4] = 0.toByte() }) }
        // Unknown mode / format ids.
        expectThrows<PacketFormatException> { AudioPacket.parse(mutated(low) { it[5] = 7.toByte() }) }
        expectThrows<PacketFormatException> { AudioPacket.parse(mutated(low) { it[6] = 9.toByte() }) }
        // Illegal mode/format pairings.
        expectThrows<PacketFormatException> { AudioPacket.parse(mutated(low) { it[6] = 2.toByte() }) }
        expectThrows<PacketFormatException> { AudioPacket.parse(mutated(music) { it[6] = 1.toByte() }) }
        // Frame count does not match the mode (240 -> 239).
        expectThrows<PacketFormatException> { AudioPacket.parse(mutated(low) { it[25] = 0xEF.toByte() }) }
        // Payload length does not match the mode (960 -> 1216).
        expectThrows<PacketFormatException> { AudioPacket.parse(mutated(low) { it[26] = 0x04.toByte() }) }
        // Exact length rules.
        expectThrows<PacketFormatException> { AudioPacket.parse(low.copyOf(low.size - 1)) }
        expectThrows<PacketFormatException> { AudioPacket.parse(low + byteArrayOf(0)) }
        expectThrows<PacketFormatException> { AudioPacket.parse(low.copyOf(Protocol.AUDIO_HEADER_BYTES - 1)) }
        expectThrows<PacketFormatException> { AudioPacket.parse(ByteArray(0)) }
        // Padding of one extra zero byte must not be accepted for the music packet either.
        expectThrows<PacketFormatException> { AudioPacket.parse(music + byteArrayOf(0)) }

        assertNull(AudioPacket.tryParse(low.copyOf(low.size - 1)))
        assertNull(AudioPacket.tryParse(ByteArray(3)))
        assertNotNull(AudioPacket.tryParse(low))
    }

    @Test
    fun unknownFlagBitsAreIgnoredButPreserved() {
        val packet = makePacket(
            mode = AudioMode.LOW,
            sequence = 3L,
            flags = 0x81,
        )
        val parsed = AudioPacket.parse(packet.toBytes())
        assertEquals(0x81, parsed.flags)
        assertTrue(parsed.isSilence)
        assertFalse(parsed.isRetransmit)
        // Receivers ignore bits 2..7; serialization keeps the byte so round-trips are exact.
        assertEquals(0x81, parsed.toBytes()[7].toInt() and 0xFF)

        val both = AudioPacket.parse(makePacket(AudioMode.MUSIC, 9L, flags = 0x83).toBytes())
        assertTrue(both.isSilence)
        assertTrue(both.isRetransmit)
        assertEquals(0x83, both.flags)
    }

    @Test
    fun buildValidatesArguments() {
        expectThrows<IllegalArgumentException> {
            AudioPacket.build(AudioMode.LOW, 1L, 0L, 0L, 0, ByteArray(3))
        }
        expectThrows<IllegalArgumentException> {
            AudioPacket.build(AudioMode.LOW, -1L, 0L, 0L, 0, ByteArray(AudioMode.LOW.payloadBytes))
        }
        expectThrows<IllegalArgumentException> {
            AudioPacket.build(AudioMode.LOW, 1L, 0x1_0000_0000L, 0L, 0, ByteArray(AudioMode.LOW.payloadBytes))
        }
        expectThrows<IllegalArgumentException> {
            AudioPacket.build(AudioMode.LOW, 0x1_0000_0000L, 0L, 0L, 0, ByteArray(AudioMode.LOW.payloadBytes))
        }
        expectThrows<IllegalArgumentException> {
            AudioPacket.build(AudioMode.LOW, 1L, 0L, 0L, 300, ByteArray(AudioMode.LOW.payloadBytes))
        }
        // Valid boundary values.
        val built = AudioPacket.build(
            AudioMode.BALANCED,
            0xFFFFFFFFL,
            0xFFFFFFFFL,
            Long.MIN_VALUE,
            0xFF,
            ByteArray(AudioMode.BALANCED.payloadBytes),
        )
        assertEquals(0xFFFFFFFFL, built.sessionId)
        assertEquals(0xFFFFFFFFL, built.sequence)
        assertEquals(0xFF, built.flags)
        assertEquals(1948, built.toBytes().size)
    }
}
