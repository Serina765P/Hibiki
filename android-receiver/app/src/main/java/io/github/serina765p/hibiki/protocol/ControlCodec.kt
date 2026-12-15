package io.github.serina765p.hibiki.protocol

import org.json.JSONException
import org.json.JSONObject

/**
 * Raised by [ControlCodec.parse] with the protocol error code that should be sent to
 * the peer before closing the connection.
 */
class ControlException(
    val code: ErrorCode,
    message: String,
    val requestId: String? = null,
) : Exception(message)

/** Typed model of every line that can appear on the TCP control channel (§4). */
sealed interface ControlMessage {
    data class Hello(
        val deviceId: String,
        val deviceName: String,
        val sessionId: Long,
        val preferredMode: AudioMode,
    ) : ControlMessage

    data class HelloAck(
        val deviceId: String,
        val deviceName: String,
        val sessionId: Long,
        val mode: AudioMode,
        val udpAudioPort: Int,
        val sampleRate: Int,
        val channels: Int,
        val format: AudioFormat,
    ) : ControlMessage

    /**
     * `setMode` request. [requestedMode] is the raw string from the wire; [mode] is
     * null when that string is not one of low/balanced/music. The receiver answers
     * such a request with `modeChanged(ok:false, error:"invalidMode")` and keeps the
     * connection open, as required by §4.3.
     */
    data class SetMode(
        val requestId: String,
        val requestedMode: String,
        val mode: AudioMode?,
    ) : ControlMessage

    data class ModeChanged(
        val requestId: String,
        val mode: AudioMode,
        val ok: Boolean,
        val error: ModeSwitchError?,
    ) : ControlMessage

    data class Heartbeat(
        val seq: Long,
        val clientTimeMs: Long,
    ) : ControlMessage

    data class Stats(
        val mode: AudioMode,
        val playing: Boolean,
        val bufferMs: Double,
        val latencyMs: Double,
        val jitterMs: Double,
        val packetsReceived: Long,
        val packetsLost: Long,
        val packetsRecovered: Long,
        val nackRequests: Long,
        val underruns: Long,
    ) : ControlMessage

    data class Bye(
        val reason: String?,
    ) : ControlMessage

    data class Error(
        val code: ErrorCode,
        val message: String,
        val requestId: String?,
    ) : ControlMessage
}

/**
 * NDJSON control-message codec (§4.4, Appendix A).
 *
 * [parse] is strict about JSON types: required fields must be present, integers must
 * be JSON integers (never strings/fractions), booleans must be JSON booleans, and
 * `modeChanged` must carry `error` exactly when `ok` is false. Unknown fields are
 * ignored. Errors are reported as [ControlException] carrying the `error` code to
 * send back (`badJson`, `badMessage`, `unsupportedVersion`, `invalidMode`).
 */
object ControlCodec {
    private const val MAX_MODE_STRING = Protocol.CONTROL_MAX_LINE_BYTES

    // ------------------------------------------------------------------ parsing

    fun parse(line: String): ControlMessage {
        if (line.toByteArray(Charsets.UTF_8).size > Protocol.CONTROL_MAX_LINE_BYTES) {
            throw ControlException(
                ErrorCode.BAD_MESSAGE,
                "Control line exceeds ${Protocol.CONTROL_MAX_LINE_BYTES} bytes.",
            )
        }
        val obj = try {
            JSONObject(line)
        } catch (_: JSONException) {
            throw ControlException(ErrorCode.BAD_JSON, "Malformed JSON line.")
        }
        val type = try {
            JsonFields.requireString(obj, "type", 1, 64)
        } catch (_: JsonValidationException) {
            throw ControlException(ErrorCode.BAD_MESSAGE, "Missing or invalid 'type' field.")
        }
        return try {
            when (type) {
                "hello" -> parseHello(obj)
                "helloAck" -> parseHelloAck(obj)
                "setMode" -> parseSetMode(obj)
                "modeChanged" -> parseModeChanged(obj)
                "heartbeat" -> parseHeartbeat(obj)
                "stats" -> parseStats(obj)
                "bye" -> parseBye(obj)
                "error" -> parseError(obj)
                else -> throw ControlException(ErrorCode.BAD_MESSAGE, "Unknown message type '$type'.")
            }
        } catch (e: JsonValidationException) {
            throw ControlException(ErrorCode.BAD_MESSAGE, e.message ?: "Invalid control message.")
        }
    }

    private fun parseHello(obj: JSONObject): ControlMessage.Hello {
        val version = JsonFields.requireLong(obj, "protocolVersion", Long.MIN_VALUE, Long.MAX_VALUE)
        if (version != Protocol.VERSION.toLong()) {
            throw ControlException(
                ErrorCode.UNSUPPORTED_VERSION,
                "Unsupported protocolVersion $version; this receiver speaks version ${Protocol.VERSION}.",
            )
        }
        val deviceId = requireDeviceId(obj)
        val deviceName = requireDeviceName(obj)
        val sessionId = JsonFields.requireLong(obj, "sessionId", 1L, Protocol.MAX_UINT32)
        // An empty or unknown preferredMode is a validly-typed but unsupported mode, which
        // §7.3 requires to be reported as `error code:"invalidMode"` (not badMessage).
        val preferred = JsonFields.requireString(obj, "preferredMode", 0, MAX_MODE_STRING)
        val mode = AudioMode.fromJson(preferred)
            ?: throw ControlException(ErrorCode.INVALID_MODE, "Invalid preferredMode '$preferred'.")
        return ControlMessage.Hello(
            deviceId = deviceId,
            deviceName = deviceName,
            sessionId = sessionId,
            preferredMode = mode,
        )
    }

    private fun parseHelloAck(obj: JSONObject): ControlMessage.HelloAck {
        val version = JsonFields.requireLong(obj, "protocolVersion", Long.MIN_VALUE, Long.MAX_VALUE)
        if (version != Protocol.VERSION.toLong()) {
            throw JsonValidationException("helloAck.protocolVersion must be ${Protocol.VERSION}.")
        }
        val deviceId = requireDeviceId(obj)
        val deviceName = requireDeviceName(obj)
        val sessionId = JsonFields.requireLong(obj, "sessionId", 1L, Protocol.MAX_UINT32)
        val modeName = JsonFields.requireString(obj, "mode", 1, MAX_MODE_STRING)
        val mode = AudioMode.fromJson(modeName)
            ?: throw JsonValidationException("Invalid helloAck mode '$modeName'.")
        val udpAudioPort = JsonFields.requireInt(obj, "udpAudioPort", 1, 65535)
        val sampleRate = JsonFields.requireInt(obj, "sampleRate", 1, Int.MAX_VALUE)
        if (sampleRate != Protocol.SAMPLE_RATE) {
            throw JsonValidationException("helloAck.sampleRate must be ${Protocol.SAMPLE_RATE}.")
        }
        val channels = JsonFields.requireInt(obj, "channels", 1, 8)
        if (channels != Protocol.CHANNELS) {
            throw JsonValidationException("helloAck.channels must be ${Protocol.CHANNELS}.")
        }
        val formatName = JsonFields.requireString(obj, "format", 1, 32)
        val format = AudioFormat.fromJson(formatName)
            ?: throw JsonValidationException("Invalid helloAck format '$formatName'.")
        if (format != mode.format) {
            throw JsonValidationException(
                "helloAck format ${format.jsonName} does not match mode ${mode.jsonName}.",
            )
        }
        return ControlMessage.HelloAck(
            deviceId = deviceId,
            deviceName = deviceName,
            sessionId = sessionId,
            mode = mode,
            udpAudioPort = udpAudioPort,
            sampleRate = sampleRate,
            channels = channels,
            format = format,
        )
    }

    private fun parseSetMode(obj: JSONObject): ControlMessage.SetMode {
        val requestId = JsonFields.requireString(
            obj,
            "requestId",
            Protocol.REQUEST_ID_MIN_LENGTH,
            Protocol.REQUEST_ID_MAX_LENGTH,
        )
        val rawMode = JsonFields.requireString(obj, "mode", 0, MAX_MODE_STRING)
        return ControlMessage.SetMode(
            requestId = requestId,
            requestedMode = rawMode,
            mode = AudioMode.fromJson(rawMode),
        )
    }

    private fun parseModeChanged(obj: JSONObject): ControlMessage.ModeChanged {
        val requestId = JsonFields.requireString(
            obj,
            "requestId",
            Protocol.REQUEST_ID_MIN_LENGTH,
            Protocol.REQUEST_ID_MAX_LENGTH,
        )
        val modeName = JsonFields.requireString(obj, "mode", 1, MAX_MODE_STRING)
        val mode = AudioMode.fromJson(modeName)
            ?: throw JsonValidationException("Invalid modeChanged mode '$modeName'.")
        val ok = JsonFields.requireBoolean(obj, "ok")
        if (ok) {
            if (obj.has("error")) {
                throw JsonValidationException("modeChanged with ok=true must not carry 'error'.")
            }
            return ControlMessage.ModeChanged(requestId = requestId, mode = mode, ok = true, error = null)
        }
        val errorName = JsonFields.requireString(obj, "error", 1, 32)
        val error = ModeSwitchError.fromWire(errorName)
            ?: throw JsonValidationException("Invalid modeChanged error '$errorName'.")
        return ControlMessage.ModeChanged(requestId = requestId, mode = mode, ok = false, error = error)
    }

    private fun parseHeartbeat(obj: JSONObject): ControlMessage.Heartbeat {
        val seq = JsonFields.requireLong(obj, "seq", 1L, Long.MAX_VALUE)
        val clientTimeMs = JsonFields.requireLong(obj, "clientTimeMs", 0L, Long.MAX_VALUE)
        return ControlMessage.Heartbeat(seq = seq, clientTimeMs = clientTimeMs)
    }

    private fun parseStats(obj: JSONObject): ControlMessage.Stats {
        val modeName = JsonFields.requireString(obj, "mode", 1, MAX_MODE_STRING)
        val mode = AudioMode.fromJson(modeName)
            ?: throw JsonValidationException("Invalid stats mode '$modeName'.")
        return ControlMessage.Stats(
            mode = mode,
            playing = JsonFields.requireBoolean(obj, "playing"),
            bufferMs = JsonFields.requireDouble(obj, "bufferMs", 0.0),
            latencyMs = JsonFields.requireDouble(obj, "latencyMs", 0.0),
            jitterMs = JsonFields.requireDouble(obj, "jitterMs", 0.0),
            packetsReceived = JsonFields.requireLong(obj, "packetsReceived", 0L, Long.MAX_VALUE),
            packetsLost = JsonFields.requireLong(obj, "packetsLost", 0L, Long.MAX_VALUE),
            packetsRecovered = JsonFields.requireLong(obj, "packetsRecovered", 0L, Long.MAX_VALUE),
            nackRequests = JsonFields.requireLong(obj, "nackRequests", 0L, Long.MAX_VALUE),
            underruns = JsonFields.requireLong(obj, "underruns", 0L, Long.MAX_VALUE),
        )
    }

    private fun parseBye(obj: JSONObject): ControlMessage.Bye {
        val reason = JsonFields.optionalString(
            obj,
            "reason",
            Protocol.DEVICE_ID_MIN_LENGTH,
            Protocol.BYE_REASON_MAX_LENGTH,
        )
        return ControlMessage.Bye(reason = reason)
    }

    private fun parseError(obj: JSONObject): ControlMessage.Error {
        val codeName = JsonFields.requireString(obj, "code", 1, 32)
        val code = ErrorCode.fromWire(codeName)
            ?: throw JsonValidationException("Invalid error code '$codeName'.")
        val message = JsonFields.requireString(obj, "message", 1, Protocol.ERROR_MESSAGE_MAX_LENGTH)
        val requestId = JsonFields.optionalString(
            obj,
            "requestId",
            Protocol.REQUEST_ID_MIN_LENGTH,
            Protocol.REQUEST_ID_MAX_LENGTH,
        )
        return ControlMessage.Error(code = code, message = message, requestId = requestId)
    }

    private fun requireDeviceId(obj: JSONObject): String {
        val deviceId = JsonFields.requireString(
            obj,
            "deviceId",
            Protocol.DEVICE_ID_MIN_LENGTH,
            Protocol.DEVICE_ID_MAX_LENGTH,
        )
        if (!Protocol.DEVICE_ID_REGEX.matches(deviceId)) {
            throw JsonValidationException("Field 'deviceId' contains invalid characters.")
        }
        return deviceId
    }

    private fun requireDeviceName(obj: JSONObject): String {
        return JsonFields.requireString(
            obj,
            "deviceName",
            Protocol.DEVICE_NAME_MIN_LENGTH,
            Protocol.DEVICE_NAME_MAX_LENGTH,
        )
    }

    // ------------------------------------------------------------------ building

    fun buildHello(
        deviceId: String,
        deviceName: String,
        sessionId: Long,
        preferredMode: AudioMode,
    ): String {
        require(Protocol.DEVICE_ID_REGEX.matches(deviceId) && deviceId.length in 1..64) {
            "Invalid deviceId"
        }
        require(deviceName.length in 1..80) { "Invalid deviceName" }
        require(sessionId in 1L..Protocol.MAX_UINT32) { "Invalid sessionId: $sessionId" }
        return JsonObjectBuilder()
            .string("type", "hello")
            .int("protocolVersion", Protocol.VERSION)
            .string("deviceId", deviceId)
            .string("deviceName", deviceName)
            .long("sessionId", sessionId)
            .string("preferredMode", preferredMode.jsonName)
            .build()
    }

    fun buildHelloAck(
        deviceId: String,
        deviceName: String,
        sessionId: Long,
        mode: AudioMode,
        udpAudioPort: Int = Protocol.AUDIO_PORT,
        sampleRate: Int = Protocol.SAMPLE_RATE,
        channels: Int = Protocol.CHANNELS,
    ): String {
        require(Protocol.DEVICE_ID_REGEX.matches(deviceId) && deviceId.length in 1..64) {
            "Invalid deviceId"
        }
        require(deviceName.length in 1..80) { "Invalid deviceName" }
        require(sessionId in 1L..Protocol.MAX_UINT32) { "Invalid sessionId: $sessionId" }
        require(udpAudioPort in 1..65535) { "Invalid udpAudioPort: $udpAudioPort" }
        require(sampleRate == Protocol.SAMPLE_RATE) { "Invalid sampleRate: $sampleRate" }
        require(channels == Protocol.CHANNELS) { "Invalid channels: $channels" }
        return JsonObjectBuilder()
            .string("type", "helloAck")
            .int("protocolVersion", Protocol.VERSION)
            .string("deviceId", deviceId)
            .string("deviceName", deviceName)
            .long("sessionId", sessionId)
            .string("mode", mode.jsonName)
            .int("udpAudioPort", udpAudioPort)
            .int("sampleRate", sampleRate)
            .int("channels", channels)
            .string("format", mode.formatName)
            .build()
    }

    fun buildSetMode(requestId: String, mode: AudioMode): String {
        require(requestId.length in 1..64) { "Invalid requestId" }
        return JsonObjectBuilder()
            .string("type", "setMode")
            .string("requestId", requestId)
            .string("mode", mode.jsonName)
            .build()
    }

    fun buildModeChanged(
        requestId: String,
        mode: AudioMode,
        ok: Boolean,
        error: ModeSwitchError? = null,
    ): String {
        require(requestId.length in 1..64) { "Invalid requestId" }
        if (ok) {
            require(error == null) { "modeChanged(ok=true) must not carry an error" }
        } else {
            require(error != null) { "modeChanged(ok=false) requires an error" }
        }
        val builder = JsonObjectBuilder()
            .string("type", "modeChanged")
            .string("requestId", requestId)
            .string("mode", mode.jsonName)
            .bool("ok", ok)
        if (error != null) {
            builder.string("error", error.wire)
        }
        return builder.build()
    }

    fun buildHeartbeat(seq: Long, clientTimeMs: Long): String {
        require(seq >= 1L) { "Heartbeat seq must be >= 1" }
        require(clientTimeMs >= 0L) { "clientTimeMs must be >= 0" }
        return JsonObjectBuilder()
            .string("type", "heartbeat")
            .long("seq", seq)
            .long("clientTimeMs", clientTimeMs)
            .build()
    }

    fun buildStats(stats: ControlMessage.Stats): String {
        require(stats.bufferMs.isFinite() && stats.bufferMs >= 0.0) { "Invalid bufferMs" }
        require(stats.latencyMs.isFinite() && stats.latencyMs >= 0.0) { "Invalid latencyMs" }
        require(stats.jitterMs.isFinite() && stats.jitterMs >= 0.0) { "Invalid jitterMs" }
        require(stats.packetsReceived >= 0L && stats.packetsLost >= 0L) { "Invalid packet counters" }
        require(stats.packetsRecovered >= 0L && stats.nackRequests >= 0L) { "Invalid recovery counters" }
        require(stats.underruns >= 0L) { "Invalid underruns" }
        return JsonObjectBuilder()
            .string("type", "stats")
            .string("mode", stats.mode.jsonName)
            .bool("playing", stats.playing)
            .double("bufferMs", stats.bufferMs)
            .double("latencyMs", stats.latencyMs)
            .double("jitterMs", stats.jitterMs)
            .long("packetsReceived", stats.packetsReceived)
            .long("packetsLost", stats.packetsLost)
            .long("packetsRecovered", stats.packetsRecovered)
            .long("nackRequests", stats.nackRequests)
            .long("underruns", stats.underruns)
            .build()
    }

    fun buildBye(reason: String? = null): String {
        if (reason != null) {
            require(reason.length in 1..Protocol.BYE_REASON_MAX_LENGTH) { "Invalid bye reason" }
        }
        val builder = JsonObjectBuilder()
            .string("type", "bye")
        if (reason != null) {
            builder.string("reason", reason)
        }
        return builder.build()
    }

    fun buildError(
        code: ErrorCode,
        message: String,
        requestId: String? = null,
    ): String {
        val safeMessage = message.take(Protocol.ERROR_MESSAGE_MAX_LENGTH).ifEmpty { "Error" }
        if (requestId != null) {
            require(requestId.length in 1..64) { "Invalid requestId" }
        }
        val builder = JsonObjectBuilder()
            .string("type", "error")
            .string("code", code.wire)
            .string("message", safeMessage)
        if (requestId != null) {
            builder.string("requestId", requestId)
        }
        return builder.build()
    }
}
