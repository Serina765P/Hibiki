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
 * Balanced-mode smooth target control (§8.3): fixed 10 ms modulation steps inside the
 * 50..80 ms range, raised immediately on underrun and held for 3 s, raised under
 * sustained arrival jitter, and lowered only after the hold expires and jitter is calm.
 * All expected values are deterministic because the clock and packet arrival times are
 * fully controlled by the test.
 */
class JitterBufferBalancedTest {
    @Test
    fun targetAdaptsUpOnUnderrunAndBackDownWhenCalmWithinBounds() {
        val buffer = JitterBuffer(AudioMode.BALANCED, TEST_SESSION_ID)
        var sequence = 0L
        var t = 0L

        // Phase 1: regular 10 ms arrival cadence from 0..1060 ms.
        // Prebuffer 60 ms starts playback at t=60. At t=1060 (1 s of playing with zero
        // jitter) the target steps 60 -> 50; the queue itself stays at 60 ms.
        while (t <= 1060L) {
            buffer.onPacket(makePacket(AudioMode.BALANCED, sequence), t)
            sequence++
            val action = buffer.poll(t)
            val snapshot = buffer.snapshot()
            assertTrue("target ${snapshot.targetMs} out of range at $t", snapshot.targetMs in 50..80)
            when (t) {
                0L -> {
                    assertNone(action)
                    assertEquals(JitterState.PREBUFFERING, snapshot.state)
                    assertEquals(60, snapshot.targetMs)
                    assertEquals(60, snapshot.prebufferTargetMs)
                    assertEquals(10.0, snapshot.bufferMs, 0.0)
                }
                60L -> {
                    assertPlay(action, 0L)
                    assertEquals(JitterState.PLAYING, snapshot.state)
                    assertTrue(snapshot.playing)
                    assertEquals(60, snapshot.targetMs)
                    assertEquals(60.0, snapshot.bufferMs, 0.0)
                }
                70L -> {
                    assertPlay(action, 1L)
                    assertEquals(60, snapshot.targetMs)
                    assertEquals(60.0, snapshot.bufferMs, 0.0)
                }
                1060L -> {
                    assertPlay(action, 100L)
                    assertEquals("1 s of zero-jitter playback lowers target by one step", 50, snapshot.targetMs)
                    assertEquals("queue stays at the prebuffer level", 60.0, snapshot.bufferMs, 0.0)
                }
            }
            t += 10L
        }

        // Phase 2: stop feeding. The 6 queued packets drain at 10 ms per slot; the next
        // slot (1130 ms) is empty -> one underrun, target bumped 50 -> 60, state reset.
        var pollTime = 1070L
        while (pollTime <= 1130L) {
            val action = buffer.poll(pollTime)
            if (pollTime < 1130L) {
                assertPlay(action, 101L + (pollTime - 1070L) / 10L)
            } else {
                assertRebuffer(action)
            }
            pollTime += 10L
        }
        var snapshot = buffer.snapshot()
        assertEquals(JitterState.IDLE, snapshot.state)
        assertFalse(snapshot.playing)
        assertEquals("underrun bumps target 50 -> 60", 60, snapshot.targetMs)
        assertEquals(1L, snapshot.underruns)
        assertEquals(0.0, snapshot.bufferMs, 0.0)
        assertNull(snapshot.nextSequence)
        assertNull(snapshot.highestSequence)

        // Phase 3: new stream (sequence 500+) starts at 1140 ms with 10 ms cadence and
        // must prebuffer for the bumped 60 ms target before resuming at t=1200.
        var nextSequence = 500L
        var feedTime = 1140L
        while (feedTime <= 1200L) {
            buffer.onPacket(makePacket(AudioMode.BALANCED, nextSequence), feedTime)
            nextSequence++
            val action = buffer.poll(feedTime)
            if (feedTime < 1200L) {
                assertNone(action)
                if (feedTime == 1150L) {
                    val prebuffering = buffer.snapshot()
                    assertEquals(JitterState.PREBUFFERING, prebuffering.state)
                    assertEquals(60, prebuffering.prebufferTargetMs)
                    assertEquals(60, prebuffering.targetMs)
                }
            } else {
                assertPlay(action, 500L)
            }
            feedTime += 10L
        }
        snapshot = buffer.snapshot()
        assertEquals(60, snapshot.targetMs)
        assertEquals(60.0, snapshot.bufferMs, 0.0)
        assertEquals(1L, snapshot.underruns)

        // Phase 4: keep a steady 10 ms cadence. The target is held at 60 for 3 s after the
        // underrun (until t=4130), then steps down to 50.
        var steadyTime = 1210L
        while (steadyTime <= 4130L) {
            buffer.onPacket(makePacket(AudioMode.BALANCED, nextSequence), steadyTime)
            nextSequence++
            val action = buffer.poll(steadyTime)
            assertPlay(action, 501L + (steadyTime - 1210L) / 10L)
            val state = buffer.snapshot()
            assertTrue("target ${state.targetMs} out of range at $steadyTime", state.targetMs in 50..80)
            when (steadyTime) {
                2130L -> assertEquals("hold after underrun (1 s elapsed)", 60, state.targetMs)
                3130L -> assertEquals("hold after underrun (2 s elapsed)", 60, state.targetMs)
                4130L -> assertEquals("hold expires at 3 s; calm jitter lowers target", 50, state.targetMs)
            }
            steadyTime += 10L
        }
        snapshot = buffer.snapshot()
        assertEquals(JitterState.PLAYING, snapshot.state)
        assertTrue(snapshot.playing)
        assertEquals(50, snapshot.targetMs)
        assertEquals(60.0, snapshot.bufferMs, 0.0)
        assertEquals(1L, snapshot.underruns)
        assertEquals(0L, snapshot.packetsLost)
    }

    @Test
    fun sustainedArrivalJitterRaisesTargetToTheUpperBound() {
        val buffer = JitterBuffer(AudioMode.BALANCED, TEST_SESSION_ID)
        var sequence = 0L
        var t = 0L

        // Regular 10 ms arrivals for the first 60 ms, then 5-packet bursts every 50 ms
        // (still 100 packets/s on average). Within a burst arrivals are 0 ms apart
        // (delta 10 ms) and between bursts 50 ms apart (delta 40 ms); the smoothed jitter
        // settles just above 15 ms, which should drive the target to 80 ms in two steps.
        while (t <= 2500L) {
            val arrivals = when {
                t <= 60L -> 1
                t >= 80L && (t - 80L) % 50L == 0L -> 5
                else -> 0
            }
            for (i in 0 until arrivals) {
                buffer.onPacket(makePacket(AudioMode.BALANCED, sequence), t)
                sequence++
            }
            val action = buffer.poll(t)
            val snapshot = buffer.snapshot()
            assertTrue("target ${snapshot.targetMs} out of range at $t", snapshot.targetMs in 50..80)
            when (t) {
                60L -> {
                    assertPlay(action, 0L)
                    assertEquals(60, snapshot.targetMs)
                }
                1060L -> assertEquals("jitter raises target 60 -> 70", 70, snapshot.targetMs)
                2060L -> assertEquals("sustained jitter raises target 70 -> 80", 80, snapshot.targetMs)
                2500L -> assertEquals("target stays capped at 80", 80, snapshot.targetMs)
            }
            t += 10L
        }

        val snapshot = buffer.snapshot()
        assertEquals(JitterState.PLAYING, snapshot.state)
        assertEquals(80, snapshot.targetMs)
        assertTrue("jitter estimate should exceed 10 ms", snapshot.jitterMs > 10.0)
        assertEquals(0L, snapshot.underruns)
        assertEquals(0L, snapshot.packetsLost)
        assertEquals(0, snapshot.missingPackets)
    }
}
