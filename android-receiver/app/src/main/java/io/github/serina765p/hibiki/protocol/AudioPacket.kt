package io.github.serina765p.hibiki.protocol

/**
 * Immutable model of one UDP audio datagram (§5.1).
 *
 * Layout (28-byte big-endian header):
 * ```
 *  0  magic[4]        "LSPK"
 *  4  version         uint8  = 1
 *  5  mode            uint8  = 0/1/2
 *  6  format          uint8  = 1 (PCM16BE) / 2 (FLOAT32BE)
 *  7  flags           uint8  bit0 = SILENCE, bit1 = RETRANSMIT
 *  8  sessionId       uint32 BE
 * 12  sequence        uint32 BE
 * 16  timestampUs     uint64 BE
 * 24  frameCount      uint16 BE
 * 26  payloadLength   uint16 BE
 * 28  payload[...]    big-endian interleaved stereo samples
 * ```
 *
 * The payload is kept in wire (big-endian) form; AudioTrack converts it to the
 * host's little-endian order in PcmEndian right before playback.
 */
data class AudioPacket(
    val mode: AudioMode,
    val format: AudioFormat,
    val flags: Int,
    val sessionId: Long,
    val sequence: Long,
    val timestampUs: Long,
    val frameCount: Int,
    val payloadLength: Int,
    val payload: ByteArray,
) {
    val isSilence: Boolean get() = (flags and Protocol.FLAG_SILENCE) != 0

    val isRetransmit: Boolean get() = (flags and Protocol.FLAG_RETRANSMIT) != 0

    /** True when this datagram belongs to the supplied session and mode. */
    fun isForSession(sessionId: Long, mode: AudioMode): Boolean {
        return this.sessionId == sessionId && this.mode == mode && format == mode.format
    }

    /** Serializes the 28-byte header, big-endian. */
    fun headerBytes(): ByteArray {
        val header = ByteArray(Protocol.AUDIO_HEADER_BYTES)
        ByteOps.writeAscii(header, 0, Protocol.AUDIO_MAGIC)
        header[4] = Protocol.VERSION.toByte()
        header[5] = mode.id.toByte()
        header[6] = format.id.toByte()
        header[7] = (flags and 0xFF).toByte()
        ByteOps.writeUInt32BE(header, 8, sessionId)
        ByteOps.writeUInt32BE(header, 12, sequence)
        ByteOps.writeUInt64BE(header, 16, timestampUs)
        ByteOps.writeUInt16BE(header, 24, frameCount)
        ByteOps.writeUInt16BE(header, 26, payloadLength)
        return header
    }

    /** Serializes header + payload exactly as it appears on the wire. */
    fun toBytes(): ByteArray {
        val header = headerBytes()
        val out = ByteArray(header.size + payload.size)
        System.arraycopy(header, 0, out, 0, header.size)
        System.arraycopy(payload, 0, out, header.size, payload.size)
        return out
    }

    companion object {
        /**
         * Parses and fully validates one audio datagram.
         *
         * Rejects wrong magic, unsupported version, unknown mode/format, an illegal
         * mode/format pairing, mismatched frameCount or payloadLength, and any length
         * other than `28 + payloadLength`.
         */
        fun parse(bytes: ByteArray): AudioPacket {
            if (bytes.size < Protocol.AUDIO_HEADER_BYTES) {
                throw PacketFormatException("Audio datagram too short: ${bytes.size} bytes")
            }
            if (!ByteOps.matchesAscii(bytes, 0, Protocol.AUDIO_MAGIC)) {
                throw PacketFormatException("Bad audio magic")
            }
            val version = bytes[4].toInt() and 0xFF
            if (version != Protocol.VERSION) {
                throw PacketFormatException("Unsupported audio version: $version")
            }
            val modeId = bytes[5].toInt() and 0xFF
            val mode = AudioMode.fromId(modeId)
                ?: throw PacketFormatException("Unknown audio mode id: $modeId")
            val formatId = bytes[6].toInt() and 0xFF
            val format = AudioFormat.fromId(formatId)
                ?: throw PacketFormatException("Unknown audio format id: $formatId")
            if (format != mode.format) {
                throw PacketFormatException(
                    "Mode ${mode.jsonName} requires format ${mode.formatName}, got ${format.jsonName}",
                )
            }
            val flags = bytes[7].toInt() and 0xFF
            val sessionId = ByteOps.readUInt32BE(bytes, 8)
            val sequence = ByteOps.readUInt32BE(bytes, 12)
            val timestampUs = ByteOps.readUInt64BE(bytes, 16)
            val frameCount = ByteOps.readUInt16BE(bytes, 24)
            val payloadLength = ByteOps.readUInt16BE(bytes, 26)
            if (frameCount != mode.frameCount) {
                throw PacketFormatException(
                    "Unexpected frameCount $frameCount for mode ${mode.jsonName} (expected ${mode.frameCount})",
                )
            }
            if (payloadLength != mode.payloadBytes) {
                throw PacketFormatException(
                    "Unexpected payloadLength $payloadLength for mode ${mode.jsonName} (expected ${mode.payloadBytes})",
                )
            }
            if (bytes.size != Protocol.AUDIO_HEADER_BYTES + payloadLength) {
                throw PacketFormatException(
                    "Audio datagram length ${bytes.size} != ${Protocol.AUDIO_HEADER_BYTES + payloadLength}",
                )
            }
            val payload = bytes.copyOfRange(Protocol.AUDIO_HEADER_BYTES, bytes.size)
            return AudioPacket(
                mode = mode,
                format = format,
                flags = flags,
                sessionId = sessionId,
                sequence = sequence,
                timestampUs = timestampUs,
                frameCount = frameCount,
                payloadLength = payloadLength,
                payload = payload,
            )
        }

        fun tryParse(bytes: ByteArray): AudioPacket? {
            return try {
                parse(bytes)
            } catch (_: PacketFormatException) {
                null
            }
        }

        /** Builds a canonical datagram for [mode] from a big-endian PCM payload. */
        fun build(
            mode: AudioMode,
            sessionId: Long,
            sequence: Long,
            timestampUs: Long,
            flags: Int = 0,
            payload: ByteArray,
        ): AudioPacket {
            require(sessionId in 0L..Protocol.MAX_UINT32) { "sessionId out of uint32 range: $sessionId" }
            require(sequence in 0L..Protocol.MAX_UINT32) { "sequence out of uint32 range: $sequence" }
            require(flags in 0..0xFF) { "flags out of uint8 range: $flags" }
            require(payload.size == mode.payloadBytes) {
                "Payload must be ${mode.payloadBytes} bytes for mode ${mode.jsonName}, got ${payload.size}"
            }
            return AudioPacket(
                mode = mode,
                format = mode.format,
                flags = flags,
                sessionId = sessionId,
                sequence = sequence,
                timestampUs = timestampUs,
                frameCount = mode.frameCount,
                payloadLength = mode.payloadBytes,
                payload = payload.copyOf(),
            )
        }
    }
}
