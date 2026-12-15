package io.github.serina765p.hibiki.protocol

/**
 * Immutable model of one music-mode NACK datagram (§6.1).
 *
 * Layout (16-byte big-endian header):
 * ```
 *  0  magic[4]     "LSNK"
 *  4  version      uint8 = 1
 *  5  mode         uint8 = 2 (music)
 *  6  count        uint16 BE, 1..64
 *  8  sessionId    uint32 BE (non-zero)
 * 12  requestId    uint16 BE (incremented per datagram, wraps at 65536)
 * 14  reserved     uint16 BE = 0
 * 16  sequences[]  uint32 BE * count
 * ```
 *
 * Parsing preserves the sender's sequence order (the protocol forbids relying on it).
 * Building sorts and de-duplicates sequences into the canonical ascending form.
 */
data class NackPacket(
    val sessionId: Long,
    val requestId: Int,
    val sequences: List<Long>,
) {
    val count: Int get() = sequences.size

    fun headerBytes(): ByteArray {
        val header = ByteArray(Protocol.NACK_HEADER_BYTES)
        ByteOps.writeAscii(header, 0, Protocol.NACK_MAGIC)
        header[4] = Protocol.VERSION.toByte()
        header[5] = AudioMode.MUSIC.id.toByte()
        ByteOps.writeUInt16BE(header, 6, sequences.size)
        ByteOps.writeUInt32BE(header, 8, sessionId)
        ByteOps.writeUInt16BE(header, 12, requestId)
        ByteOps.writeUInt16BE(header, 14, 0)
        return header
    }

    fun toBytes(): ByteArray {
        val header = headerBytes()
        val out = ByteArray(header.size + sequences.size * 4)
        System.arraycopy(header, 0, out, 0, header.size)
        for ((index, sequence) in sequences.withIndex()) {
            ByteOps.writeUInt32BE(out, header.size + index * 4, sequence)
        }
        return out
    }

    companion object {
        fun build(sessionId: Long, requestId: Int, sequences: List<Long>): NackPacket {
            require(sessionId in 1L..Protocol.MAX_UINT32) { "sessionId out of range: $sessionId" }
            require(requestId in 0..Protocol.MAX_UINT16) { "requestId out of uint16 range: $requestId" }
            require(sequences.all { it in 0L..Protocol.MAX_UINT32 }) {
                "NACK sequence out of uint32 range"
            }
            val cleaned = sequences.distinct().sorted()
            require(cleaned.size in 1..Protocol.NACK_MAX_SEQUENCES) {
                "NACK must carry 1..${Protocol.NACK_MAX_SEQUENCES} sequences, got ${cleaned.size}"
            }
            return NackPacket(sessionId = sessionId, requestId = requestId, sequences = cleaned)
        }

        /**
         * Parses and validates a NACK datagram.
         *
         * Rejects bad magic, wrong version, mode != music, count outside 1..64,
         * zero sessionId, non-zero reserved field, and any length other than
         * `16 + 4 * count`.
         */
        fun parse(bytes: ByteArray): NackPacket {
            if (bytes.size < Protocol.NACK_HEADER_BYTES) {
                throw PacketFormatException("NACK datagram too short: ${bytes.size} bytes")
            }
            if (!ByteOps.matchesAscii(bytes, 0, Protocol.NACK_MAGIC)) {
                throw PacketFormatException("Bad NACK magic")
            }
            val version = bytes[4].toInt() and 0xFF
            if (version != Protocol.VERSION) {
                throw PacketFormatException("Unsupported NACK version: $version")
            }
            val modeId = bytes[5].toInt() and 0xFF
            if (modeId != AudioMode.MUSIC.id) {
                throw PacketFormatException("NACK mode must be music (2), got $modeId")
            }
            val count = ByteOps.readUInt16BE(bytes, 6)
            if (count !in 1..Protocol.NACK_MAX_SEQUENCES) {
                throw PacketFormatException("NACK count out of range: $count")
            }
            val sessionId = ByteOps.readUInt32BE(bytes, 8)
            if (sessionId == 0L) {
                throw PacketFormatException("NACK sessionId must be non-zero")
            }
            val requestId = ByteOps.readUInt16BE(bytes, 12)
            val reserved = ByteOps.readUInt16BE(bytes, 14)
            if (reserved != 0) {
                throw PacketFormatException("NACK reserved field must be zero, got $reserved")
            }
            val expectedSize = Protocol.NACK_HEADER_BYTES + count * 4
            if (bytes.size != expectedSize) {
                throw PacketFormatException("NACK datagram length ${bytes.size} != $expectedSize")
            }
            val sequences = ArrayList<Long>(count)
            for (i in 0 until count) {
                sequences.add(ByteOps.readUInt32BE(bytes, Protocol.NACK_HEADER_BYTES + i * 4))
            }
            return NackPacket(sessionId = sessionId, requestId = requestId, sequences = sequences)
        }

        fun tryParse(bytes: ByteArray): NackPacket? {
            return try {
                parse(bytes)
            } catch (_: PacketFormatException) {
                null
            }
        }
    }
}
