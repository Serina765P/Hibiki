package io.github.serina765p.hibiki.protocol

import org.json.JSONArray
import org.json.JSONObject

/** Raised when a JSON field is missing, has the wrong JSON type, or is out of range. */
class JsonValidationException(message: String) : Exception(message)

/**
 * Minimal deterministic JSON string emitter.
 *
 * Discovery and control messages are compact single-line JSON. Using an explicit
 * writer (rather than JSONObject.toString()) keeps field order stable, omits
 * insignificant whitespace and works identically on Android's built-in org.json and
 * the real org.json jar used by JVM unit tests.
 */
object JsonText {
    fun escape(value: String): String {
        val sb = StringBuilder(value.length + 16)
        for (ch in value) {
            when (ch) {
                '"' -> sb.append("\\\"")
                '\\' -> sb.append("\\\\")
                '\b' -> sb.append("\\b")
                '\u000C' -> sb.append("\\f")
                '\n' -> sb.append("\\n")
                '\r' -> sb.append("\\r")
                '\t' -> sb.append("\\t")
                else -> {
                    if (ch.code < 0x20) {
                        sb.append("\\u").append(ch.code.toString(16).padStart(4, '0'))
                    } else {
                        sb.append(ch)
                    }
                }
            }
        }
        return sb.toString()
    }

    fun quote(value: String): String = "\"" + escape(value) + "\""

    /** JSON number representation for a finite, non-negative double. */
    fun formatNumber(value: Double): String {
        require(!value.isNaN() && !value.isInfinite()) { "JSON cannot represent $value" }
        if (value == 0.0) return "0.0"
        return value.toString()
    }
}

/** Small builder that emits compact JSON objects with fields in insertion order. */
class JsonObjectBuilder {
    private val sb = StringBuilder(160)
    private var first = true

    init {
        sb.append('{')
    }

    private fun key(name: String) {
        if (!first) sb.append(',')
        first = false
        sb.append(JsonText.quote(name)).append(':')
    }

    fun string(name: String, value: String): JsonObjectBuilder {
        key(name)
        sb.append(JsonText.quote(value))
        return this
    }

    fun int(name: String, value: Int): JsonObjectBuilder = long(name, value.toLong())

    fun long(name: String, value: Long): JsonObjectBuilder {
        key(name)
        sb.append(value.toString())
        return this
    }

    fun bool(name: String, value: Boolean): JsonObjectBuilder {
        key(name)
        sb.append(if (value) "true" else "false")
        return this
    }

    fun double(name: String, value: Double): JsonObjectBuilder {
        key(name)
        sb.append(JsonText.formatNumber(value))
        return this
    }

    fun stringArray(name: String, values: List<String>): JsonObjectBuilder {
        key(name)
        sb.append('[')
        for ((index, value) in values.withIndex()) {
            if (index > 0) sb.append(',')
            sb.append(JsonText.quote(value))
        }
        sb.append(']')
        return this
    }

    fun build(): String = sb.toString() + "}"
}

/**
 * Strict field accessors for inbound JSON.
 *
 * Contract:
 *  - required fields must be present and non-null;
 *  - integers must be JSON numbers that arrived as integer values (no strings, booleans or fractions);
 *  - booleans must be JSON booleans (no "true"/1 coercion);
 *  - unknown fields are ignored by callers (never inspected here).
 */
object JsonFields {
    private fun requirePresent(obj: JSONObject, key: String): Any {
        if (!obj.has(key)) throw JsonValidationException("Missing required field '$key'.")
        val value = obj.opt(key)
        if (value == null || value == JSONObject.NULL) {
            throw JsonValidationException("Field '$key' must not be null.")
        }
        return value
    }

    fun requireString(
        obj: JSONObject,
        key: String,
        minLength: Int = 1,
        maxLength: Int = Int.MAX_VALUE,
    ): String {
        val value = requirePresent(obj, key)
        if (value !is String) throw JsonValidationException("Field '$key' must be a string.")
        if (value.length < minLength || value.length > maxLength) {
            throw JsonValidationException("Field '$key' length must be $minLength..$maxLength.")
        }
        return value
    }

    fun optionalString(
        obj: JSONObject,
        key: String,
        minLength: Int = 1,
        maxLength: Int = Int.MAX_VALUE,
    ): String? {
        if (!obj.has(key)) return null
        val value = obj.opt(key)
        if (value == null || value == JSONObject.NULL) {
            throw JsonValidationException("Field '$key' must not be null.")
        }
        if (value !is String) throw JsonValidationException("Field '$key' must be a string.")
        if (value.length < minLength || value.length > maxLength) {
            throw JsonValidationException("Field '$key' length must be $minLength..$maxLength.")
        }
        return value
    }

    fun requireBoolean(obj: JSONObject, key: String): Boolean {
        val value = requirePresent(obj, key)
        if (value !is Boolean) throw JsonValidationException("Field '$key' must be a boolean.")
        return value
    }

    /** Reads a JSON integer (Int/Long) without accepting strings, booleans or fractional numbers. */
    fun requireLong(obj: JSONObject, key: String, min: Long, max: Long): Long {
        val value = requirePresent(obj, key)
        val result = when (value) {
            is Int -> value.toLong()
            is Long -> value
            else -> throw JsonValidationException("Field '$key' must be an integer.")
        }
        if (result < min || result > max) {
            throw JsonValidationException("Field '$key' out of range: $result")
        }
        return result
    }

    fun requireInt(obj: JSONObject, key: String, min: Int, max: Int): Int {
        return requireLong(obj, key, min.toLong(), max.toLong()).toInt()
    }

    /** Reads a JSON number (integer or floating point) and enforces a minimum. */
    fun requireDouble(obj: JSONObject, key: String, min: Double = 0.0): Double {
        val value = requirePresent(obj, key)
        // JSON-java (org.json) parses fractional literals as java.math.BigDecimal on the
        // JVM, while the Android platform parser yields Double. Accept any Number so the
        // golden `stats` vectors parse identically in both runtimes; integers stay strict
        // in requireLong, so "1.0" is still rejected where an integer is required.
        if (value !is Number) throw JsonValidationException("Field '$key' must be a number.")
        val result = value.toDouble()
        if (result.isNaN() || result.isInfinite()) {
            throw JsonValidationException("Field '$key' must be finite.")
        }
        if (result < min) throw JsonValidationException("Field '$key' must be >= $min.")
        return result
    }

    fun requireStringArray(obj: JSONObject, key: String): List<String> {
        val value = requirePresent(obj, key)
        if (value !is JSONArray) throw JsonValidationException("Field '$key' must be an array.")
        val out = ArrayList<String>(value.length())
        for (index in 0 until value.length()) {
            val item = value.opt(index)
            if (item !is String) throw JsonValidationException("Field '$key[$index]' must be a string.")
            out.add(item)
        }
        return out
    }
}
