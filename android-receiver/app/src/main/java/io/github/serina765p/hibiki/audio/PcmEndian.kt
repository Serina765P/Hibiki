package io.github.serina765p.hibiki.audio

import io.github.serina765p.hibiki.protocol.AudioFormat
import io.github.serina765p.hibiki.protocol.AudioMode
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Converts Hibiki wire payloads (big-endian PCM16 / IEEE-754 binary32) into the
 * little-endian layout expected by Android's AudioTrack, and produces silent payloads
 * for concealment/rebuffer padding.
 *
 * Android runs on little-endian ABIs only, so a per-sample byte reversal is the
 * complete conversion. Pure Kotlin, unit-tested with the golden payloads.
 */
object PcmEndian {
    /** Reverses every complete 2-byte sample in `data[offset, offset + length)`. */
    fun swap16InPlace(data: ByteArray, offset: Int = 0, length: Int = data.size - offset) {
        require(offset >= 0 && length >= 0 && offset + length <= data.size) {
            "Invalid range offset=$offset length=$length size=${data.size}"
        }
        var i = offset
        val end = offset + length
        while (i + 1 < end) {
            val a = data[i]
            data[i] = data[i + 1]
            data[i + 1] = a
            i += 2
        }
    }

    /** Reverses every complete 4-byte sample in `data[offset, offset + length)`. */
    fun swap32InPlace(data: ByteArray, offset: Int = 0, length: Int = data.size - offset) {
        require(offset >= 0 && length >= 0 && offset + length <= data.size) {
            "Invalid range offset=$offset length=$length size=${data.size}"
        }
        var i = offset
        val end = offset + length
        while (i + 3 < end) {
            val b0 = data[i]
            val b1 = data[i + 1]
            data[i] = data[i + 3]
            data[i + 1] = data[i + 2]
            data[i + 2] = b1
            data[i + 3] = b0
            i += 4
        }
    }

    fun swap16Copy(source: ByteArray): ByteArray {
        val copy = source.copyOf()
        swap16InPlace(copy)
        return copy
    }

    fun swap32Copy(source: ByteArray): ByteArray {
        val copy = source.copyOf()
        swap32InPlace(copy)
        return copy
    }

    /**
     * Returns a new array holding the payload in native little-endian sample order,
     * ready to hand to AudioTrack. The input wire payload is never mutated.
     */
    fun toLittleEndianPayload(wirePayload: ByteArray, mode: AudioMode): ByteArray {
        return when (mode.format) {
            AudioFormat.PCM16 -> swap16Copy(wirePayload)
            AudioFormat.FLOAT32 -> swap32Copy(wirePayload)
        }
    }

    /**
     * Converts a big-endian FLOAT32 wire payload into native-order floats.
     *
     * `AudioTrack.write(byte[], ...)` unconditionally returns ERROR_INVALID_OPERATION for
     * ENCODING_PCM_FLOAT tracks (AOSP AudioTrack.java checks the format), so float mode
     * must be written through `AudioTrack.write(float[], ...)`. This is the wire -> native
     * conversion for that path.
     */
    fun float32WireToNativeFloats(wirePayload: ByteArray): FloatArray {
        require(wirePayload.size % 4 == 0) {
            "FLOAT32 payload must be a multiple of 4 bytes, got ${wirePayload.size}"
        }
        val swapped = swap32Copy(wirePayload)
        val out = FloatArray(swapped.size / 4)
        ByteBuffer.wrap(swapped).order(ByteOrder.LITTLE_ENDIAN).asFloatBuffer().get(out)
        return out
    }

    /** All-zero payload of exactly one packet for the mode (silence / conceal output). */
    fun silencePayload(mode: AudioMode): ByteArray = ByteArray(mode.payloadBytes)
}
