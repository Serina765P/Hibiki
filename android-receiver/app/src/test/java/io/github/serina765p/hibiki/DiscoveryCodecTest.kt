package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.protocol.DiscoveryCodec
import io.github.serina765p.hibiki.protocol.Protocol
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Discovery codec tests against the golden samples: discover parsing, announce building
 * in the exact vector representation, and rejection of invalid requests (§3).
 */
class DiscoveryCodecTest {
    private val discoverLine = TestVectors.discoveryMessage("discover_request").getString("line")
    private val announceListening = TestVectors.discoveryMessage("announce_response").getString("line")
    private val announceStreaming = TestVectors.discoveryMessage("announce_streaming").getString("line")

    @Test
    fun parsesDiscoverVectorWithOrgJsonAndCodec() {
        // Raw org.json verification (shared cross-language assertions).
        val obj = JSONObject(discoverLine)
        assertEquals("LAN-SPEAKER", obj.getString("magic"))
        assertEquals("discover", obj.getString("type"))
        assertEquals(1, obj.getInt("protocolVersion"))
        assertEquals("pc-3f2a9c1b7d4e5f60", obj.getString("deviceId"))
        assertEquals("DESKTOP-7Q2K9M", obj.getString("deviceName"))
        assertEquals("0b0e7a1e-6f1a-4d1e-9a8e-3a5f5c9d2b10", obj.getString("requestId"))

        val parsed = DiscoveryCodec.parseDiscover(discoverLine)
            ?: throw AssertionError("Valid discover vector was rejected")
        assertEquals("pc-3f2a9c1b7d4e5f60", parsed.deviceId)
        assertEquals("DESKTOP-7Q2K9M", parsed.deviceName)
        assertEquals("0b0e7a1e-6f1a-4d1e-9a8e-3a5f5c9d2b10", parsed.requestId)

        // An announce response is not a discover request.
        assertNull(DiscoveryCodec.parseDiscover(announceListening))
        assertNull(DiscoveryCodec.parseDiscover(announceStreaming))
    }

    @Test
    fun announceSamplesParseWithOrgJson() {
        for (line in listOf(announceListening, announceStreaming)) {
            val obj = JSONObject(line)
            assertEquals("LAN-SPEAKER", obj.getString("magic"))
            assertEquals("announce", obj.getString("type"))
            assertEquals(1, obj.getInt("protocolVersion"))
            assertEquals(Protocol.CONTROL_PORT, obj.getInt("controlPort"))
            assertEquals(Protocol.AUDIO_PORT, obj.getInt("audioPort"))
            assertEquals(47821, obj.getInt("controlPort"))
            assertEquals(47822, obj.getInt("audioPort"))
            assertEquals(Protocol.MODE_ORDER, obj.getJSONArray("modes").toStringList())
            assertEquals("android-8f3c2a1b4d5e6f70", obj.getString("deviceId"))
            assertEquals("Pixel Tablet", obj.getString("deviceName"))
            assertNotNull(obj.getString("requestId"))
            val state = obj.getString("state")
            assertTrue(state == DiscoveryCodec.STATE_LISTENING || state == DiscoveryCodec.STATE_STREAMING)
        }
        assertEquals(DiscoveryCodec.STATE_LISTENING, JSONObject(announceListening).getString("state"))
        assertEquals(DiscoveryCodec.STATE_STREAMING, JSONObject(announceStreaming).getString("state"))
    }

    @Test
    fun buildsAnnounceAndDiscoverExactlyLikeVectors() {
        for (line in listOf(announceListening, announceStreaming)) {
            val obj = JSONObject(line)
            val built = DiscoveryCodec.buildAnnounce(
                deviceId = obj.getString("deviceId"),
                deviceName = obj.getString("deviceName"),
                state = obj.getString("state"),
                requestId = obj.getString("requestId"),
            )
            assertEquals(line, built)
        }

        val discoverObj = JSONObject(discoverLine)
        val builtDiscover = DiscoveryCodec.buildDiscover(
            deviceId = discoverObj.getString("deviceId"),
            deviceName = discoverObj.getString("deviceName"),
            requestId = discoverObj.getString("requestId"),
        )
        assertEquals(discoverLine, builtDiscover)

        // The request id is echoed verbatim, including non-ASCII / long ids.
        val echoed = DiscoveryCodec.buildAnnounce(
            deviceId = "android-0123456789abcdef",
            deviceName = "客厅平板",
            state = DiscoveryCodec.STATE_LISTENING,
            requestId = "req-0123456789abcdef-中文",
        )
        val echoedObj = JSONObject(echoed)
        assertEquals("req-0123456789abcdef-中文", echoedObj.getString("requestId"))
        assertEquals("客厅平板", echoedObj.getString("deviceName"))
        assertEquals("LAN-SPEAKER", echoedObj.getString("magic"))
    }

    @Test
    fun ignoresInvalidDiscoverRequests() {
        assertNull(DiscoveryCodec.parseDiscover(""))
        assertNull(DiscoveryCodec.parseDiscover("not json"))
        assertNull(DiscoveryCodec.parseDiscover("[]"))
        assertNull(DiscoveryCodec.parseDiscover("\"hello\""))
        assertNull(DiscoveryCodec.parseDiscover("{}"))

        fun mutate(block: (JSONObject) -> Unit): String {
            val obj = JSONObject(discoverLine)
            block(obj)
            return obj.toString()
        }

        // magic
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("magic", "OTHER") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.remove("magic") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("magic", 1) }))
        // type
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("type", "announce") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("type", "discover2") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.remove("type") }))
        // protocolVersion must be the JSON integer 1 (not 2, not "1", not 1.0)
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("protocolVersion", 2) }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("protocolVersion", "1") }))
        // JSON-java normalises Double 1.0 back to `1` when re-serialising, so inject the
        // fractional literal into the raw text instead of going through mutate().
        val fractionalVersion = discoverLine.replace("\"protocolVersion\":1", "\"protocolVersion\":1.0")
        assertNull(DiscoveryCodec.parseDiscover(fractionalVersion))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.remove("protocolVersion") }))
        // deviceId: required, 1..64, pattern [A-Za-z0-9._:-]+
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.remove("deviceId") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("deviceId", "") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("deviceId", "pc with space") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("deviceId", "pc/bad") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("deviceId", "x".repeat(65)) }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("deviceId", 12345) }))
        // deviceName: required, 1..80
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.remove("deviceName") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("deviceName", "") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("deviceName", "x".repeat(81)) }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("deviceName", true) }))
        // requestId: required, 1..64
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.remove("requestId") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("requestId", "") }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("requestId", "r".repeat(65)) }))
        assertNull(DiscoveryCodec.parseDiscover(mutate { it.put("requestId", 42) }))

        // Unknown fields are ignored; boundary lengths are accepted.
        val withExtra = mutate { it.put("futureField", "ignored").put("priority", 9) }
        assertNotNull(DiscoveryCodec.parseDiscover(withExtra))
        val boundaries = mutate {
            it.put("deviceId", "a".repeat(64))
            it.put("deviceName", "n".repeat(80))
            it.put("requestId", "r".repeat(64))
        }
        val parsed = DiscoveryCodec.parseDiscover(boundaries)
            ?: throw AssertionError("Boundary-length discover request was rejected")
        assertEquals(64, parsed.deviceId.length)
        assertEquals(80, parsed.deviceName.length)
        assertEquals(64, parsed.requestId.length)
    }

    @Test
    fun buildAnnounceAndDiscoverValidateInputs() {
        expectThrows<IllegalArgumentException> {
            DiscoveryCodec.buildAnnounce("android-1", "Tablet", "idle", "req-1")
        }
        expectThrows<IllegalArgumentException> {
            DiscoveryCodec.buildAnnounce("android-1", "Tablet", "paused", "req-1")
        }
        expectThrows<IllegalArgumentException> {
            DiscoveryCodec.buildAnnounce("bad id", "Tablet", DiscoveryCodec.STATE_LISTENING, "req-1")
        }
        expectThrows<IllegalArgumentException> {
            DiscoveryCodec.buildAnnounce("android-1", "", DiscoveryCodec.STATE_LISTENING, "req-1")
        }
        expectThrows<IllegalArgumentException> {
            DiscoveryCodec.buildAnnounce("android-1", "n".repeat(81), DiscoveryCodec.STATE_LISTENING, "req-1")
        }
        expectThrows<IllegalArgumentException> {
            DiscoveryCodec.buildAnnounce("android-1", "Tablet", DiscoveryCodec.STATE_LISTENING, "")
        }
        expectThrows<IllegalArgumentException> {
            DiscoveryCodec.buildAnnounce("android-1", "Tablet", DiscoveryCodec.STATE_LISTENING, "r".repeat(65))
        }
        expectThrows<IllegalArgumentException> {
            DiscoveryCodec.buildDiscover("bad id", "PC", "req-1")
        }
        expectThrows<IllegalArgumentException> {
            DiscoveryCodec.buildDiscover("pc-1", "PC", "")
        }

        // Valid boundary announcement still parses as compact JSON.
        val built = DiscoveryCodec.buildAnnounce(
            deviceId = "a".repeat(64),
            deviceName = "n".repeat(80),
            state = DiscoveryCodec.STATE_STREAMING,
            requestId = "r".repeat(64),
        )
        val obj = JSONObject(built)
        assertEquals("streaming", obj.getString("state"))
        assertEquals(64, obj.getString("deviceId").length)
    }
}
