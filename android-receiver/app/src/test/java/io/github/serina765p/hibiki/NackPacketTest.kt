package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.NackPacket
import io.github.serina765p.hibiki.protocol.PacketFormatException
import io.github.serina765p.hibiki.protocol.Protocol
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Round-trip and rejection tests for the 16-byte big-endian LSNK NACK packet (§6.1). */
class NackPacketTest {
    @Test
    fun everyVectorNackRoundTripsByteForByte() {
        assertEquals(2, TestVectors.nackPackets.length())

        for (index in 0 until TestVectors.nackPackets.length()) {
            val vector = TestVectors.nackPackets.getJSONObject(index)
            val name = vector.getString("name")
            val header = hexToBytes(vector.getString("headerHex"))
            val wire = hexToBytes(vector.getString("packetHex"))
            val sequences = vector.getJSONArray("sequences").toLongList()

            assertEquals(name, Protocol.NACK_HEADER_BYTES, header.size)
            assertEquals(name, vector.getInt("packetBytes"), wire.size)
            assertEquals(name, Protocol.NACK_HEADER_BYTES + 4 * sequences.size, wire.size)
            assertArrayEquals(name, header, wire.copyOfRange(0, Protocol.NACK_HEADER_BYTES))
            assertEquals(name, 0, wire[14].toInt() and 0xFF)
            assertEquals(name, 0, wire[15].toInt() and 0xFF)
            assertEquals(name, Protocol.VERSION, wire[4].toInt() and 0xFF)
            assertEquals(name, AudioMode.MUSIC.id, wire[5].toInt() and 0xFF)

            val parsed = NackPacket.parse(wire)
            assertEquals(name, vector.getLong("sessionId"), parsed.sessionId)
            assertEquals(name, vector.getInt("requestId"), parsed.requestId)
            assertEquals(name, vector.getInt("count"), parsed.count)
            assertEquals(name, sequences, parsed.sequences)
            assertArrayEquals(name, header, parsed.headerBytes())
            assertArrayEquals(name, wire, parsed.toBytes())

            val rebuilt = NackPacket.build(parsed.sessionId, parsed.requestId, parsed.sequences)
            assertArrayEquals(name, wire, rebuilt.toBytes())
        }
    }

    @Test
    fun buildSortsDeduplicatesAndEnforcesCountLimits() {
        val packet = NackPacket.build(42L, 7, listOf(1602L, 1598L, 1599L, 1601L, 1598L))
        assertEquals(listOf(1598L, 1599L, 1601L, 1602L), packet.sequences)
        assertEquals(4, packet.count)
        assertEquals(32, packet.toBytes().size)

        // requestId is an unsigned 16-bit counter; both ends of its range are legal.
        assertEquals(0, NackPacket.parse(NackPacket.build(42L, 0, listOf(1L)).toBytes()).requestId)
        assertEquals(65535, NackPacket.parse(NackPacket.build(42L, 65535, listOf(1L)).toBytes()).requestId)

        // Maximum of 64 sequences => 16 + 4 * 64 = 272 bytes.
        val seqs64 = (0L until 64L).toList()
        val maxPacket = NackPacket.build(42L, 0, seqs64)
        assertEquals(64, maxPacket.count)
        assertEquals(272, maxPacket.toBytes().size)
        assertEquals(Protocol.NACK_HEADER_BYTES + 4 * Protocol.NACK_MAX_SEQUENCES, maxPacket.toBytes().size)
        assertEquals(seqs64, NackPacket.parse(maxPacket.toBytes()).sequences)
        assertTrue(maxPacket.toBytes().size <= 272)

        expectThrows<IllegalArgumentException> { NackPacket.build(42L, 0, (0L until 65L).toList()) }
        expectThrows<IllegalArgumentException> { NackPacket.build(42L, 0, emptyList()) }
        expectThrows<IllegalArgumentException> { NackPacket.build(0L, 0, listOf(1L)) }
        expectThrows<IllegalArgumentException> { NackPacket.build(42L, -1, listOf(1L)) }
        expectThrows<IllegalArgumentException> { NackPacket.build(42L, 65536, listOf(1L)) }
        expectThrows<IllegalArgumentException> { NackPacket.build(42L, 0, listOf(0x1_0000_0000L)) }
    }

    @Test
    fun unsignedExtremesRoundTrip() {
        val packet = NackPacket.build(
            sessionId = 0xFFFFFFFFL,
            requestId = 65535,
            sequences = listOf(0xFFFFFFFFL, 0L, 1L, 0x80000000L),
        )
        assertEquals(listOf(0L, 1L, 0x80000000L, 0xFFFFFFFFL), packet.sequences)
        val parsed = NackPacket.parse(packet.toBytes())
        assertEquals(0xFFFFFFFFL, parsed.sessionId)
        assertEquals(65535, parsed.requestId)
        assertEquals(listOf(0L, 1L, 0x80000000L, 0xFFFFFFFFL), parsed.sequences)
        assertArrayEquals(packet.toBytes(), parsed.toBytes())
    }

    @Test
    fun parsePreservesWireOrderAndDoesNotDependOnIt() {
        // Rewrite the four sequence slots of the multi-sequence vector in reverse order.
        val wire = hexToBytes(TestVectors.nackPacket("nack_music_multiple").getString("packetHex"))
        val reordered = wire.copyOf()
        val descending = listOf(1602L, 1601L, 1599L, 1598L)
        for (i in descending.indices) {
            val base = Protocol.NACK_HEADER_BYTES + i * 4
            val value = descending[i]
            reordered[base] = ((value ushr 24) and 0xFF).toByte()
            reordered[base + 1] = ((value ushr 16) and 0xFF).toByte()
            reordered[base + 2] = ((value ushr 8) and 0xFF).toByte()
            reordered[base + 3] = (value and 0xFF).toByte()
        }
        val parsed = NackPacket.parse(reordered)
        // The receiver must not rely on order: parse keeps exactly what was sent.
        assertEquals(descending, parsed.sequences)
        // Canonical sorting only happens when building.
        assertEquals(descending.reversed(), NackPacket.build(parsed.sessionId, parsed.requestId, parsed.sequences).sequences)
    }

    @Test
    fun rejectsMalformedNackPackets() {
        val good = hexToBytes(TestVectors.nackPacket("nack_music_single").getString("packetHex"))
        assertEquals(20, good.size)

        fun mutated(block: (ByteArray) -> Unit): ByteArray = good.copyOf().also(block)

        // Bad magic / version / mode (only music is valid in v1).
        expectThrows<PacketFormatException> { NackPacket.parse(mutated { it[0] = 'X'.code.toByte() }) }
        expectThrows<PacketFormatException> { NackPacket.parse(mutated { it[4] = 2.toByte() }) }
        expectThrows<PacketFormatException> { NackPacket.parse(mutated { it[5] = AudioMode.LOW.id.toByte() }) }
        expectThrows<PacketFormatException> { NackPacket.parse(mutated { it[5] = AudioMode.BALANCED.id.toByte() }) }
        // count = 0.
        expectThrows<PacketFormatException> {
            NackPacket.parse(mutated { it[6] = 0.toByte(); it[7] = 0.toByte() })
        }
        // count = 65 (even with a matching oversized body).
        val count65 = ByteArray(Protocol.NACK_HEADER_BYTES + 4 * 65)
        System.arraycopy(good, 0, count65, 0, Protocol.NACK_HEADER_BYTES)
        count65[6] = 0.toByte()
        count65[7] = 65.toByte()
        expectThrows<PacketFormatException> { NackPacket.parse(count65) }
        // Zero sessionId.
        expectThrows<PacketFormatException> {
            NackPacket.parse(
                mutated {
                    it[8] = 0.toByte()
                    it[9] = 0.toByte()
                    it[10] = 0.toByte()
                    it[11] = 0.toByte()
                },
            )
        }
        // Non-zero reserved field.
        expectThrows<PacketFormatException> {
            NackPacket.parse(mutated { it[14] = 0.toByte(); it[15] = 1.toByte() })
        }
        // Length must be exactly 16 + 4 * count.
        expectThrows<PacketFormatException> { NackPacket.parse(good.copyOf(good.size - 1)) }
        expectThrows<PacketFormatException> { NackPacket.parse(good + byteArrayOf(0)) }
        expectThrows<PacketFormatException> { NackPacket.parse(ByteArray(Protocol.NACK_HEADER_BYTES - 1)) }
        expectThrows<PacketFormatException> { NackPacket.parse(ByteArray(0)) }

        assertNull(NackPacket.tryParse(good.copyOf(good.size - 1)))
        assertNull(NackPacket.tryParse(ByteArray(2)))
        assertTrue(NackPacket.tryParse(good) != null)
    }
}
