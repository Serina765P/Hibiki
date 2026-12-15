package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.audio.PlaybackMetrics
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** Pure helpers behind stats `playing` and `latencyMs = bufferMs + AudioTrack latency` (§4.5). */
class PlaybackMetricsTest {
    @Test
    fun playingRequiresBothJitterBufferAndAudioTrackToBePlaying() {
        assertTrue(PlaybackMetrics.effectivePlaying(jitterPlaying = true, audioPlaying = true))
        assertFalse(PlaybackMetrics.effectivePlaying(jitterPlaying = false, audioPlaying = true))
        assertFalse(PlaybackMetrics.effectivePlaying(jitterPlaying = true, audioPlaying = false))
        assertFalse(PlaybackMetrics.effectivePlaying(jitterPlaying = false, audioPlaying = false))
    }

    @Test
    fun latencyAddsAudioTrackLatencyOnlyWhilePlaying() {
        // 312.5 ms buffered + 35 ms AudioTrack latency -> 347.5 ms (AudioTrack.getLatency is integral).
        assertEquals(347.5, PlaybackMetrics.latencyMs(312.5, 35, true), 0.0)
        // When not playing, the AudioTrack contribution is 0 and latency equals bufferMs.
        assertEquals(312.5, PlaybackMetrics.latencyMs(312.5, 35, false), 0.0)
        assertEquals(0.0, PlaybackMetrics.latencyMs(0.0, 35, false), 0.0)
        // Zero/negative AudioTrack latency cannot make the estimate negative or add anything.
        assertEquals(60.0, PlaybackMetrics.latencyMs(60.0, 0, true), 0.0)
        assertEquals(60.0, PlaybackMetrics.latencyMs(60.0, -5, true), 0.0)
        // A negative buffer value is clamped defensively.
        assertEquals(10.0, PlaybackMetrics.latencyMs(-30.0, 10, true), 0.0)
        // Realistic low-mode case: 20 ms buffer + 18 ms output latency.
        assertEquals(38.0, PlaybackMetrics.latencyMs(20.0, 18, true), 0.0)
    }

    @Test
    fun round1RoundsToTenthsOfAMillisecond() {
        assertEquals(2.4, PlaybackMetrics.round1(2.44), 0.0)
        assertEquals(2.5, PlaybackMetrics.round1(2.45), 0.0)
        assertEquals(0.0, PlaybackMetrics.round1(0.04), 0.0)
        assertEquals(600.0, PlaybackMetrics.round1(600.0), 0.0)
        assertEquals(320.0, PlaybackMetrics.round1(319.96), 0.0)
    }
}
