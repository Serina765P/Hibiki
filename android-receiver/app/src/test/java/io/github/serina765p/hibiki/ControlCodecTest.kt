package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.protocol.AudioFormat
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.ControlCodec
import io.github.serina765p.hibiki.protocol.ControlException
import io.github.serina765p.hibiki.protocol.ControlMessage
import io.github.serina765p.hibiki.protocol.ErrorCode
import io.github.serina765p.hibiki.protocol.ModeSwitchError
import io.github.serina765p.hibiki.protocol.Protocol
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Control-channel codec tests: every golden sample is parsed with both the real org.json
 * API and our typed codec, rebuilt byte-for-byte, and checked against strict type rules
 * (§4.4, Appendix A).
 */
class ControlCodecTest {
    private fun line(name: String): String = TestVectors.controlMessage(name).getString("line")

    private fun mutate(name: String, block: (JSONObject) -> Unit): String {
        val obj = JSONObject(line(name))
        block(obj)
        return obj.toString()
    }

    private fun expectControlError(expected: ErrorCode, raw: String): ControlException {
        val error = expectThrows<ControlException> { ControlCodec.parse(raw) }
        assertEquals("Wrong error code for: $raw", expected, error.code)
        return error
    }

    @Test
    fun parsesEveryControlSampleWithOrgJsonAndCodec() {
        // ---- hello
        val helloLine = line("hello_balanced")
        val helloObj = JSONObject(helloLine)
        assertEquals("hello", helloObj.getString("type"))
        assertEquals(1, helloObj.getInt("protocolVersion"))
        assertEquals(305419896, helloObj.getInt("sessionId"))
        assertEquals("balanced", helloObj.getString("preferredMode"))
        assertEquals("pc-3f2a9c1b7d4e5f60", helloObj.getString("deviceId"))
        assertEquals("DESKTOP-7Q2K9M", helloObj.getString("deviceName"))
        val hello = ControlCodec.parse(helloLine) as ControlMessage.Hello
        assertEquals("pc-3f2a9c1b7d4e5f60", hello.deviceId)
        assertEquals("DESKTOP-7Q2K9M", hello.deviceName)
        assertEquals(305419896L, hello.sessionId)
        assertEquals(AudioMode.BALANCED, hello.preferredMode)

        // ---- helloAck
        val ackLine = line("hello_ack_balanced")
        val ackObj = JSONObject(ackLine)
        assertEquals("helloAck", ackObj.getString("type"))
        assertEquals(305419896, ackObj.getInt("sessionId"))
        assertEquals("balanced", ackObj.getString("mode"))
        assertEquals(47822, ackObj.getInt("udpAudioPort"))
        assertEquals(48000, ackObj.getInt("sampleRate"))
        assertEquals(2, ackObj.getInt("channels"))
        assertEquals("pcm16", ackObj.getString("format"))
        val ack = ControlCodec.parse(ackLine) as ControlMessage.HelloAck
        assertEquals("android-8f3c2a1b4d5e6f70", ack.deviceId)
        assertEquals("Pixel Tablet", ack.deviceName)
        assertEquals(305419896L, ack.sessionId)
        assertEquals(AudioMode.BALANCED, ack.mode)
        assertEquals(47822, ack.udpAudioPort)
        assertEquals(48000, ack.sampleRate)
        assertEquals(2, ack.channels)
        assertEquals(AudioFormat.PCM16, ack.format)

        // ---- setMode
        val setModeObj = JSONObject(line("set_mode_to_music"))
        assertEquals("setMode", setModeObj.getString("type"))
        assertEquals("3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c", setModeObj.getString("requestId"))
        assertEquals("music", setModeObj.getString("mode"))
        val setMode = ControlCodec.parse(line("set_mode_to_music")) as ControlMessage.SetMode
        assertEquals("3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c", setMode.requestId)
        assertEquals("music", setMode.requestedMode)
        assertEquals(AudioMode.MUSIC, setMode.mode)

        // ---- modeChanged (ok)
        val okLine = line("mode_changed_ok")
        val okObj = JSONObject(okLine)
        assertEquals("modeChanged", okObj.getString("type"))
        assertEquals("3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c", okObj.getString("requestId"))
        assertEquals("music", okObj.getString("mode"))
        assertTrue(okObj.getBoolean("ok"))
        assertFalse(okObj.has("error"))
        val ok = ControlCodec.parse(okLine) as ControlMessage.ModeChanged
        assertEquals("3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c", ok.requestId)
        assertEquals(AudioMode.MUSIC, ok.mode)
        assertTrue(ok.ok)
        assertNull(ok.error)

        // ---- modeChanged (rejected)
        val rejectedLine = line("mode_changed_rejected")
        val rejectedObj = JSONObject(rejectedLine)
        assertFalse(rejectedObj.getBoolean("ok"))
        assertEquals("balanced", rejectedObj.getString("mode"))
        assertEquals("switchInProgress", rejectedObj.getString("error"))
        val rejected = ControlCodec.parse(rejectedLine) as ControlMessage.ModeChanged
        assertFalse(rejected.ok)
        assertEquals(AudioMode.BALANCED, rejected.mode)
        assertEquals(ModeSwitchError.SWITCH_IN_PROGRESS, rejected.error)

        // ---- heartbeat
        val hbObj = JSONObject(line("heartbeat"))
        assertEquals("heartbeat", hbObj.getString("type"))
        assertEquals(17, hbObj.getInt("seq"))
        assertEquals(1767225600000L, hbObj.getLong("clientTimeMs"))
        val hb = ControlCodec.parse(line("heartbeat")) as ControlMessage.Heartbeat
        assertEquals(17L, hb.seq)
        assertEquals(1767225600000L, hb.clientTimeMs)

        // ---- stats
        val statsObj = JSONObject(line("stats_music"))
        assertEquals("stats", statsObj.getString("type"))
        assertEquals("music", statsObj.getString("mode"))
        assertTrue(statsObj.getBoolean("playing"))
        assertEquals(312.5, statsObj.getDouble("bufferMs"), 0.0)
        assertEquals(348.0, statsObj.getDouble("latencyMs"), 0.0)
        assertEquals(2.4, statsObj.getDouble("jitterMs"), 0.0)
        assertEquals(1600, statsObj.getInt("packetsReceived"))
        assertEquals(4, statsObj.getInt("packetsLost"))
        assertEquals(3, statsObj.getInt("packetsRecovered"))
        assertEquals(4, statsObj.getInt("nackRequests"))
        assertEquals(0, statsObj.getInt("underruns"))
        val stats = ControlCodec.parse(line("stats_music")) as ControlMessage.Stats
        assertEquals(AudioMode.MUSIC, stats.mode)
        assertTrue(stats.playing)
        assertEquals(312.5, stats.bufferMs, 0.0)
        assertEquals(348.0, stats.latencyMs, 0.0)
        assertEquals(2.4, stats.jitterMs, 0.0)
        assertEquals(1600L, stats.packetsReceived)
        assertEquals(4L, stats.packetsLost)
        assertEquals(3L, stats.packetsRecovered)
        assertEquals(4L, stats.nackRequests)
        assertEquals(0L, stats.underruns)

        // ---- bye
        val byeObj = JSONObject(line("bye"))
        assertEquals("bye", byeObj.getString("type"))
        assertEquals("userStopped", byeObj.getString("reason"))
        val bye = ControlCodec.parse(line("bye")) as ControlMessage.Bye
        assertEquals("userStopped", bye.reason)

        // ---- error
        val errorObj = JSONObject(line("error_busy"))
        assertEquals("error", errorObj.getString("type"))
        assertEquals("busy", errorObj.getString("code"))
        assertEquals("A sender is already connected.", errorObj.getString("message"))
        assertFalse(errorObj.has("requestId"))
        val error = ControlCodec.parse(line("error_busy")) as ControlMessage.Error
        assertEquals(ErrorCode.BUSY, error.code)
        assertEquals("A sender is already connected.", error.message)
        assertNull(error.requestId)
    }

    @Test
    fun rebuildsEveryControlSampleExactly() {
        assertEquals(9, TestVectors.controlMessages.length())

        val hello = ControlCodec.parse(line("hello_balanced")) as ControlMessage.Hello
        assertEquals(
            line("hello_balanced"),
            ControlCodec.buildHello(hello.deviceId, hello.deviceName, hello.sessionId, hello.preferredMode),
        )

        val ack = ControlCodec.parse(line("hello_ack_balanced")) as ControlMessage.HelloAck
        assertEquals(
            line("hello_ack_balanced"),
            ControlCodec.buildHelloAck(
                ack.deviceId,
                ack.deviceName,
                ack.sessionId,
                ack.mode,
                ack.udpAudioPort,
                ack.sampleRate,
                ack.channels,
            ),
        )

        val setMode = ControlCodec.parse(line("set_mode_to_music")) as ControlMessage.SetMode
        val setModeTarget = setMode.mode ?: throw AssertionError("Vectors must carry a valid setMode mode")
        assertEquals(line("set_mode_to_music"), ControlCodec.buildSetMode(setMode.requestId, setModeTarget))

        val ok = ControlCodec.parse(line("mode_changed_ok")) as ControlMessage.ModeChanged
        assertEquals(
            line("mode_changed_ok"),
            ControlCodec.buildModeChanged(ok.requestId, ok.mode, ok.ok, ok.error),
        )

        val rejected = ControlCodec.parse(line("mode_changed_rejected")) as ControlMessage.ModeChanged
        assertEquals(
            line("mode_changed_rejected"),
            ControlCodec.buildModeChanged(rejected.requestId, rejected.mode, rejected.ok, rejected.error),
        )

        val heartbeat = ControlCodec.parse(line("heartbeat")) as ControlMessage.Heartbeat
        assertEquals(line("heartbeat"), ControlCodec.buildHeartbeat(heartbeat.seq, heartbeat.clientTimeMs))

        val stats = ControlCodec.parse(line("stats_music")) as ControlMessage.Stats
        assertEquals(line("stats_music"), ControlCodec.buildStats(stats))

        val bye = ControlCodec.parse(line("bye")) as ControlMessage.Bye
        assertEquals(line("bye"), ControlCodec.buildBye(bye.reason))

        val error = ControlCodec.parse(line("error_busy")) as ControlMessage.Error
        assertEquals(line("error_busy"), ControlCodec.buildError(error.code, error.message, error.requestId))
    }

    @Test
    fun rejectsMalformedJsonAndUnknownTypes() {
        expectControlError(ErrorCode.BAD_JSON, "")
        expectControlError(ErrorCode.BAD_JSON, "not json")
        expectControlError(ErrorCode.BAD_JSON, "{broken")
        expectControlError(ErrorCode.BAD_JSON, "[]")
        expectControlError(ErrorCode.BAD_JSON, "\"hello\"")

        expectControlError(ErrorCode.BAD_MESSAGE, "{}")
        expectControlError(ErrorCode.BAD_MESSAGE, "{\"type\":5}")
        expectControlError(ErrorCode.BAD_MESSAGE, "{\"type\":\"\"}")
        expectControlError(ErrorCode.BAD_MESSAGE, "{\"type\":\"futureMessage\"}")
        expectControlError(ErrorCode.BAD_MESSAGE, "{\"type\":\"HELLO\"}")
    }

    @Test
    fun helloStrictValidationAndVersionOrdering() {
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.remove("protocolVersion") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("protocolVersion", "1") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("protocolVersion", 1.5) })
        expectControlError(ErrorCode.UNSUPPORTED_VERSION, mutate("hello_balanced") { it.put("protocolVersion", 2) })
        expectControlError(ErrorCode.UNSUPPORTED_VERSION, mutate("hello_balanced") { it.put("protocolVersion", 0) })
        // Version is checked before the remaining fields, so an unsupported hello reports
        // unsupportedVersion even if other fields are broken.
        expectControlError(
            ErrorCode.UNSUPPORTED_VERSION,
            mutate("hello_balanced") {
                it.put("protocolVersion", 2)
                it.put("preferredMode", "turbo")
                it.remove("deviceId")
            },
        )

        expectControlError(ErrorCode.INVALID_MODE, mutate("hello_balanced") { it.put("preferredMode", "turbo") })
        expectControlError(ErrorCode.INVALID_MODE, mutate("hello_balanced") { it.put("preferredMode", "") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("preferredMode", 2) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.remove("preferredMode") })

        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("sessionId", 0) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("sessionId", -1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("sessionId", 4294967296L) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("sessionId", "305419896") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("sessionId", 305419896.0) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.remove("sessionId") })

        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("deviceId", "bad id") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("deviceId", "x".repeat(65)) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.remove("deviceId") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("deviceName", "n".repeat(81)) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_balanced") { it.put("deviceName", "") })

        // Largest legal unsigned 32-bit session id is accepted and preserved.
        val maxSession = mutate("hello_balanced") { it.put("sessionId", 4294967295L) }
        val parsed = ControlCodec.parse(maxSession) as ControlMessage.Hello
        assertEquals(4294967295L, parsed.sessionId)
        assertEquals(4294967295L, JSONObject(maxSession).getLong("sessionId"))

        // Unknown fields are ignored.
        val withExtra = mutate("hello_balanced") {
            it.put("futureField", true)
            it.put("anotherField", JSONObject().put("nested", 1))
        }
        val parsedExtra = ControlCodec.parse(withExtra) as ControlMessage.Hello
        assertEquals(305419896L, parsedExtra.sessionId)
    }

    @Test
    fun helloAckStrictValidation() {
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_ack_balanced") { it.put("protocolVersion", 2) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_ack_balanced") { it.put("sampleRate", 44100) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_ack_balanced") { it.put("channels", 1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_ack_balanced") { it.put("udpAudioPort", 0) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_ack_balanced") { it.put("udpAudioPort", 70000) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_ack_balanced") { it.put("mode", "turbo") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_ack_balanced") { it.put("format", "pcm24") })
        // Mode/format must agree: balanced is pcm16, music is float32.
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_ack_balanced") { it.put("format", "float32") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_ack_balanced") { it.put("sessionId", 0) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("hello_ack_balanced") { it.remove("format") })

        val musicAck = mutate("hello_ack_balanced") {
            it.put("mode", "music")
            it.put("format", "float32")
        }
        val parsed = ControlCodec.parse(musicAck) as ControlMessage.HelloAck
        assertEquals(AudioMode.MUSIC, parsed.mode)
        assertEquals(AudioFormat.FLOAT32, parsed.format)
    }

    @Test
    fun setModeInvalidModesAreParseableForResponderHandling() {
        // §4.3 requires answering invalid setMode with modeChanged(ok:false,error:"invalidMode")
        // instead of closing, so parsing must succeed with mode == null.
        val invalid = mutate("set_mode_to_music") { it.put("mode", "turbo") }
        val parsed = ControlCodec.parse(invalid) as ControlMessage.SetMode
        assertEquals("turbo", parsed.requestedMode)
        assertNull(parsed.mode)
        assertEquals("3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c", parsed.requestId)

        val empty = mutate("set_mode_to_music") { it.put("mode", "") }
        val parsedEmpty = ControlCodec.parse(empty) as ControlMessage.SetMode
        assertEquals("", parsedEmpty.requestedMode)
        assertNull(parsedEmpty.mode)

        // Missing/non-string requestId or mode is a structural error (badMessage).
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("set_mode_to_music") { it.remove("requestId") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("set_mode_to_music") { it.put("requestId", "") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("set_mode_to_music") { it.put("requestId", 1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("set_mode_to_music") { it.remove("mode") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("set_mode_to_music") { it.put("mode", 2) })

        // Unknown fields are ignored for setMode.
        val withExtra = mutate("set_mode_to_music") { it.put("clientMode", "low") }
        val parsedExtra = ControlCodec.parse(withExtra) as ControlMessage.SetMode
        assertEquals(AudioMode.MUSIC, parsedExtra.mode)
    }

    @Test
    fun modeChangedEnforcesOkAndErrorRules() {
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("mode_changed_ok") { it.put("error", "internalError") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("mode_changed_ok") { it.put("error", JSONObject.NULL) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("mode_changed_rejected") { it.remove("error") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("mode_changed_rejected") { it.put("error", "bogus") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("mode_changed_ok") { it.put("ok", "true") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("mode_changed_ok") { it.put("ok", 1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("mode_changed_ok") { it.remove("ok") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("mode_changed_ok") { it.put("mode", "turbo") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("mode_changed_ok") { it.remove("requestId") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("mode_changed_ok") { it.put("requestId", "") })

        // All three allowed rejection errors parse.
        for (wire in listOf("invalidMode", "switchInProgress", "internalError")) {
            val raw = mutate("mode_changed_rejected") { it.put("error", wire) }
            val parsed = ControlCodec.parse(raw) as ControlMessage.ModeChanged
            assertFalse(parsed.ok)
            assertEquals(wire, parsed.error?.wire)
        }
    }

    @Test
    fun heartbeatAndStatsStrictValidation() {
        // heartbeat
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("heartbeat") { it.put("seq", 0) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("heartbeat") { it.put("seq", -1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("heartbeat") { it.put("seq", "17") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("heartbeat") { it.put("seq", 17.5) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("heartbeat") { it.remove("seq") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("heartbeat") { it.put("clientTimeMs", -1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("heartbeat") { it.put("clientTimeMs", "now") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("heartbeat") { it.remove("clientTimeMs") })
        val extraHeartbeat = mutate("heartbeat") { it.put("extra", 1) }
        val parsedHeartbeat = ControlCodec.parse(extraHeartbeat) as ControlMessage.Heartbeat
        assertEquals(17L, parsedHeartbeat.seq)

        // stats
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("playing", "true") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("playing", 1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.remove("playing") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("bufferMs", -0.1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("bufferMs", "312.5") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("latencyMs", -1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("jitterMs", -1.0) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("jitterMs", "2.4") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("packetsReceived", -1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("packetsReceived", 1.5) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("packetsLost", "4") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("packetsRecovered", -1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("nackRequests", 2.5) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("underruns", -1) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.put("mode", "turbo") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.remove("mode") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("stats_music") { it.remove("underruns") })

        // Integer-valued JSON numbers are valid for the ms fields; unknown fields are ignored.
        val integerMs = mutate("stats_music") {
            it.put("bufferMs", 320)
            it.put("latencyMs", 350)
            it.put("jitterMs", 0)
            it.put("futureMetric", 1.5)
        }
        val parsedStats = ControlCodec.parse(integerMs) as ControlMessage.Stats
        assertEquals(320.0, parsedStats.bufferMs, 0.0)
        assertEquals(350.0, parsedStats.latencyMs, 0.0)
        assertEquals(0.0, parsedStats.jitterMs, 0.0)
        assertEquals(AudioMode.MUSIC, parsedStats.mode)
    }

    @Test
    fun byeAndErrorStrictValidation() {
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("bye") { it.put("reason", "") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("bye") { it.put("reason", "r".repeat(65)) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("bye") { it.put("reason", 7) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("bye") { it.put("reason", JSONObject.NULL) })

        // `reason` is optional.
        val bareBye = mutate("bye") { it.remove("reason") }
        val parsedBye = ControlCodec.parse(bareBye) as ControlMessage.Bye
        assertNull(parsedBye.reason)
        assertEquals("{\"type\":\"bye\"}", ControlCodec.buildBye(null))
        val extraBye = mutate("bye") { it.put("requestId", "x") }
        assertEquals("userStopped", (ControlCodec.parse(extraBye) as ControlMessage.Bye).reason)

        // error
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("error_busy") { it.put("code", "nope") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("error_busy") { it.remove("code") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("error_busy") { it.put("message", "") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("error_busy") { it.put("message", "m".repeat(201)) })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("error_busy") { it.remove("message") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("error_busy") { it.put("requestId", "") })
        expectControlError(ErrorCode.BAD_MESSAGE, mutate("error_busy") { it.put("requestId", "r".repeat(65)) })

        for (code in ErrorCode.entries) {
            val raw = mutate("error_busy") { it.put("code", code.wire) }
            val parsed = ControlCodec.parse(raw) as ControlMessage.Error
            assertEquals(code, parsed.code)
        }
        val withRequestId = mutate("error_busy") { it.put("requestId", "req-123") }
        val parsedError = ControlCodec.parse(withRequestId) as ControlMessage.Error
        assertEquals("req-123", parsedError.requestId)
        assertEquals(ErrorCode.BUSY, parsedError.code)
        assertEquals("A sender is already connected.", parsedError.message)
    }

    @Test
    fun buildersValidateInputsAndErrorMessagesAreBounded() {
        // modeChanged must carry error exactly when ok=false.
        expectThrows<IllegalArgumentException> {
            ControlCodec.buildModeChanged("r", AudioMode.MUSIC, true, ModeSwitchError.INVALID_MODE)
        }
        expectThrows<IllegalArgumentException> {
            ControlCodec.buildModeChanged("r", AudioMode.MUSIC, false, null)
        }
        expectThrows<IllegalArgumentException> {
            ControlCodec.buildModeChanged("", AudioMode.MUSIC, true, null)
        }
        // heartbeat bounds.
        expectThrows<IllegalArgumentException> { ControlCodec.buildHeartbeat(0L, 0L) }
        expectThrows<IllegalArgumentException> { ControlCodec.buildHeartbeat(1L, -1L) }
        // bye reason bounds.
        expectThrows<IllegalArgumentException> { ControlCodec.buildBye("") }
        expectThrows<IllegalArgumentException> { ControlCodec.buildBye("r".repeat(65)) }
        // hello / helloAck bounds.
        expectThrows<IllegalArgumentException> {
            ControlCodec.buildHello("bad id", "PC", 1L, AudioMode.LOW)
        }
        expectThrows<IllegalArgumentException> {
            ControlCodec.buildHello("pc-1", "PC", 0L, AudioMode.LOW)
        }
        expectThrows<IllegalArgumentException> {
            ControlCodec.buildHelloAck("pc-1", "PC", 1L, AudioMode.LOW, sampleRate = 44100)
        }
        expectThrows<IllegalArgumentException> {
            ControlCodec.buildHelloAck("pc-1", "PC", 1L, AudioMode.LOW, channels = 1)
        }
        expectThrows<IllegalArgumentException> {
            ControlCodec.buildHelloAck("pc-1", "PC", 1L, AudioMode.LOW, udpAudioPort = 0)
        }
        expectThrows<IllegalArgumentException> { ControlCodec.buildSetMode("", AudioMode.LOW) }

        // stats bounds.
        val stats = ControlCodec.parse(line("stats_music")) as ControlMessage.Stats
        expectThrows<IllegalArgumentException> { ControlCodec.buildStats(stats.copy(bufferMs = -1.0)) }
        expectThrows<IllegalArgumentException> { ControlCodec.buildStats(stats.copy(latencyMs = -1.0)) }
        expectThrows<IllegalArgumentException> { ControlCodec.buildStats(stats.copy(jitterMs = -1.0)) }
        expectThrows<IllegalArgumentException> { ControlCodec.buildStats(stats.copy(packetsLost = -1L)) }
        expectThrows<IllegalArgumentException> { ControlCodec.buildStats(stats.copy(packetsRecovered = -1L)) }
        expectThrows<IllegalArgumentException> { ControlCodec.buildStats(stats.copy(underruns = -1L)) }

        // Error message is truncated to 200 chars rather than failing to serialize.
        val longError = ControlCodec.buildError(ErrorCode.INTERNAL_ERROR, "x".repeat(300))
        val parsedLong = ControlCodec.parse(longError) as ControlMessage.Error
        assertEquals(200, parsedLong.message.length)
        val emptyError = ControlCodec.buildError(ErrorCode.INTERNAL_ERROR, "")
        val parsedEmpty = ControlCodec.parse(emptyError) as ControlMessage.Error
        assertEquals("Error", parsedEmpty.message)
        val withRequestId = ControlCodec.buildError(ErrorCode.BAD_MESSAGE, "Bad line", "req-9")
        val parsedWithId = ControlCodec.parse(withRequestId) as ControlMessage.Error
        assertEquals("req-9", parsedWithId.requestId)
        assertEquals(ErrorCode.BAD_MESSAGE, parsedWithId.code)
    }

    @Test
    fun rejectsOversizedControlLines() {
        val huge = "{\"type\":\"bye\",\"reason\":\"" + "x".repeat(Protocol.CONTROL_MAX_LINE_BYTES + 10) + "\"}"
        val error = expectControlError(ErrorCode.BAD_MESSAGE, huge)
        assertEquals(ErrorCode.BAD_MESSAGE, error.code)
    }
}
