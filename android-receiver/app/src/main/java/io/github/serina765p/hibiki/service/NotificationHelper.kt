package io.github.serina765p.hibiki.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import androidx.core.app.NotificationCompat
import io.github.serina765p.hibiki.R
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.ui.MainActivity

/**
 * Builds the persistent media-playback foreground notification and its channel.
 *
 * Content: connection state + current mode (+ error / switching / playing hint).
 * Actions: "断开连接" (ends the session, keeps listening) and "停止监听" (full stop).
 * Both are explicit service intents wrapped in immutable PendingIntents.
 */
object NotificationHelper {
    const val CHANNEL_ID = "hibiki_playback"
    const val NOTIFICATION_ID = 1001

    private const val REQUEST_CONTENT = 1
    private const val REQUEST_DISCONNECT = 2
    private const val REQUEST_STOP = 3
    private const val SUBTEXT_ERROR_MAX = 60

    fun ensureChannel(context: Context) {
        runCatching {
            val manager = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager
                ?: return
            val channel = NotificationChannel(
                CHANNEL_ID,
                context.getString(R.string.notification_channel_name),
                NotificationManager.IMPORTANCE_LOW,
            ).apply {
                description = context.getString(R.string.notification_channel_description)
                setShowBadge(false)
                setSound(null, null)
                enableVibration(false)
                lockscreenVisibility = Notification.VISIBILITY_PUBLIC
            }
            manager.createNotificationChannel(channel)
        }
    }

    fun modeLabel(context: Context, mode: AudioMode): String {
        return when (mode) {
            AudioMode.LOW -> context.getString(R.string.mode_low)
            AudioMode.BALANCED -> context.getString(R.string.mode_balanced)
            AudioMode.MUSIC -> context.getString(R.string.mode_music)
        }
    }

    fun build(context: Context, status: ReceiverStatus, starting: Boolean): Notification {
        val modeLabel = modeLabel(context, status.mode)
        var contentText = ""
        var subText = ""
        if (starting) {
            contentText = context.getString(R.string.notification_starting)
            subText = context.getString(R.string.notification_mode, modeLabel)
        } else {
            when (status.state) {
                ServiceState.STOPPED -> {
                    contentText = context.getString(R.string.notification_stopped)
                    subText = context.getString(R.string.notification_mode, modeLabel)
                }
                ServiceState.LISTENING -> {
                    contentText = context.getString(R.string.notification_listening)
                    subText = context.getString(R.string.notification_mode, modeLabel)
                }
                ServiceState.STREAMING -> {
                    val peer = status.pcName?.takeIf { it.isNotBlank() }
                        ?: status.pcIp?.takeIf { it.isNotBlank() }
                        ?: context.getString(R.string.peer_unknown_short)
                    contentText = context.getString(R.string.notification_streaming_peer, peer)
                    subText = when {
                        status.errorMessage != null ->
                            status.errorMessage.take(SUBTEXT_ERROR_MAX)
                        status.pendingModeSwitch ->
                            context.getString(R.string.notification_switching)
                        status.playing ->
                            context.getString(R.string.notification_playing_mode, modeLabel)
                        else ->
                            context.getString(R.string.notification_prebuffering_mode, modeLabel)
                    }
                }
            }
        }

        val flags = PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        val contentIntent = PendingIntent.getActivity(
            context,
            REQUEST_CONTENT,
            Intent(context, MainActivity::class.java).apply {
                this.flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            },
            flags,
        )
        val disconnectIntent = PendingIntent.getService(
            context,
            REQUEST_DISCONNECT,
            Intent(context, ReceiverService::class.java).setAction(ReceiverService.ACTION_DISCONNECT),
            flags,
        )
        val stopIntent = PendingIntent.getService(
            context,
            REQUEST_STOP,
            Intent(context, ReceiverService::class.java).setAction(ReceiverService.ACTION_STOP),
            flags,
        )

        return NotificationCompat.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_hibiki)
            .setContentTitle(context.getString(R.string.notification_title))
            .setContentText(contentText)
            .setSubText(subText)
            .setContentIntent(contentIntent)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setShowWhen(false)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
            .setVisibility(NotificationCompat.VISIBILITY_PUBLIC)
            .addAction(0, context.getString(R.string.notification_action_disconnect), disconnectIntent)
            .addAction(0, context.getString(R.string.notification_action_stop), stopIntent)
            .build()
    }
}
