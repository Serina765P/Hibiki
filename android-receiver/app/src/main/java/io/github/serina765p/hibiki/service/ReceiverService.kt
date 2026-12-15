package io.github.serina765p.hibiki.service

import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.IBinder
import android.util.Log
import androidx.core.app.NotificationManagerCompat
import androidx.core.app.ServiceCompat
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.util.Prefs
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors

/**
 * Foreground media-playback service (Android 8+; targetSdk 34).
 *
 * Responsibilities:
 *  - promote to foreground immediately in [onStartCommand] using
 *    `ServiceCompat.startForeground(..., FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK)`;
 *  - own a [ReceiverRuntime] for the listening lifetime;
 *  - serialize start/stop/mode-switch commands on a background executor so neither the
 *    main thread nor notification actions ever block on socket/thread teardown;
 *  - publish status snapshots to [ReceiverStatusStore] and keep the notification in sync;
 *  - handle START_STICKY restarts (null intent) by safely re-promoting and listening;
 *  - tolerate a denied POST_NOTIFICATIONS permission: the foreground service and audio
 *    keep working, notification updates are simply suppressed by the system.
 *
 * Actions: [ACTION_START] (also delivered via startForegroundService), [ACTION_STOP],
 * [ACTION_DISCONNECT], [ACTION_SET_MODE], [ACTION_SET_VOLUME].
 */
class ReceiverService : Service() {
    private val lifecycleExecutor: ExecutorService = Executors.newSingleThreadExecutor { runnable ->
        Thread(runnable, "hibiki-lifecycle").apply { isDaemon = true }
    }

    private val notificationLock = Any()
    private var lastNotificationKey: String? = null

    /**
     * Serializes runtime creation/teardown against [onDestroy] so a start that is binding
     * sockets while the service is destroyed can never leak a runtime.
     */
    private val lifecycleLock = Any()

    @Volatile
    private var runtime: ReceiverRuntime? = null

    @Volatile
    private var desiredListening: Boolean = false

    @Volatile
    private var isForeground: Boolean = false

    @Volatile
    private var destroyed: Boolean = false

    override fun onCreate() {
        super.onCreate()
        NotificationHelper.ensureChannel(this)
        publishStoppedStatus(errorMessage = null)
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (destroyed) return START_NOT_STICKY
        // A null intent means the system restarted a START_STICKY service: resume listening.
        val action = intent?.action ?: ACTION_START

        // Everything reachable via startForegroundService (START/STOP, including a sticky
        // restart) must promote to foreground immediately, well inside the 5 s window.
        if (action == ACTION_START || action == ACTION_STOP) {
            val starting = action == ACTION_START && runtime == null
            val promoted = promoteToForeground(currentForegroundStatus(), starting = starting)
            if (!promoted && action == ACTION_START) {
                desiredListening = false
                publishStoppedStatus(errorMessage = "无法启动前台服务：系统拒绝了本次启动。")
                runCatching { stopSelf() }
                return START_NOT_STICKY
            }
        } else if (!isForeground && runtime == null) {
            // Never start a background service for a command that has nothing to act on.
            runCatching { stopSelf() }
            return START_NOT_STICKY
        }

        when (action) {
            ACTION_START -> {
                desiredListening = true
                if (runtime == null) {
                    publishStartingStatus()
                }
                lifecycleExecutor.execute { handleStart() }
            }
            ACTION_STOP -> {
                desiredListening = false
                lifecycleExecutor.execute { handleStop() }
            }
            ACTION_DISCONNECT -> {
                lifecycleExecutor.execute {
                    runCatching { runtime?.disconnectSession() }
                }
            }
            ACTION_SET_MODE -> {
                val mode = intent?.getStringExtra(EXTRA_MODE)?.let { AudioMode.fromJson(it) }
                if (mode != null) {
                    lifecycleExecutor.execute {
                        runCatching { runtime?.requestModeSwitch(mode) }
                    }
                }
            }
            ACTION_SET_VOLUME -> {
                val raw = intent?.getFloatExtra(EXTRA_VOLUME, -1f) ?: -1f
                if (raw >= 0f) {
                    val volume = raw.coerceIn(0f, 1f)
                    Prefs.setVolume(this, volume)
                    runtime?.setVolume(volume)
                }
            }
            else -> Unit
        }
        return if (action == ACTION_STOP) START_NOT_STICKY else START_STICKY
    }

    override fun onDestroy() {
        val rt = synchronized(lifecycleLock) {
            destroyed = true
            desiredListening = false
            runtime.also { runtime = null }
        }
        if (rt != null) {
            // Never join socket/pipeline teardown on the main thread (protocol §7.1).
            Thread({ runCatching { rt.close("shutdown") } }, "hibiki-destroy-close").apply {
                isDaemon = true
            }.start()
        }
        // Graceful shutdown: a queued handleStop()/handleStart() must finish its own
        // cleanup instead of being interrupted half-way.
        runCatching { lifecycleExecutor.shutdown() }
        if (isForeground) {
            runCatching { ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE) }
            isForeground = false
        }
        runCatching { NotificationManagerCompat.from(this).cancel(NotificationHelper.NOTIFICATION_ID) }
        super.onDestroy()
    }

    // ------------------------------------------------------------------ lifecycle tasks

    private fun handleStart() {
        synchronized(lifecycleLock) {
            if (destroyed || !desiredListening) return
            if (runtime != null) return
            val newRuntime = try {
                ReceiverRuntime(
                    context = applicationContext,
                    onStatus = ::onRuntimeStatus,
                    onPersistSelectedMode = { mode -> Prefs.setSelectedMode(applicationContext, mode) },
                )
            } catch (t: Throwable) {
                desiredListening = false
                publishStoppedStatus(errorMessage = "启动监听失败：${t.message ?: t.javaClass.simpleName}")
                stopForegroundAndSelf()
                return
            }
            runtime = newRuntime
            try {
                newRuntime.start()
            } catch (t: Throwable) {
                runtime = null
                runCatching { newRuntime.close(null) }
                desiredListening = false
                publishStoppedStatus(errorMessage = "启动监听失败：${t.message ?: t.javaClass.simpleName}")
                stopForegroundAndSelf()
                return
            }
            if (destroyed) {
                // Defensive: onDestroy cannot interleave here (same lock), but a sticky
                // restart could have raced the flag; never leave a started runtime behind.
                runtime = null
                runCatching { newRuntime.close(null) }
            }
        }
    }

    private fun handleStop() {
        val rt = synchronized(lifecycleLock) { runtime.also { runtime = null } }
        if (rt != null) {
            runCatching { rt.close("userStopped") }
        }
        publishStoppedStatus(errorMessage = null)
        // A new START may have arrived while teardown was running; in that case keep the
        // service (and its foreground notification) alive for the queued handleStart().
        if (!desiredListening && !destroyed) {
            stopForegroundAndSelf()
        }
    }

    // ------------------------------------------------------------------ status + notifications

    private fun onRuntimeStatus(status: ReceiverStatus) {
        ReceiverStatusStore.publish(status)
        updateNotification(status)
    }

    private fun currentForegroundStatus(): ReceiverStatus {
        val snapshot = ReceiverStatusStore.snapshot()
        if (snapshot.state != ServiceState.STOPPED) return snapshot
        val mode = Prefs.getSelectedMode(this)
        return ReceiverStatus(
            state = ServiceState.STOPPED,
            mode = mode,
            selectedMode = mode,
            errorMessage = snapshot.errorMessage,
        )
    }

    private fun publishStoppedStatus(errorMessage: String?) {
        val mode = Prefs.getSelectedMode(this)
        ReceiverStatusStore.publish(
            ReceiverStatus(
                state = ServiceState.STOPPED,
                mode = mode,
                selectedMode = mode,
                errorMessage = errorMessage,
            ),
        )
    }

    private fun publishStartingStatus() {
        val mode = Prefs.getSelectedMode(this)
        ReceiverStatusStore.publish(
            ReceiverStatus(
                state = ServiceState.STOPPED,
                mode = mode,
                selectedMode = mode,
                errorMessage = null,
            ),
        )
    }

    private fun promoteToForeground(status: ReceiverStatus, starting: Boolean): Boolean {
        return try {
            val notification = NotificationHelper.build(this, status, starting)
            ServiceCompat.startForeground(
                this,
                NotificationHelper.NOTIFICATION_ID,
                notification,
                ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK,
            )
            isForeground = true
            synchronized(notificationLock) {
                lastNotificationKey = notificationKey(status, starting)
            }
            true
        } catch (t: Throwable) {
            Log.w(TAG, "startForeground failed", t)
            false
        }
    }

    private fun updateNotification(status: ReceiverStatus) {
        if (!isForeground) return
        val key = notificationKey(status, false)
        synchronized(notificationLock) {
            if (!isForeground || key == lastNotificationKey) return
            lastNotificationKey = key
            val notification = try {
                NotificationHelper.build(this, status, false)
            } catch (_: Throwable) {
                return
            }
            try {
                NotificationManagerCompat.from(this).notify(NotificationHelper.NOTIFICATION_ID, notification)
            } catch (_: Throwable) {
                // Android 13+ notification permission denied: the FGS keeps running without
                // a visible notification; never crash on a suppressed notify.
            }
        }
    }

    private fun notificationKey(status: ReceiverStatus, starting: Boolean): String {
        return buildString {
            append(if (starting) 'S' else 'R')
            append('|').append(status.state)
            append('|').append(status.mode)
            append('|').append(status.playing)
            append('|').append(status.pendingModeSwitch)
            append('|').append(status.pcName)
            append('|').append(status.pcIp)
            append('|').append(status.errorMessage)
        }
    }

    private fun stopForegroundAndSelf() {
        if (isForeground) {
            runCatching { ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE) }
            isForeground = false
        }
        runCatching { NotificationManagerCompat.from(this).cancel(NotificationHelper.NOTIFICATION_ID) }
        runCatching { stopSelf() }
    }

    companion object {
        private const val TAG = "HibikiService"

        const val ACTION_START = "io.github.serina765p.hibiki.action.START"
        const val ACTION_STOP = "io.github.serina765p.hibiki.action.STOP"
        const val ACTION_DISCONNECT = "io.github.serina765p.hibiki.action.DISCONNECT"
        const val ACTION_SET_MODE = "io.github.serina765p.hibiki.action.SET_MODE"
        const val ACTION_SET_VOLUME = "io.github.serina765p.hibiki.action.SET_VOLUME"

        const val EXTRA_MODE = "mode"
        const val EXTRA_VOLUME = "volume"
    }
}
