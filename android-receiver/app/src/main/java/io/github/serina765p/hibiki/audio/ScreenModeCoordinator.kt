package io.github.serina765p.hibiki.audio

import io.github.serina765p.hibiki.protocol.AudioMode

/**
 * Decides whether the receiver should temporarily switch to the large-buffer Music mode
 * while the screen is off.
 *
 * Android only honours `WIFI_MODE_FULL_LOW_LATENCY` while the screen is on and the app is
 * in the foreground (`WifiLockManager.canActivateLowLatencyLock` requires `mScreenOn`;
 * `WIFI_MODE_FULL_HIGH_PERF` is mapped onto the same low-latency lock since Android 14).
 * With the phone locked, Wi-Fi power-save therefore produces periodic 100-250 ms stalls.
 * Low (target 20 ms) and Balanced (target 60-80 ms, max 120 ms) cannot absorb those, but
 * Music (target 320 ms) can - measured on ColorOS 17: 0 underruns in 60 s locked in Music
 * mode versus ~8 underruns/77 s in Balanced mode.
 *
 * This is a pure state machine (no Android imports) that the runtime drives from the
 * screen-on/off broadcasts and from mode-switch results. Tests live in
 * ScreenModeCoordinatorTest.
 */
class ScreenModeCoordinator {
    private var originalMode: AudioMode? = null
    private var active: Boolean = false

    /** True while the temporary Music mode was requested by this coordinator. */
    val isActive: Boolean get() = active

    /** The user's mode before the automatic switch, or null when not active. */
    val original: AudioMode? get() = originalMode

    /**
     * Screen turned off: returns the mode to request, or null when nothing should change
     * (feature disabled, switch already in flight, already Music, or already auto-switched).
     */
    fun onScreenOff(currentMode: AudioMode, switchPending: Boolean, enabled: Boolean): AudioMode? {
        if (!enabled || switchPending || active || currentMode == AudioMode.MUSIC) return null
        originalMode = currentMode
        active = true
        return AudioMode.MUSIC
    }

    /**
     * Screen turned on: returns the mode to restore, or null when no restore is due.
     * When a switch is still in flight the caller retries later; the state stays active.
     */
    fun onScreenOn(currentMode: AudioMode, switchPending: Boolean): AudioMode? {
        if (!active || switchPending) return null
        val original = originalMode
        active = false
        originalMode = null
        // If the mode was changed by the user or the PC while locked, do not override it.
        if (original == null || currentMode != AudioMode.MUSIC) return null
        return original
    }

    /** The caller could not start the automatic switch; forget about it. */
    fun cancelPending() {
        active = false
        originalMode = null
    }

    /**
     * Session ended: forget the automatic switch and return the mode the user had selected
     * before it, so the UI's "selected mode for the next session" is not left on Music.
     */
    fun onSessionEnded(): AudioMode? {
        val original = if (active) originalMode else null
        active = false
        originalMode = null
        return original
    }
}
