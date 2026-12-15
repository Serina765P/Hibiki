package io.github.serina765p.hibiki.audio

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import android.util.Log
import io.github.serina765p.hibiki.protocol.AudioFormat as PcmFormat
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.Protocol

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

    /** Frames handed to AudioTrack since the last flush; paired with the playback head. */
    private var framesWritten: Long = 0L

    private val bytesPerFrame: Int = Protocol.CHANNELS * mode.format.bytesPerSample

    /** Creates and validates the AudioTrack. Returns false when the platform refuses it. */
    fun open(volume: Float): Boolean {
        if (closed) return false
        val built = try {
            buildTrack()
        } catch (e: Throwable) {
            Log.w(TAG, "AudioTrack initialization failed for mode ${mode.jsonName}", e)
            null
        }
        if (built == null) return false
        track = built
        setVolume(volume)
        return true
    }

    private fun buildTrack(): AudioTrack {
        val encoding = when (mode.format) {
            PcmFormat.PCM16 -> AudioFormat.ENCODING_PCM_16BIT
            PcmFormat.FLOAT32 -> AudioFormat.ENCODING_PCM_FLOAT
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
            // Flush discards queued audio: resynchronize the latency estimate.
            framesWritten = t.playbackHeadPosition.toLong() and 0xFFFFFFFFL
        } catch (_: Throwable) {
            // A failed pause/flush is handled by the next write/play error path.
        }
    }

    private fun bufferFrames(t: AudioTrack): Long {
        return try {
            t.bufferSizeInFrames.toLong().coerceAtLeast(0L)
        } catch (_: Throwable) {
            0L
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

    /**
     * Estimated output latency: frames written but not yet played, converted to ms.
     *
     * `AudioTrack.getLatency()` is not exposed by the public android.jar stubs used for
     * compilation, so the queue depth between the write head and the playback head is
     * measured instead. Both calls are public API since API 3 and the result is capped at
     * the track's buffer size, which is what the platform latency can never exceed.
     */
    fun latencyMs(): Int {
        val t = track ?: return 0
        return try {
            if (t.playState != AudioTrack.PLAYSTATE_PLAYING) {
                0
            } else {
                val head = t.playbackHeadPosition.toLong() and 0xFFFFFFFFL
                val queued = (framesWritten - head).coerceIn(0L, bufferFrames(t))
                ((queued * 1000L) / Protocol.SAMPLE_RATE).toInt().coerceAtLeast(0)
            }
        } catch (_: Throwable) {
            0
        }
    }

    /**
     * Writes one wire payload to AudioTrack (blocking).
     *
     * PCM16 goes through `write(byte[])`; FLOAT32 must go through `write(float[])`
     * because AudioTrack rejects byte-array writes on ENCODING_PCM_FLOAT tracks with
     * ERROR_INVALID_OPERATION (the previous implementation hit exactly that and the
     * music-mode track was rebuilt every 500 ms without ever playing).
     */
    fun writePayload(wirePayload: ByteArray): Boolean {
        return when (mode.format) {
            PcmFormat.FLOAT32 -> writeFloats(PcmEndian.float32WireToNativeFloats(wirePayload))
            PcmFormat.PCM16 -> writeRaw(PcmEndian.swap16Copy(wirePayload))
        }
    }

    /** Writes one packet of silence for concealment / keep-alive padding. */
    fun writeSilence(payloadBytes: Int): Boolean {
        return if (mode.format == PcmFormat.FLOAT32) {
            writeFloats(FloatArray(payloadBytes / 4))
        } else {
            writeRaw(ByteArray(payloadBytes))
        }
    }

    private fun writeRaw(data: ByteArray): Boolean {
        val audioTrack = track ?: return false
        return try {
            var offset = 0
            while (offset < data.size) {
                val written = audioTrack.write(data, offset, data.size - offset, AudioTrack.WRITE_BLOCKING)
                if (written <= 0) {
                    Log.w(TAG, "AudioTrack.write(byte[]) returned $written at offset $offset of ${data.size} (mode ${mode.jsonName})")
                    return false
                }
                offset += written
            }
            framesWritten += (data.size / bytesPerFrame).toLong()
            true
        } catch (e: Throwable) {
            Log.w(TAG, "AudioTrack.write(byte[]) threw for mode ${mode.jsonName}", e)
            false
        }
    }

    /** Writes native-order float samples to an ENCODING_PCM_FLOAT track (blocking). */
    private fun writeFloats(data: FloatArray): Boolean {
        val audioTrack = track ?: return false
        return try {
            var offset = 0
            while (offset < data.size) {
                val written = audioTrack.write(data, offset, data.size - offset, AudioTrack.WRITE_BLOCKING)
                if (written <= 0) {
                    Log.w(TAG, "AudioTrack.write(float[]) returned $written at offset $offset of ${data.size} (mode ${mode.jsonName})")
                    return false
                }
                offset += written
            }
            framesWritten += (data.size / Protocol.CHANNELS).toLong()
            true
        } catch (e: Throwable) {
            Log.w(TAG, "AudioTrack.write(float[]) threw for mode ${mode.jsonName}", e)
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

    private companion object {
        const val TAG = "HibikiAudioOut"
    }
}
