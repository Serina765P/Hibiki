package com.lanspeaker.receiver.audio

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import com.lanspeaker.receiver.protocol.AudioFormat as PcmFormat
import com.lanspeaker.receiver.protocol.AudioMode
import com.lanspeaker.receiver.protocol.Protocol

/**
 * Thin, failure-tolerant wrapper around one native [AudioTrack] for a single mode.
 *
 *  - 48 kHz stereo; low/balanced use ENCODING_PCM_16BIT, music uses ENCODING_PCM_FLOAT;
 *  - low mode requests PERFORMANCE_MODE_LOW_LATENCY;
 *  - the internal buffer holds about four packets, small enough for low latency and
 *    large enough to absorb playback-thread scheduling jitter;
 *  - wire payloads are byte-swapped from big-endian to native little-endian here;
 *  - every native call is guarded: a broken/denied output returns false so the playback
 *    loop can rebuild the track instead of crashing the service.
 */
class AudioOutput(private val mode: AudioMode) {
    @Volatile
    private var track: AudioTrack? = null

    @Volatile
    private var closed: Boolean = false

    /** Creates and validates the AudioTrack. Returns false when the platform refuses it. */
    fun open(volume: Float): Boolean {
        if (closed) return false
        val built = try {
            buildTrack()
        } catch (_: Throwable) {
            null
        }
        if (built == null) return false
        track = built
        setVolume(volume)
        return true
    }

    private fun buildTrack(): AudioTrack {
        val encoding = when (mode.format) {
            PcmFormat.PCM16 -> AudioTrack.ENCODING_PCM_16BIT
            PcmFormat.FLOAT32 -> AudioTrack.ENCODING_PCM_FLOAT
        }
        val minBufferBytes = AudioTrack.getMinBufferSize(
            Protocol.SAMPLE_RATE,
            AudioFormat.CHANNEL_OUT_STEREO,
            encoding,
        )
        // Four packets: low 20 ms, balanced 40 ms, music 80 ms (never below platform min).
        val desiredBytes = mode.payloadBytes * 4
        val bufferBytes = if (minBufferBytes > 0) maxOf(minBufferBytes, desiredBytes) else desiredBytes

        val attributes = AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
            .build()
        val format = AudioFormat.Builder()
            .setEncoding(encoding)
            .setSampleRate(Protocol.SAMPLE_RATE)
            .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
            .build()
        val builder = AudioTrack.Builder()
            .setAudioAttributes(attributes)
            .setAudioFormat(format)
            .setBufferSizeInBytes(bufferBytes)
            .setTransferMode(AudioTrack.MODE_STREAM)
        if (mode == AudioMode.LOW) {
            builder.setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
        }
        val created = builder.build()
        if (created.state != AudioTrack.STATE_INITIALIZED) {
            runCatching { created.release() }
            throw IllegalStateException("AudioTrack failed to initialize")
        }
        return created
    }

    val isReady: Boolean
        get() = track?.state == AudioTrack.STATE_INITIALIZED

    val isPlaying: Boolean
        get() = track?.playState == AudioTrack.PLAYSTATE_PLAYING

    fun play(): Boolean {
        val t = track ?: return false
        return try {
            if (t.playState != AudioTrack.PLAYSTATE_PLAYING) {
                t.play()
            }
            true
        } catch (_: Throwable) {
            false
        }
    }

    /** Pauses (if needed) and drops queued audio; used when entering a rebuffer. */
    fun pauseAndFlush() {
        val t = track ?: return
        try {
            if (t.playState == AudioTrack.PLAYSTATE_PLAYING) {
                t.pause()
            }
            t.flush()
        } catch (_: Throwable) {
            // A failed pause/flush is handled by the next write/play error path.
        }
    }

    fun setVolume(volume: Float) {
        val t = track ?: return
        try {
            t.setVolume(volume.coerceIn(0.0f, 1.0f))
        } catch (_: Throwable) {
            // Volume is best-effort; playback failures are detected on write/play.
        }
    }

    /** Estimated output latency reported by AudioTrack; 0 when not playing. */
    fun latencyMs(): Int {
        val t = track ?: return 0
        return try {
            if (t.playState == AudioTrack.PLAYSTATE_PLAYING) {
                t.latency.coerceAtLeast(0)
            } else {
                0
            }
        } catch (_: Throwable) {
            0
        }
    }

    /** Byte-swaps a big-endian wire payload and writes it to AudioTrack (blocking). */
    fun writePayload(wirePayload: ByteArray): Boolean {
        val native = PcmEndian.toLittleEndianPayload(wirePayload, mode)
        return writeRaw(native)
    }

    /** Writes one packet of silence for concealment / keep-alive padding. */
    fun writeSilence(payloadBytes: Int): Boolean {
        return writeRaw(ByteArray(payloadBytes))
    }

    private fun writeRaw(data: ByteArray): Boolean {
        val t = track ?: return false
        return try {
            var offset = 0
            while (offset < data.size) {
                val written = t.write(data, offset, data.size - offset, AudioTrack.WRITE_BLOCKING)
                if (written <= 0) return false
                offset += written
            }
            true
        } catch (_: Throwable) {
            false
        }
    }

    fun release() {
        val t = track
        track = null
        if (t != null) {
            try {
                if (t.playState == AudioTrack.PLAYSTATE_PLAYING) {
                    t.pause()
                }
                t.flush()
                t.release()
            } catch (_: Throwable) {
                // Double release / released-from-another-thread races are harmless.
            }
        }
    }

    /** Forces the native track closed; used only when the playback thread did not exit. */
    fun abort() {
        closed = true
        release()
    }
}
