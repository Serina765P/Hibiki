package io.github.serina765p.hibiki.util

import android.content.Context
import android.os.Build
import android.provider.Settings
import io.github.serina765p.hibiki.protocol.Protocol

/** User-visible device name advertised in discovery and helloAck (1..80 chars). */
object DeviceIdentity {
    fun deviceName(context: Context): String {
        val globalName = runCatching {
            Settings.Global.getString(context.applicationContext.contentResolver, Settings.Global.DEVICE_NAME)
        }.getOrNull()
        val raw = globalName?.trim().orEmpty()
            .ifEmpty { Build.MODEL.orEmpty().trim() }
            .ifEmpty { "Android" }
        val sanitized = raw.replace(Regex("\\s+"), " ").trim()
        val limited = sanitized.take(Protocol.DEVICE_NAME_MAX_LENGTH).trim()
        return limited.ifEmpty { "Android" }
    }
}
