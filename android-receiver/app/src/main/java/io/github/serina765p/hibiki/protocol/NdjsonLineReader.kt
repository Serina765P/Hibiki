package io.github.serina765p.hibiki.protocol

import java.io.ByteArrayOutputStream
import java.io.InputStream

/**
 * Bounded NDJSON line reader for the TCP control channel.
 *
 * Reads UTF-8 lines terminated by `\n` (a preceding `\r` is stripped), accepting an
 * unterminated final line at EOF. Lines longer than [maxLineBytes] are reported as
 * [LineResult.TooLong] without buffering unbounded data, so a hostile peer cannot make
 * the receiver allocate arbitrarily large strings.
 */
class NdjsonLineReader(
    private val input: InputStream,
    private val maxLineBytes: Int = Protocol.CONTROL_MAX_LINE_BYTES,
) {
    sealed interface LineResult {
        data class Line(val text: String) : LineResult

        object Eof : LineResult

        object TooLong : LineResult
    }

    fun nextLine(): LineResult {
        val buffer = ByteArrayOutputStream(128)
        var sawAny = false
        while (true) {
            val next = input.read()
            if (next < 0) {
                return if (!sawAny) {
                    LineResult.Eof
                } else {
                    LineResult.Line(decode(buffer.toByteArray()))
                }
            }
            sawAny = true
            if (next == '\n'.code) {
                return LineResult.Line(decode(buffer.toByteArray()))
            }
            if (buffer.size() >= maxLineBytes) {
                return LineResult.TooLong
            }
            buffer.write(next)
        }
    }

    private fun decode(raw: ByteArray): String {
        var length = raw.size
        if (length > 0 && raw[length - 1] == '\r'.code.toByte()) {
            length -= 1
        }
        return String(raw, 0, length, Charsets.UTF_8)
    }
}
