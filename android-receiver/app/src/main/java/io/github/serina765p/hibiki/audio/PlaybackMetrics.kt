package io.github.serina765p.hibiki.audio

import kotlin.math.roundToInt

/**
 * Pure helpers for the receiver statistics contract (§4.5, §8.4):
 *  - `playing` is true only when the jitter buffer is PLAYING and AudioTrack is playing;
 *  - `latencyMs = bufferMs + AudioTrack latency` while playing (AudioTrack latency
 *    contribution is 0 when not playing);
 *  - reported metrics are rounded to 0.1 ms for stable, human-readable stats.
 */
object PlaybackMetrics {
    fun round1(value: Double): Double = (value * 10.0).roundToInt() / 10.0

    fun effectivePlaying(jitterPlaying: Boolean, audioPlaying: Boolean): Boolean {
        return jitterPlaying && audioPlaying
    }

    fun latencyMs(bufferMs: Double, audioLatencyMs: Int, playing: Boolean): Double {
        val audioPart = if (playing && audioLatencyMs > 0) audioLatencyMs.toDouble() else 0.0
        return round1(bufferMs.coerceAtLeast(0.0) + audioPart)
    }
}
