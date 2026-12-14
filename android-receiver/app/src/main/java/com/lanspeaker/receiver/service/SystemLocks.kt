package com.lanspeaker.receiver.service

import android.content.Context
import android.net.wifi.WifiManager
import android.os.Build
import android.os.PowerManager
import android.util.Log

/**
 * Owns the three Android keep-alive locks used by the receiver:
 *
 *  - [WifiManager.MulticastLock] while the service is listening (broadcast/multicast RX);
 *  - [PowerManager.WakeLock] (PARTIAL_WAKE_LOCK) and [WifiManager.WifiLock] while a
 *    playback session is active. API 29+ uses WIFI_MODE_FULL_LOW_LATENCY; older
 *    releases fall back to the deprecated WIFI_MODE_FULL_HIGH_PERF.
 *
 * Acquisition/release are idempotent and reference counting is disabled on every lock,
 * so repeated start/stop/disconnect cycles can never double-acquire or leak a lock.
 */
class SystemLocks(context: Context) {
    private val appContext = context.applicationContext
    private val powerManager = appContext.getSystemService(Context.POWER_SERVICE) as? PowerManager
    private val wifiManager = appContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager

    private val wakeLock: PowerManager.WakeLock? = powerManager
        ?.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, WAKE_LOCK_TAG)
        ?.apply { setReferenceCounted(false) }

    private val wifiLock: WifiManager.WifiLock? = createWifiLock()

    private val multicastLock: WifiManager.MulticastLock? = wifiManager
        ?.createMulticastLock(MULTICAST_LOCK_TAG)
        ?.apply { setReferenceCounted(false) }

    private var multicastHeld: Boolean = false
    private var sessionLocksHeld: Boolean = false

    private fun createWifiLock(): WifiManager.WifiLock? {
        val manager = wifiManager ?: return null
        return try {
            val lock = manager.createWifiLock(wifiLockMode(), WIFI_LOCK_TAG)
            lock.setReferenceCounted(false)
            lock
        } catch (t: Throwable) {
            Log.w(TAG, "Unable to create Wi-Fi lock", t)
            null
        }
    }

    @Suppress("DEPRECATION")
    private fun wifiLockMode(): Int {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            WifiManager.WIFI_MODE_FULL_LOW_LATENCY
        } else {
            WifiManager.WIFI_MODE_FULL_HIGH_PERF
        }
    }

    @Synchronized
    fun acquireMulticast() {
        if (multicastHeld) return
        val lock = multicastLock ?: return
        try {
            if (!lock.isHeld) lock.acquire()
            multicastHeld = true
        } catch (t: Throwable) {
            Log.w(TAG, "MulticastLock acquire failed", t)
        }
    }

    @Synchronized
    fun releaseMulticast() {
        if (!multicastHeld) return
        multicastHeld = false
        val lock = multicastLock ?: return
        try {
            if (lock.isHeld) lock.release()
        } catch (t: Throwable) {
            Log.w(TAG, "MulticastLock release failed", t)
        }
    }

    @Synchronized
    fun acquireSessionLocks() {
        if (sessionLocksHeld) return
        sessionLocksHeld = true
        try {
            wakeLock?.let { if (!it.isHeld) it.acquire() }
        } catch (t: Throwable) {
            Log.w(TAG, "WakeLock acquire failed", t)
        }
        try {
            wifiLock?.let { if (!it.isHeld) it.acquire() }
        } catch (t: Throwable) {
            Log.w(TAG, "WifiLock acquire failed", t)
        }
    }

    @Synchronized
    fun releaseSessionLocks() {
        if (!sessionLocksHeld) return
        sessionLocksHeld = false
        try {
            wakeLock?.let { if (it.isHeld) it.release() }
        } catch (t: Throwable) {
            Log.w(TAG, "WakeLock release failed", t)
        }
        try {
            wifiLock?.let { if (it.isHeld) it.release() }
        } catch (t: Throwable) {
            Log.w(TAG, "WifiLock release failed", t)
        }
    }

    @Synchronized
    fun releaseAll() {
        releaseSessionLocks()
        releaseMulticast()
    }

    private companion object {
        const val TAG = "LanSpeakerLocks"
        const val WAKE_LOCK_TAG = "LanSpeaker:Playback"
        const val WIFI_LOCK_TAG = "LanSpeaker:WifiLock"
        const val MULTICAST_LOCK_TAG = "LanSpeaker:Multicast"
    }
}
