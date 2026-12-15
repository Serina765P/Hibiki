package io.github.serina765p.hibiki.util

import android.content.Context
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.Protocol
import java.util.UUID

/** Small persistent store for mode selection, local volume and the stable device id. */
object Prefs {
    private const val PREFS_NAME = "hibiki_prefs"
    private const val KEY_SELECTED_MODE = "selected_mode"
    private const val KEY_VOLUME = "volume"
    private const val KEY_DEVICE_ID = "device_id"
    private const val KEY_NOTIFICATION_PERMISSION_ASKED = "notification_permission_asked"
    private const val KEY_AUTO_MUSIC_ON_SCREEN_OFF = "auto_music_on_screen_off"

    private fun prefs(context: Context) =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    fun getSelectedMode(context: Context): AudioMode {
        val raw = prefs(context).getString(KEY_SELECTED_MODE, null)
        return AudioMode.fromJson(raw) ?: AudioMode.BALANCED
    }

    fun setSelectedMode(context: Context, mode: AudioMode) {
        prefs(context).edit().putString(KEY_SELECTED_MODE, mode.jsonName).apply()
    }

    fun getVolume(context: Context): Float {
        return prefs(context).getFloat(KEY_VOLUME, 1.0f).coerceIn(0.0f, 1.0f)
    }

    fun setVolume(context: Context, volume: Float) {
        prefs(context).edit().putFloat(KEY_VOLUME, volume.coerceIn(0.0f, 1.0f)).apply()
    }

    /** True once the Android 13+ notification permission prompt has been shown at least once. */
    fun wasNotificationPermissionRequested(context: Context): Boolean {
        return prefs(context).getBoolean(KEY_NOTIFICATION_PERMISSION_ASKED, false)
    }

    fun setNotificationPermissionRequested(context: Context) {
        prefs(context).edit().putBoolean(KEY_NOTIFICATION_PERMISSION_ASKED, true).apply()
    }

    /**
     * While the screen is off Android drops the Wi-Fi low-latency lock (see
     * ScreenModeCoordinator), so the receiver switches to the large-buffer Music mode for
     * the locked period. Enabled by default; the user can turn it off in the main screen.
     */
    fun getAutoMusicOnScreenOff(context: Context): Boolean {
        return prefs(context).getBoolean(KEY_AUTO_MUSIC_ON_SCREEN_OFF, true)
    }

    fun setAutoMusicOnScreenOff(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean(KEY_AUTO_MUSIC_ON_SCREEN_OFF, enabled).apply()
    }

    /**
     * Returns the stable `android-` + 16 hex discovery id, generating and persisting it
     * on first use. Both the service and the discovery responder use this value.
     */
    @Synchronized
    fun getOrCreateDeviceId(context: Context): String {
        val p = prefs(context)
        val existing = p.getString(KEY_DEVICE_ID, null)
        if (existing != null &&
            existing.length in Protocol.DEVICE_ID_MIN_LENGTH..Protocol.DEVICE_ID_MAX_LENGTH &&
            Protocol.DEVICE_ID_REGEX.matches(existing)
        ) {
            return existing
        }
        val generated = "android-" + UUID.randomUUID().toString().replace("-", "").take(16)
        p.edit().putString(KEY_DEVICE_ID, generated).apply()
        return generated
    }
}
