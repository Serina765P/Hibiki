package io.github.serina765p.hibiki.protocol

/**
 * Big-endian primitive helpers shared by the audio and NACK codecs, plus unsigned
 * 32-bit sequence arithmetic. Pure Kotlin (no Android imports) so JVM tests cover it.
 */
object ByteOps {
    fun readUInt16BE(data: ByteArray, offset: Int): Int {
        return ((data[offset].toInt() and 0xFF) shl 8) or
            (data[offset + 1].toInt() and 0xFF)
    }

    fun readUInt32BE(data: ByteArray, offset: Int): Long {
        return ((data[offset].toLong() and 0xFF) shl 24) or
            ((data[offset + 1].toLong() and 0xFF) shl 16) or
            ((data[offset + 2].toLong() and 0xFF) shl 8) or
            (data[offset + 3].toLong() and 0xFF)
    }

    fun readUInt64BE(data: ByteArray, offset: Int): Long {
        val high = readUInt32BE(data, offset)
        val low = readUInt32BE(data, offset + 4)
        return (high shl 32) or low
    }

    fun writeUInt16BE(data: ByteArray, offset: Int, value: Int) {
        data[offset] = ((value ushr 8) and 0xFF).toByte()
        data[offset + 1] = (value and 0xFF).toByte()
    }

    fun writeUInt32BE(data: ByteArray, offset: Int, value: Long) {
        data[offset] = ((value ushr 24) and 0xFF).toByte()
        data[offset + 1] = ((value ushr 16) and 0xFF).toByte()
        data[offset + 2] = ((value ushr 8) and 0xFF).toByte()
        data[offset + 3] = (value and 0xFF).toByte()
    }

    fun writeUInt64BE(data: ByteArray, offset: Int, value: Long) {
        data[offset] = ((value ushr 56) and 0xFF).toByte()
        data[offset + 1] = ((value ushr 48) and 0xFF).toByte()
        data[offset + 2] = ((value ushr 40) and 0xFF).toByte()
        data[offset + 3] = ((value ushr 32) and 0xFF).toByte()
        data[offset + 4] = ((value ushr 24) and 0xFF).toByte()
        data[offset + 5] = ((value ushr 16) and 0xFF).toByte()
        data[offset + 6] = ((value ushr 8) and 0xFF).toByte()
        data[offset + 7] = (value and 0xFF).toByte()
    }

    fun writeAscii(data: ByteArray, offset: Int, ascii: String) {
        for (i in ascii.indices) {
            data[offset + i] = ascii[i].code.toByte()
        }
    }

    fun matchesAscii(data: ByteArray, offset: Int, ascii: String): Boolean {
        if (offset < 0 || offset + ascii.length > data.size) return false
        for (i in ascii.indices) {
            if ((data[offset + i].toInt() and 0xFF) != ascii[i].code) return false
        }
        return true
    }
}

/**
 * Wrap-aware arithmetic for the protocol's unsigned 32-bit audio sequence numbers.
 * Sequences are represented as [Long] values in 0..0xFFFFFFFF.
 */
object SequenceMath {
    const val MASK: Long = 0xFFFFFFFFL

    fun isValid(sequence: Long): Boolean = sequence in 0L..MASK

    fun next(sequence: Long): Long = (sequence + 1L) and MASK

    /** Moves [sequence] by [delta] packets (negative allowed), wrapping modulo 2^32. */
    fun add(sequence: Long, delta: Int): Long = (sequence + delta.toLong()) and MASK

    /**
     * Signed distance `a - b` in packet units, in the range -2^31..2^31-1.
     * Positive means [a] is ahead of [b]; negative means [a] is behind [b].
     * Correct across the 0xFFFFFFFF -> 0 wrap for any window below 2^31 packets.
     */
    fun diff(a: Long, b: Long): Int = ((a - b) and MASK).toInt()

    fun isBefore(a: Long, b: Long): Boolean = diff(a, b) < 0

    fun isAfter(a: Long, b: Long): Boolean = diff(a, b) > 0

    fun comparator(): Comparator<Long> = Comparator { a, b ->
        val d = diff(a, b)
        if (d < 0) -1 else if (d > 0) 1 else 0
    }
}
