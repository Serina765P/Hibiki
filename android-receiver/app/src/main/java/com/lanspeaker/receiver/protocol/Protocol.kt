package com.lanspeaker.receiver.protocol

/**
 * Frozen LAN-Speaker protocol v1 constants. The single in-app source of truth for
 * ports, magic strings, header sizes, timings and the three mode parameter sets.
 *
 * Values mirror docs/protocol.md (sections 1, 2, 3, 4, 5, 6, 7 and Appendix B) and are
 * verified against docs/test-vectors.json by ProtocolConstantsTest.
 */
object Protocol {
    const val VERSION: Int = 1

    const val DISCOVERY_PORT: Int = 47820
    const val CONTROL_PORT: Int = 47821
    const val AUDIO_PORT: Int = 47822

    const val SAMPLE_RATE: Int = 48000
    const val CHANNELS: Int = 2

    const val AUDIO_MAGIC: String = "LSPK"
    const val NACK_MAGIC: String = "LSNK"
    const val DISCOVERY_MAGIC: String = "LAN-SPEAKER"

    const val AUDIO_HEADER_BYTES: Int = 28
    const val NACK_HEADER_BYTES: Int = 16
    const val NACK_MAX_SEQUENCES: Int = 64

    const val FLAG_SILENCE: Int = 0x01
    const val FLAG_RETRANSMIT: Int = 0x02

    const val RETRANSMIT_WINDOW_MS: Int = 600
    const val RETRANSMIT_WINDOW_PACKETS: Int = 30

    const val DISCOVERY_REQUEST_INTERVAL_MS: Int = 2000
    const val DISCOVERY_DEVICE_EXPIRY_MS: Int = 7000
    const val DISCOVERY_MAX_DATAGRAM_BYTES: Int = 1200

    const val CONTROL_MAX_LINE_BYTES: Int = 4096
    const val HANDSHAKE_TIMEOUT_MS: Int = 3000
    const val HEARTBEAT_INTERVAL_MS: Int = 1000
    const val IDLE_TIMEOUT_MS: Int = 5000
    const val STATS_INTERVAL_MS: Int = 500
    const val MODE_SWITCH_TIMEOUT_MS: Int = 2000

    const val NACK_MAX_ATTEMPTS: Int = 3
    const val NACK_RETRY_INTERVAL_MS: Int = 25

    const val MAX_UINT32: Long = 0xFFFFFFFFL
    const val MAX_UINT16: Int = 0xFFFF

    const val DEVICE_ID_PATTERN: String = "^[A-Za-z0-9._:-]+$"
    val DEVICE_ID_REGEX: Regex = Regex(DEVICE_ID_PATTERN)

    const val DEVICE_ID_MIN_LENGTH: Int = 1
    const val DEVICE_ID_MAX_LENGTH: Int = 64
    const val DEVICE_NAME_MIN_LENGTH: Int = 1
    const val DEVICE_NAME_MAX_LENGTH: Int = 80
    const val REQUEST_ID_MIN_LENGTH: Int = 1
    const val REQUEST_ID_MAX_LENGTH: Int = 64
    const val BYE_REASON_MAX_LENGTH: Int = 64
    const val ERROR_MESSAGE_MAX_LENGTH: Int = 200

    /** Canonical discovery `modes` array and handshake scheduling order. */
    val MODE_ORDER: List<String> = listOf("low", "balanced", "music")
}

/** JSON name, binary header id, format and timing parameters of one playback mode (§2). */
enum class AudioMode(
    val jsonName: String,
    val id: Int,
    val format: AudioFormat,
    val packetMs: Int,
    val frameCount: Int,
    val payloadBytes: Int,
    val packetsPerSecond: Int,
    val bitrateBps: Int,
    val initialTargetMs: Int,
    val targetMinMs: Int,
    val targetMaxMs: Int,
    val maxBufferMs: Int,
    val nackEnabled: Boolean,
) {
    LOW(
        jsonName = "low",
        id = 0,
        format = AudioFormat.PCM16,
        packetMs = 5,
        frameCount = 240,
        payloadBytes = 960,
        packetsPerSecond = 200,
        bitrateBps = 1_536_000,
        initialTargetMs = 20,
        targetMinMs = 15,
        targetMaxMs = 25,
        maxBufferMs = 40,
        nackEnabled = false,
    ),
    BALANCED(
        jsonName = "balanced",
        id = 1,
        format = AudioFormat.PCM16,
        packetMs = 10,
        frameCount = 480,
        payloadBytes = 1920,
        packetsPerSecond = 100,
        bitrateBps = 1_536_000,
        initialTargetMs = 60,
        targetMinMs = 50,
        targetMaxMs = 80,
        maxBufferMs = 120,
        nackEnabled = false,
    ),
    MUSIC(
        jsonName = "music",
        id = 2,
        format = AudioFormat.FLOAT32,
        packetMs = 20,
        frameCount = 960,
        payloadBytes = 7680,
        packetsPerSecond = 50,
        bitrateBps = 3_072_000,
        initialTargetMs = 320,
        targetMinMs = 300,
        targetMaxMs = 400,
        maxBufferMs = 600,
        nackEnabled = true,
    ),
    ;

    val formatId: Int get() = format.id
    val formatName: String get() = format.jsonName

    /** Full UDP datagram size: 28-byte header + PCM payload (988 / 1948 / 7708). */
    val packetBytes: Int get() = Protocol.AUDIO_HEADER_BYTES + payloadBytes

    companion object {
        fun fromJson(name: String?): AudioMode? = entries.firstOrNull { it.jsonName == name }

        fun fromId(id: Int): AudioMode? = entries.firstOrNull { it.id == id }

        val ALL_JSON_NAMES: List<String> = entries.map { it.jsonName }
    }
}

/** Sample encoding used in UDP audio payloads. */
enum class AudioFormat(val id: Int, val jsonName: String, val bytesPerSample: Int) {
    PCM16(1, "pcm16", 2),
    FLOAT32(2, "float32", 4),
    ;

    companion object {
        fun fromId(id: Int): AudioFormat? = entries.firstOrNull { it.id == id }

        fun fromJson(name: String?): AudioFormat? = entries.firstOrNull { it.jsonName == name }
    }
}

/** `code` values carried by control-channel `error` messages (§4.4). */
enum class ErrorCode(val wire: String) {
    BAD_JSON("badJson"),
    UNSUPPORTED_VERSION("unsupportedVersion"),
    BAD_MESSAGE("badMessage"),
    BUSY("busy"),
    INVALID_MODE("invalidMode"),
    SWITCH_IN_PROGRESS("switchInProgress"),
    TIMEOUT("timeout"),
    INTERNAL_ERROR("internalError"),
    ;

    companion object {
        fun fromWire(value: String?): ErrorCode? = entries.firstOrNull { it.wire == value }
    }
}

/** `error` values carried by rejected `modeChanged` messages (§4.3). */
enum class ModeSwitchError(val wire: String) {
    INVALID_MODE("invalidMode"),
    SWITCH_IN_PROGRESS("switchInProgress"),
    INTERNAL_ERROR("internalError"),
    ;

    companion object {
        fun fromWire(value: String?): ModeSwitchError? = entries.firstOrNull { it.wire == value }
    }
}

/** Thrown by binary packet codecs when a datagram violates the frozen wire format. */
class PacketFormatException(message: String) : Exception(message)
