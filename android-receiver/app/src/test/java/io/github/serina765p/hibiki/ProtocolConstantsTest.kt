package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.protocol.AudioFormat
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.ErrorCode
import io.github.serina765p.hibiki.protocol.ModeSwitchError
import io.github.serina765p.hibiki.protocol.Protocol
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Verifies every protocol constant and the three-mode parameter table against the golden vectors. */
class ProtocolConstantsTest {
    private val constants = TestVectors.constants

    @Test
    fun protocolVersionAndPortsMatchVectors() {
        assertEquals(1, TestVectors.protocolVersion)
        assertEquals(TestVectors.protocolVersion, Protocol.VERSION)

        val ports = constants.getJSONObject("ports")
        assertEquals(ports.getInt("discoveryUdp"), Protocol.DISCOVERY_PORT)
        assertEquals(ports.getInt("controlTcp"), Protocol.CONTROL_PORT)
        assertEquals(ports.getInt("audioUdp"), Protocol.AUDIO_PORT)
        assertEquals(47820, Protocol.DISCOVERY_PORT)
        assertEquals(47821, Protocol.CONTROL_PORT)
        assertEquals(47822, Protocol.AUDIO_PORT)

        assertEquals(constants.getInt("sampleRate"), Protocol.SAMPLE_RATE)
        assertEquals(constants.getInt("channels"), Protocol.CHANNELS)
        assertEquals(48000, Protocol.SAMPLE_RATE)
        assertEquals(2, Protocol.CHANNELS)
    }

    @Test
    fun magicHeaderAndFlagConstantsMatchVectors() {
        assertEquals(constants.getString("audioMagic"), Protocol.AUDIO_MAGIC)
        assertEquals(constants.getString("nackMagic"), Protocol.NACK_MAGIC)
        assertEquals(constants.getString("discoveryMagic"), Protocol.DISCOVERY_MAGIC)
        assertEquals("LSPK", Protocol.AUDIO_MAGIC)
        assertEquals("LSNK", Protocol.NACK_MAGIC)
        assertEquals("LAN-SPEAKER", Protocol.DISCOVERY_MAGIC)

        assertEquals(constants.getInt("audioHeaderBytes"), Protocol.AUDIO_HEADER_BYTES)
        assertEquals(constants.getInt("nackHeaderBytes"), Protocol.NACK_HEADER_BYTES)
        assertEquals(constants.getInt("nackMaxSequences"), Protocol.NACK_MAX_SEQUENCES)
        assertEquals(28, Protocol.AUDIO_HEADER_BYTES)
        assertEquals(16, Protocol.NACK_HEADER_BYTES)
        assertEquals(64, Protocol.NACK_MAX_SEQUENCES)

        assertEquals(constants.getInt("flagSilence"), Protocol.FLAG_SILENCE)
        assertEquals(constants.getInt("flagRetransmit"), Protocol.FLAG_RETRANSMIT)
        assertEquals(0x01, Protocol.FLAG_SILENCE)
        assertEquals(0x02, Protocol.FLAG_RETRANSMIT)

        assertEquals(constants.getInt("retransmitWindowMs"), Protocol.RETRANSMIT_WINDOW_MS)
        assertEquals(constants.getInt("retransmitWindowPacketsMusic"), Protocol.RETRANSMIT_WINDOW_PACKETS)
        assertEquals(600, Protocol.RETRANSMIT_WINDOW_MS)
        assertEquals(30, Protocol.RETRANSMIT_WINDOW_PACKETS)

        assertEquals(
            constants.getJSONArray("modeOrder").toStringList(),
            Protocol.MODE_ORDER,
        )
        assertEquals(
            constants.getJSONArray("modeOrder").toStringList(),
            AudioMode.entries.map { it.jsonName },
        )
        assertEquals(listOf("low", "balanced", "music"), Protocol.MODE_ORDER)
    }

    @Test
    fun discoveryControlAndNackTimingsMatchVectors() {
        val discovery = constants.getJSONObject("discovery")
        assertEquals(discovery.getInt("requestIntervalMs"), Protocol.DISCOVERY_REQUEST_INTERVAL_MS)
        assertEquals(discovery.getInt("deviceExpiryMs"), Protocol.DISCOVERY_DEVICE_EXPIRY_MS)
        assertEquals(discovery.getInt("maxDatagramBytes"), Protocol.DISCOVERY_MAX_DATAGRAM_BYTES)

        val control = constants.getJSONObject("control")
        assertEquals(control.getInt("maxLineBytes"), Protocol.CONTROL_MAX_LINE_BYTES)
        assertEquals(control.getInt("handshakeTimeoutMs"), Protocol.HANDSHAKE_TIMEOUT_MS)
        assertEquals(control.getInt("heartbeatIntervalMs"), Protocol.HEARTBEAT_INTERVAL_MS)
        assertEquals(control.getInt("idleTimeoutMs"), Protocol.IDLE_TIMEOUT_MS)
        assertEquals(control.getInt("statsIntervalMs"), Protocol.STATS_INTERVAL_MS)
        assertEquals(control.getInt("modeSwitchTimeoutMs"), Protocol.MODE_SWITCH_TIMEOUT_MS)

        val nack = constants.getJSONObject("nack")
        assertEquals(nack.getInt("maxAttemptsPerPacket"), Protocol.NACK_MAX_ATTEMPTS)
        assertEquals(nack.getInt("retryIntervalMs"), Protocol.NACK_RETRY_INTERVAL_MS)

        assertEquals(2000, Protocol.DISCOVERY_REQUEST_INTERVAL_MS)
        assertEquals(7000, Protocol.DISCOVERY_DEVICE_EXPIRY_MS)
        assertEquals(1200, Protocol.DISCOVERY_MAX_DATAGRAM_BYTES)
        assertEquals(4096, Protocol.CONTROL_MAX_LINE_BYTES)
        assertEquals(3000, Protocol.HANDSHAKE_TIMEOUT_MS)
        assertEquals(1000, Protocol.HEARTBEAT_INTERVAL_MS)
        assertEquals(5000, Protocol.IDLE_TIMEOUT_MS)
        assertEquals(500, Protocol.STATS_INTERVAL_MS)
        assertEquals(2000, Protocol.MODE_SWITCH_TIMEOUT_MS)
        assertEquals(3, Protocol.NACK_MAX_ATTEMPTS)
        assertEquals(25, Protocol.NACK_RETRY_INTERVAL_MS)
    }

    @Test
    fun modeTableMatchesVectorsAndDerivedFormulas() {
        val modes = constants.getJSONArray("modes")
        assertEquals(AudioMode.entries.size, modes.length())
        assertEquals(3, modes.length())

        for (index in 0 until modes.length()) {
            val vector = modes.getJSONObject(index)
            val name = vector.getString("name")
            val mode = AudioMode.fromJson(name)
                ?: throw AssertionError("Unknown mode in vectors: $name")
            assertEquals(name, mode.jsonName)
            assertEquals(vector.getInt("id"), mode.id)
            assertEquals(vector.getInt("formatId"), mode.formatId)
            assertEquals(vector.getString("format"), mode.formatName)
            assertEquals(vector.getInt("packetMs"), mode.packetMs)
            assertEquals(vector.getInt("frameCount"), mode.frameCount)
            assertEquals(vector.getInt("initialTargetMs"), mode.initialTargetMs)
            assertEquals(vector.getInt("targetMinMs"), mode.targetMinMs)
            assertEquals(vector.getInt("targetMaxMs"), mode.targetMaxMs)
            assertEquals(vector.getInt("maxBufferMs"), mode.maxBufferMs)
            assertEquals(vector.getBoolean("nackEnabled"), mode.nackEnabled)
            assertEquals(vector.getInt("payloadBytes"), mode.payloadBytes)
            assertEquals(vector.getInt("packetsPerSecond"), mode.packetsPerSecond)
            assertEquals(vector.getInt("bitrateBps"), mode.bitrateBps)

            // Derived protocol formulas from §2.
            assertEquals(48000 * mode.packetMs / 1000, mode.frameCount)
            assertEquals(mode.frameCount * Protocol.CHANNELS * mode.format.bytesPerSample, mode.payloadBytes)
            assertEquals(1000 / mode.packetMs, mode.packetsPerSecond)
            assertEquals(mode.payloadBytes * 8 * mode.packetsPerSecond, mode.bitrateBps)
            assertEquals(Protocol.AUDIO_HEADER_BYTES + mode.payloadBytes, mode.packetBytes)
            assertEquals(vector.getInt("payloadBytes") + Protocol.AUDIO_HEADER_BYTES, mode.packetBytes)

            // Target range contract.
            assertTrue(mode.initialTargetMs in mode.targetMinMs..mode.targetMaxMs)
            assertTrue(mode.targetMinMs < mode.targetMaxMs)
            assertTrue(mode.maxBufferMs > mode.targetMaxMs)
        }

        // Exact table from protocol §2.
        assertEquals(5, AudioMode.LOW.packetMs)
        assertEquals(240, AudioMode.LOW.frameCount)
        assertEquals(960, AudioMode.LOW.payloadBytes)
        assertEquals(20, AudioMode.LOW.initialTargetMs)
        assertEquals(15, AudioMode.LOW.targetMinMs)
        assertEquals(25, AudioMode.LOW.targetMaxMs)
        assertEquals(40, AudioMode.LOW.maxBufferMs)
        assertFalse(AudioMode.LOW.nackEnabled)

        assertEquals(10, AudioMode.BALANCED.packetMs)
        assertEquals(480, AudioMode.BALANCED.frameCount)
        assertEquals(1920, AudioMode.BALANCED.payloadBytes)
        assertEquals(60, AudioMode.BALANCED.initialTargetMs)
        assertEquals(50, AudioMode.BALANCED.targetMinMs)
        assertEquals(80, AudioMode.BALANCED.targetMaxMs)
        assertEquals(120, AudioMode.BALANCED.maxBufferMs)
        assertFalse(AudioMode.BALANCED.nackEnabled)

        assertEquals(20, AudioMode.MUSIC.packetMs)
        assertEquals(960, AudioMode.MUSIC.frameCount)
        assertEquals(7680, AudioMode.MUSIC.payloadBytes)
        assertEquals(320, AudioMode.MUSIC.initialTargetMs)
        assertEquals(300, AudioMode.MUSIC.targetMinMs)
        assertEquals(400, AudioMode.MUSIC.targetMaxMs)
        assertEquals(600, AudioMode.MUSIC.maxBufferMs)
        assertTrue(AudioMode.MUSIC.nackEnabled)

        assertEquals(988, AudioMode.LOW.packetBytes)
        assertEquals(1948, AudioMode.BALANCED.packetBytes)
        assertEquals(7708, AudioMode.MUSIC.packetBytes)

        assertEquals(AudioMode.LOW, AudioMode.fromId(0))
        assertEquals(AudioMode.BALANCED, AudioMode.fromId(1))
        assertEquals(AudioMode.MUSIC, AudioMode.fromId(2))
        assertNull(AudioMode.fromId(3))
        assertNull(AudioMode.fromJson("turbo"))
    }

    @Test
    fun formatEnumMatchesVectors() {
        assertEquals(AudioFormat.PCM16, AudioFormat.fromId(1))
        assertEquals(AudioFormat.FLOAT32, AudioFormat.fromId(2))
        assertEquals("pcm16", AudioFormat.PCM16.jsonName)
        assertEquals("float32", AudioFormat.FLOAT32.jsonName)
        assertEquals(2, AudioFormat.PCM16.bytesPerSample)
        assertEquals(4, AudioFormat.FLOAT32.bytesPerSample)
        assertEquals(AudioFormat.PCM16, AudioMode.LOW.format)
        assertEquals(AudioFormat.PCM16, AudioMode.BALANCED.format)
        assertEquals(AudioFormat.FLOAT32, AudioMode.MUSIC.format)
        assertNull(AudioFormat.fromId(0))
        assertNull(AudioFormat.fromJson("pcm24"))
    }

    @Test
    fun errorAndModeSwitchEnumsCoverProtocolValues() {
        assertEquals(
            listOf(
                "badJson",
                "unsupportedVersion",
                "badMessage",
                "busy",
                "invalidMode",
                "switchInProgress",
                "timeout",
                "internalError",
            ),
            ErrorCode.entries.map { it.wire },
        )
        assertEquals(
            listOf("invalidMode", "switchInProgress", "internalError"),
            ModeSwitchError.entries.map { it.wire },
        )
        for (code in ErrorCode.entries) {
            assertEquals(code, ErrorCode.fromWire(code.wire))
        }
        assertNull(ErrorCode.fromWire("nope"))
        for (error in ModeSwitchError.entries) {
            assertEquals(error, ModeSwitchError.fromWire(error.wire))
        }
        assertNull(ModeSwitchError.fromWire("busy"))
    }
}
