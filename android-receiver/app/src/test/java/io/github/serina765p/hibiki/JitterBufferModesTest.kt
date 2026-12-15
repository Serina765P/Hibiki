package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.audio.JitterBuffer
import io.github.serina765p.hibiki.audio.JitterState
import io.github.serina765p.hibiki.protocol.AudioMode
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * JitterBuffer behaviour common to all three modes: prebuffer timing, reorder/recovery,
 * conceal/advance, underrun/rebuffer, overflow trimming, sequence wrap, duplicates and
 * the clock-injected API. Music-specific NACK behaviour lives in JitterBufferNackTest;
 * balanced target adaptation lives in JitterBufferBalancedTest.
 */
class JitterBufferModesTest {
    private fun feed(
        buffer: JitterBuffer,
        mode: AudioMode,
        startSequence: Long,
        count: Int,
        atMs: Long,
        sessionId: Long = TEST_SESSION_ID,
    ) {
        for (i in 0 until count) {
            buffer.onPacket(makePacket(mode, startSequence + i, sessionId), atMs)
        }
    }

    @Test
    fun prebufferWaitsForEachModesInitialTarget() {
        for (mode in AudioMode.entries) {
            val buffer = JitterBuffer(mode, TEST_SESSION_ID)
            val packets = mode.initialTargetMs / mode.packetMs
            feed(buffer, mode, 0L, packets, 0L)

            var snapshot = buffer.snapshot()
            assertEquals(mode, snapshot.mode)
            assertEquals(JitterState.PREBUFFERING, snapshot.state)
            assertFalse(snapshot.playing)
            assertFalse(buffer.isPlaying)
            assertEquals(mode.initialTargetMs.toDouble(), snapshot.bufferMs, 0.0)
            assertEquals(packets, snapshot.bufferedPackets)
            assertEquals(mode.initialTargetMs, snapshot.prebufferTargetMs)
            assertEquals(mode.initialTargetMs, snapshot.targetMs)
            assertTrue(snapshot.targetMs in mode.targetMinMs..mode.targetMaxMs)
            assertEquals(packets.toLong(), snapshot.packetsReceived)
            assertEquals(0L, snapshot.packetsLost)
            assertEquals(0L, snapshot.packetsRecovered)
            assertEquals(0L, snapshot.underruns)

            // One millisecond before the target the buffer must still be prebuffering.
            assertNone(buffer.poll(mode.initialTargetMs.toLong() - 1L))
            assertEquals(JitterState.PREBUFFERING, buffer.snapshot().state)
            assertFalse(buffer.snapshot().playing)

            // Exactly at the target playback starts with the first packet.
            assertPlay(buffer.poll(mode.initialTargetMs.toLong()), 0L)
            snapshot = buffer.snapshot()
            assertEquals(JitterState.PLAYING, snapshot.state)
            assertTrue(snapshot.playing)
            assertTrue(buffer.isPlaying)
            assertEquals(
                mode.initialTargetMs.toDouble() - mode.packetMs.toDouble(),
                snapshot.bufferMs,
                0.0,
            )
            assertEquals(1L, snapshot.nextSequence)
            assertEquals(packets.toLong() - 1L, snapshot.highestSequence)
        }
    }

    @Test
    fun outOfOrderPacketIsReorderedAndCountedAsRecovered() {
        val buffer = JitterBuffer(AudioMode.LOW, TEST_SESSION_ID)
        // 0 arrives, then 2 (creates hole 1), then late original 1 before playback.
        buffer.onPacket(makePacket(AudioMode.LOW, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.LOW, 2L), 5L)
        buffer.onPacket(makePacket(AudioMode.LOW, 1L), 10L)

        var snapshot = buffer.snapshot()
        assertEquals(3L, snapshot.packetsReceived)
        assertEquals(1L, snapshot.packetsLost)
        assertEquals(1L, snapshot.packetsRecovered)
        assertEquals(0, snapshot.missingPackets)
        assertEquals(15.0, snapshot.bufferMs, 0.0)
        assertEquals(0L, snapshot.nextSequence)
        assertEquals(2L, snapshot.highestSequence)

        assertNone(buffer.poll(19L))
        assertPlay(buffer.poll(20L), 0L)
        assertPlay(buffer.poll(25L), 1L)
        assertPlay(buffer.poll(30L), 2L)

        snapshot = buffer.snapshot()
        assertTrue(snapshot.packetsRecovered <= snapshot.packetsLost)
        assertEquals(0.0, snapshot.bufferMs, 0.0)
        assertEquals(3L, snapshot.nextSequence)
    }

    @Test
    fun missingPlayheadIsConcealedWhenNewerAudioIsBuffered() {
        val buffer = JitterBuffer(AudioMode.LOW, TEST_SESSION_ID)
        buffer.onPacket(makePacket(AudioMode.LOW, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.LOW, 2L), 5L)

        var snapshot = buffer.snapshot()
        assertEquals(1L, snapshot.packetsLost)
        assertEquals(0L, snapshot.packetsRecovered)
        assertEquals(1, snapshot.missingPackets)
        assertEquals(10.0, snapshot.bufferMs, 0.0)

        assertNone(buffer.poll(19L))
        assertPlay(buffer.poll(20L), 0L)
        // Sequence 1 is missing but sequence 2 is buffered: one packet slot of silence.
        assertConceal(buffer.poll(25L), 1L)
        snapshot = buffer.snapshot()
        assertTrue(snapshot.playing)
        assertEquals(2L, snapshot.nextSequence)
        assertEquals(0, snapshot.missingPackets)
        assertEquals(1L, snapshot.packetsLost)
        assertEquals(0L, snapshot.packetsRecovered)

        assertPlay(buffer.poll(30L), 2L)
        // No data remains when the next slot is due: one underrun.
        assertRebuffer(buffer.poll(35L))
        snapshot = buffer.snapshot()
        assertEquals(JitterState.IDLE, snapshot.state)
        assertFalse(snapshot.playing)
        assertEquals(1L, snapshot.underruns)
        assertEquals(0.0, snapshot.bufferMs, 0.0)
        assertEquals(1L, snapshot.packetsLost)
        assertEquals(0L, snapshot.packetsRecovered)
        assertEquals(2L, snapshot.packetsReceived)
    }

    @Test
    fun lateOriginalArrivingBeforePlayheadIsRecovered() {
        val buffer = JitterBuffer(AudioMode.LOW, TEST_SESSION_ID)
        buffer.onPacket(makePacket(AudioMode.LOW, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.LOW, 2L), 5L)
        buffer.onPacket(makePacket(AudioMode.LOW, 1L), 15L)

        val snapshot = buffer.snapshot()
        assertEquals(1L, snapshot.packetsLost)
        assertEquals(1L, snapshot.packetsRecovered)
        assertEquals(0, snapshot.missingPackets)
        assertEquals(3L, snapshot.packetsReceived)

        assertPlay(buffer.poll(20L), 0L)
        assertPlay(buffer.poll(25L), 1L)
        assertPlay(buffer.poll(30L), 2L)
    }

    @Test
    fun latePacketAfterPlayheadPassedIsDiscardedAndDuplicatesAreIgnored() {
        val buffer = JitterBuffer(AudioMode.LOW, TEST_SESSION_ID)
        buffer.onPacket(makePacket(AudioMode.LOW, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.LOW, 2L), 5L)
        // Duplicates while still buffered.
        buffer.onPacket(makePacket(AudioMode.LOW, 0L), 6L)
        buffer.onPacket(makePacket(AudioMode.LOW, 2L), 7L)
        assertEquals(2L, buffer.snapshot().packetsReceived)
        assertEquals(1L, buffer.snapshot().packetsLost)

        assertPlay(buffer.poll(20L), 0L)
        // Playhead advances past the missing slot 1.
        assertConceal(buffer.poll(25L), 1L)
        assertEquals(2L, buffer.snapshot().nextSequence)

        // Late original for slot 1 arrives after the playhead passed it: dropped, not recovered.
        buffer.onPacket(makePacket(AudioMode.LOW, 1L), 26L)
        // Old/consumed packets are also dropped.
        buffer.onPacket(makePacket(AudioMode.LOW, 0L), 27L)
        val snapshot = buffer.snapshot()
        assertEquals(2L, snapshot.packetsReceived)
        assertEquals(1L, snapshot.packetsLost)
        assertEquals(0L, snapshot.packetsRecovered)
        assertEquals(2L, snapshot.highestSequence)

        assertPlay(buffer.poll(30L), 2L)
    }

    @Test
    fun underrunRebuffersAndNewStreamStartsFromItsOwnBaseline() {
        val buffer = JitterBuffer(AudioMode.LOW, TEST_SESSION_ID)
        for (i in 0 until 4) {
            buffer.onPacket(makePacket(AudioMode.LOW, i.toLong()), i * 5L)
        }
        assertNone(buffer.poll(19L))
        assertPlay(buffer.poll(20L), 0L)
        assertPlay(buffer.poll(25L), 1L)
        assertPlay(buffer.poll(30L), 2L)
        assertPlay(buffer.poll(35L), 3L)

        var snapshot = buffer.snapshot()
        assertTrue(snapshot.playing)
        assertEquals(0.0, snapshot.bufferMs, 0.0)
        assertEquals(4L, snapshot.nextSequence)
        assertEquals(0L, snapshot.underruns)

        // Buffer is empty at the next slot: rebuffer, one underrun, stream state reset.
        assertRebuffer(buffer.poll(40L))
        snapshot = buffer.snapshot()
        assertEquals(JitterState.IDLE, snapshot.state)
        assertFalse(snapshot.playing)
        assertEquals(1L, snapshot.underruns)
        assertEquals(0.0, snapshot.bufferMs, 0.0)
        assertNull(snapshot.nextSequence)
        assertNull(snapshot.highestSequence)
        assertEquals(4L, snapshot.packetsReceived)
        assertNone(buffer.poll(45L))

        // A new stream begins at sequence 100 after the rebuffer. The gap 4..99 is not a
        // loss: the baseline resets to the first valid packet of the new stream.
        buffer.onPacket(makePacket(AudioMode.LOW, 100L), 50L)
        snapshot = buffer.snapshot()
        assertEquals(JitterState.PREBUFFERING, snapshot.state)
        assertEquals(100L, snapshot.nextSequence)
        assertEquals(100L, snapshot.highestSequence)
        // No packetsLost for the 4..99 gap: the baseline reset at the underrun.
        assertEquals(0L, snapshot.packetsLost)
        assertEquals(5L, snapshot.packetsReceived)
        assertEquals(1L, snapshot.underruns)
        assertEquals(20L, buffer.millisUntilNextAction(50L))
        assertNone(buffer.poll(69L))
        assertPlay(buffer.poll(70L), 100L)
        assertEquals(5L, buffer.millisUntilNextAction(70L))

        buffer.onPacket(makePacket(AudioMode.LOW, 101L), 75L)
        assertPlay(buffer.poll(75L), 101L)
    }

    @Test
    fun overflowDropsOldestAudioAndAdvancesPlayheadForEveryMode() {
        for (mode in AudioMode.entries) {
            val buffer = JitterBuffer(mode, TEST_SESSION_ID)
            val capacity = mode.maxBufferMs / mode.packetMs
            val count = capacity + 1
            feed(buffer, mode, 0L, count, 0L)

            var snapshot = buffer.snapshot()
            assertEquals(mode.jsonName, mode.maxBufferMs.toDouble(), snapshot.bufferMs, 0.0)
            assertEquals(mode.jsonName, capacity, snapshot.bufferedPackets)
            assertEquals(mode.jsonName, 1L, snapshot.nextSequence)
            assertEquals(mode.jsonName, (count - 1).toLong(), snapshot.highestSequence)
            assertEquals(mode.jsonName, count.toLong(), snapshot.packetsReceived)
            // Overflow drops are not losses and do not create conceal slots.
            assertEquals(mode.jsonName, 0L, snapshot.packetsLost)
            assertEquals(mode.jsonName, 0, snapshot.missingPackets)

            // The oldest packet (sequence 0) was dropped, so playback starts at sequence 1.
            assertPlay(buffer.poll(mode.initialTargetMs.toLong()), 1L)
            snapshot = buffer.snapshot()
            assertEquals(
                mode.jsonName,
                (capacity - 1) * mode.packetMs.toDouble(),
                snapshot.bufferMs,
                0.0,
            )
            assertEquals(mode.jsonName, 2L, snapshot.nextSequence)
            assertEquals(mode.jsonName, 0L, snapshot.packetsLost)
        }
    }

    @Test
    fun sequenceWrapAcross0xFFFFFFFFIsHandled() {
        val buffer = JitterBuffer(AudioMode.LOW, TEST_SESSION_ID)
        buffer.onPacket(makePacket(AudioMode.LOW, 0xFFFFFFFEL), 0L)
        buffer.onPacket(makePacket(AudioMode.LOW, 0xFFFFFFFFL), 5L)
        buffer.onPacket(makePacket(AudioMode.LOW, 1L), 10L)

        var snapshot = buffer.snapshot()
        assertEquals(0xFFFFFFFEL, snapshot.nextSequence)
        assertEquals(1L, snapshot.highestSequence)
        assertEquals(1L, snapshot.packetsLost)
        assertEquals(1, snapshot.missingPackets)

        // Sequence 0 (the wrapped hole) arrives late but in time.
        buffer.onPacket(makePacket(AudioMode.LOW, 0L), 12L)
        snapshot = buffer.snapshot()
        assertEquals(1L, snapshot.packetsRecovered)
        assertEquals(0, snapshot.missingPackets)
        assertEquals(4L, snapshot.packetsReceived)

        assertNone(buffer.poll(19L))
        assertPlay(buffer.poll(20L), 0xFFFFFFFEL)
        assertPlay(buffer.poll(25L), 0xFFFFFFFFL)
        assertPlay(buffer.poll(30L), 0L)
        assertPlay(buffer.poll(35L), 1L)
    }

    @Test
    fun packetsForAnotherModeAreIgnored() {
        val buffer = JitterBuffer(AudioMode.LOW, TEST_SESSION_ID)
        buffer.onPacket(makePacket(AudioMode.MUSIC, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.BALANCED, 0L), 0L)
        val snapshot = buffer.snapshot()
        assertEquals(JitterState.IDLE, snapshot.state)
        assertEquals(0L, snapshot.packetsReceived)
        assertNone(buffer.poll(1000L))

        buffer.onPacket(makePacket(AudioMode.LOW, 7L), 1000L)
        assertEquals(1L, buffer.snapshot().packetsReceived)
        assertEquals(7L, buffer.snapshot().nextSequence)
    }

    @Test
    fun reorderAndRecoveryBehaveConsistentlyAcrossAllModes() {
        for (mode in AudioMode.entries) {
            val buffer = JitterBuffer(mode, TEST_SESSION_ID)
            val step = mode.packetMs.toLong()
            val target = mode.initialTargetMs.toLong()

            buffer.onPacket(makePacket(mode, 0L), 0L)
            buffer.onPacket(makePacket(mode, 2L), step) // hole 1
            var snapshot = buffer.snapshot()
            assertEquals(mode.jsonName, 1L, snapshot.packetsLost)
            assertEquals(mode.jsonName, 1, snapshot.missingPackets)

            buffer.onPacket(makePacket(mode, 1L), 2 * step) // late original before playback
            snapshot = buffer.snapshot()
            assertEquals(mode.jsonName, 1L, snapshot.packetsRecovered)
            assertEquals(mode.jsonName, 0, snapshot.missingPackets)
            assertEquals(mode.jsonName, 3.0 * mode.packetMs.toDouble(), snapshot.bufferMs, 0.0)

            assertNone(buffer.poll(target - 1L))
            assertPlay(buffer.poll(target), 0L)
            assertPlay(buffer.poll(target + step), 1L)
            assertPlay(buffer.poll(target + 2 * step), 2L)
            assertRebuffer(buffer.poll(target + 3 * step))
            snapshot = buffer.snapshot()
            assertEquals(mode.jsonName, 1L, snapshot.underruns)
            assertEquals(mode.jsonName, 1L, snapshot.packetsRecovered)
            assertEquals(mode.jsonName, 1L, snapshot.packetsLost)
        }
    }

    @Test
    fun concealAndUnderrunBehaveConsistentlyAcrossAllModes() {
        for (mode in AudioMode.entries) {
            val buffer = JitterBuffer(mode, TEST_SESSION_ID)
            val step = mode.packetMs.toLong()
            val target = mode.initialTargetMs.toLong()

            buffer.onPacket(makePacket(mode, 0L), 0L)
            buffer.onPacket(makePacket(mode, 2L), step) // hole 1 is never filled

            assertPlay(buffer.poll(target), 0L)
            assertConceal(buffer.poll(target + step), 1L)
            assertPlay(buffer.poll(target + 2 * step), 2L)
            assertRebuffer(buffer.poll(target + 3 * step))

            val snapshot = buffer.snapshot()
            assertEquals(mode.jsonName, 1L, snapshot.packetsLost)
            assertEquals(mode.jsonName, 0L, snapshot.packetsRecovered)
            assertEquals(mode.jsonName, 1L, snapshot.underruns)
            assertEquals(mode.jsonName, 2L, snapshot.packetsReceived)
        }
    }

    @Test
    fun injectedClockDrivesPrebufferAndCadence() {
        val fake = FakeClock(1000L)
        val buffer = JitterBuffer(AudioMode.LOW, TEST_SESSION_ID, clock = { fake.nowMs })

        buffer.onPacket(makePacket(AudioMode.LOW, 0L))
        fake.nowMs = 1005L
        buffer.onPacket(makePacket(AudioMode.LOW, 1L))
        fake.nowMs = 1010L
        buffer.onPacket(makePacket(AudioMode.LOW, 2L))
        fake.nowMs = 1015L
        buffer.onPacket(makePacket(AudioMode.LOW, 3L))

        fake.nowMs = 1019L
        assertNone(buffer.poll())
        assertEquals(JitterState.PREBUFFERING, buffer.snapshot().state)
        assertEquals(1L, buffer.millisUntilNextAction())

        fake.nowMs = 1020L
        assertPlay(buffer.poll(), 0L)
        assertEquals(5L, buffer.millisUntilNextAction(1020L))
        fake.nowMs = 1021L
        assertEquals(4L, buffer.millisUntilNextAction())

        fake.nowMs = 1025L
        assertPlay(buffer.poll(), 1L)
        fake.nowMs = 1030L
        assertPlay(buffer.poll(), 2L)
        fake.nowMs = 1035L
        assertPlay(buffer.poll(), 3L)
        fake.nowMs = 1040L
        assertRebuffer(buffer.poll())
        assertEquals(1L, buffer.snapshot().underruns)
    }

    @Test
    fun jitterEstimateUsesSmoothedArrivalDeviation() {
        val buffer = JitterBuffer(AudioMode.LOW, TEST_SESSION_ID)
        buffer.onPacket(makePacket(AudioMode.LOW, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.LOW, 1L), 9L) // 9 ms vs 5 ms expected => delta 4
        buffer.onPacket(makePacket(AudioMode.LOW, 2L), 13L) // 4 ms => delta 1
        buffer.onPacket(makePacket(AudioMode.LOW, 3L), 18L) // 5 ms => delta 0

        // EWMA (divisor 16): 4.0 -> 3.8125 -> 3.57421875.
        val expected = 3.57421875
        assertEquals(expected, buffer.snapshot().jitterMs, 1e-9)
        assertTrue(buffer.snapshot().jitterMs > 0.0)
        // Low mode keeps its fixed 20 ms target even when jitter is high.
        assertEquals(20, buffer.snapshot().targetMs)
    }
}
