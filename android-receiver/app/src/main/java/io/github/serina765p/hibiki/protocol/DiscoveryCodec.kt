package io.github.serina765p.hibiki.protocol

import org.json.JSONException
import org.json.JSONObject

/** Validated discovery request (§3.1). */
data class DiscoverRequest(
    val deviceId: String,
    val deviceName: String,
    val requestId: String,
)

/**
 * UDP discovery codec (port 47820).
 *
 * Only `discover` requests are parsed; anything invalid is ignored by returning
 * null from [parseDiscover]. Responses are built in the exact field order of the
 * protocol example so the cross-language golden vector matches byte for byte.
 */
object DiscoveryCodec {
    const val TYPE_DISCOVER = "discover"
    const val TYPE_ANNOUNCE = "announce"
    const val STATE_LISTENING = "listening"
    const val STATE_STREAMING = "streaming"

    /** Returns the parsed request, or null for any malformed/invalid datagram. */
    fun parseDiscover(line: String): DiscoverRequest? {
        return try {
            parseDiscoverOrThrow(line)
        } catch (_: JsonValidationException) {
            null
        } catch (_: JSONException) {
            null
        }
    }

    private fun parseDiscoverOrThrow(line: String): DiscoverRequest {
        val obj = JSONObject(line)
        val magic = JsonFields.requireString(obj, "magic", 1, 64)
        if (magic != Protocol.DISCOVERY_MAGIC) {
            throw JsonValidationException("Unexpected discovery magic.")
        }
        val type = JsonFields.requireString(obj, "type", 1, 32)
        if (type != TYPE_DISCOVER) {
            throw JsonValidationException("Expected a discover message.")
        }
        val version = JsonFields.requireLong(obj, "protocolVersion", Long.MIN_VALUE, Long.MAX_VALUE)
        if (version != Protocol.VERSION.toLong()) {
            throw JsonValidationException("Unsupported discovery protocolVersion: $version")
        }
        val deviceId = JsonFields.requireString(
            obj,
            "deviceId",
            Protocol.DEVICE_ID_MIN_LENGTH,
            Protocol.DEVICE_ID_MAX_LENGTH,
        )
        if (!Protocol.DEVICE_ID_REGEX.matches(deviceId)) {
            throw JsonValidationException("Invalid discover deviceId.")
        }
        val deviceName = JsonFields.requireString(
            obj,
            "deviceName",
            Protocol.DEVICE_NAME_MIN_LENGTH,
            Protocol.DEVICE_NAME_MAX_LENGTH,
        )
        val requestId = JsonFields.requireString(
            obj,
            "requestId",
            Protocol.REQUEST_ID_MIN_LENGTH,
            Protocol.REQUEST_ID_MAX_LENGTH,
        )
        return DiscoverRequest(deviceId = deviceId, deviceName = deviceName, requestId = requestId)
    }

    /** Builds a compact `discover` request (used by tests and protocol tooling). */
    fun buildDiscover(deviceId: String, deviceName: String, requestId: String): String {
        require(Protocol.DEVICE_ID_REGEX.matches(deviceId) && deviceId.length in 1..64) {
            "Invalid deviceId"
        }
        require(deviceName.length in 1..80) { "Invalid deviceName" }
        require(requestId.length in 1..64) { "Invalid requestId" }
        return JsonObjectBuilder()
            .string("magic", Protocol.DISCOVERY_MAGIC)
            .string("type", TYPE_DISCOVER)
            .int("protocolVersion", Protocol.VERSION)
            .string("deviceId", deviceId)
            .string("deviceName", deviceName)
            .string("requestId", requestId)
            .build()
    }

    /**
     * Builds a compact `announce` response. [state] must be [STATE_LISTENING] or
     * [STATE_STREAMING]; [requestId] is echoed from the request verbatim.
     */
    fun buildAnnounce(
        deviceId: String,
        deviceName: String,
        state: String,
        requestId: String,
    ): String {
        require(Protocol.DEVICE_ID_REGEX.matches(deviceId) && deviceId.length in 1..64) {
            "Invalid deviceId"
        }
        require(deviceName.length in 1..80) { "Invalid deviceName" }
        require(state == STATE_LISTENING || state == STATE_STREAMING) { "Invalid state: $state" }
        require(requestId.length in 1..64) { "Invalid requestId" }
        return JsonObjectBuilder()
            .string("magic", Protocol.DISCOVERY_MAGIC)
            .string("type", TYPE_ANNOUNCE)
            .int("protocolVersion", Protocol.VERSION)
            .string("deviceId", deviceId)
            .string("deviceName", deviceName)
            .int("controlPort", Protocol.CONTROL_PORT)
            .int("audioPort", Protocol.AUDIO_PORT)
            .string("state", state)
            .stringArray("modes", Protocol.MODE_ORDER)
            .string("requestId", requestId)
            .build()
    }
}
