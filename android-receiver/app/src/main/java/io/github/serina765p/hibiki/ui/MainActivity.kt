package io.github.serina765p.hibiki.ui

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.provider.Settings
import android.view.View
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import io.github.serina765p.hibiki.R
import io.github.serina765p.hibiki.databinding.ActivityMainBinding
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.Protocol
import io.github.serina765p.hibiki.service.NotificationHelper
import io.github.serina765p.hibiki.service.ReceiverService
import io.github.serina765p.hibiki.service.ReceiverStatus
import io.github.serina765p.hibiki.service.ReceiverStatusStore
import io.github.serina765p.hibiki.service.ServiceState
import io.github.serina765p.hibiki.util.NetworkUtils
import io.github.serina765p.hibiki.util.Prefs
import java.util.Locale
import kotlin.math.roundToInt

/**
 * Single-screen Material 3 control panel.
 *
 * The activity never binds to the service; it polls the thread-safe
 * [ReceiverStatusStore] snapshot on the main thread every 200 ms and sends explicit
 * command intents. All persistent state (selected mode, local volume, listening state)
 * lives in the service/SharedPreferences, so rotation and backgrounding are safe.
 */
class MainActivity : AppCompatActivity() {
    private lateinit var binding: ActivityMainBinding

    private val handler = Handler(Looper.getMainLooper())
    private var polling = false
    private var updatingUi = false
    private var localIp: String? = null
    private var ipTicks = 0

    // Optimistic UI flags covering the short gap between a command and the service's
    // next status publication.
    private var pendingStart = false
    private var pendingStartAt = 0L
    private var pendingStop = false
    private var pendingStopAt = 0L
    private var permissionRequested = false
    private var startAfterPermission = false

    // Optimistic mode selection for an Android-initiated hot switch, so the selector does
    // not flicker back while the service applies the target and publishes a new snapshot.
    private var optimisticMode: AudioMode? = null
    private var optimisticModeAt = 0L
    private var sawPendingModeSwitch = false

    private val notificationPermissionLauncher =
        registerForActivityResult(ActivityResultContracts.RequestPermission()) { _ ->
            // Start regardless of the grant result: Android 13+ allows a media-playback
            // foreground service without POST_NOTIFICATIONS; only the drawer notification
            // is suppressed. The deny case is surfaced through the permission note.
            render()
            if (startAfterPermission || pendingStart) {
                startAfterPermission = false
                beginStart()
            }
        }

    private val pollRunnable = object : Runnable {
        override fun run() {
            if (!polling) return
            render()
            handler.postDelayed(this, POLL_INTERVAL_MS)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)

        if (savedInstanceState != null) {
            pendingStart = savedInstanceState.getBoolean(KEY_PENDING_START, false)
            pendingStop = savedInstanceState.getBoolean(KEY_PENDING_STOP, false)
            pendingStartAt = savedInstanceState.getLong(KEY_PENDING_START_AT, 0L)
            pendingStopAt = savedInstanceState.getLong(KEY_PENDING_STOP_AT, 0L)
            startAfterPermission = savedInstanceState.getBoolean(KEY_START_AFTER_PERMISSION, false)
            permissionRequested = savedInstanceState.getBoolean(KEY_PERMISSION_REQUESTED, false)
        }

        val initialVolumePercent = (Prefs.getVolume(this) * 100f).roundToInt().coerceIn(0, 100)
        binding.sliderVolume.value = initialVolumePercent.toFloat()
        updateVolumeLabel(initialVolumePercent)
        binding.switchAutoMusicOnScreenOff.isChecked = Prefs.getAutoMusicOnScreenOff(this)

        setupListeners()
        render()
    }

    override fun onStart() {
        super.onStart()
        polling = true
        ipTicks = 0
        handler.removeCallbacks(pollRunnable)
        handler.post(pollRunnable)
    }

    override fun onStop() {
        polling = false
        handler.removeCallbacks(pollRunnable)
        super.onStop()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putBoolean(KEY_PENDING_START, pendingStart)
        outState.putBoolean(KEY_PENDING_STOP, pendingStop)
        outState.putLong(KEY_PENDING_START_AT, pendingStartAt)
        outState.putLong(KEY_PENDING_STOP_AT, pendingStopAt)
        outState.putBoolean(KEY_START_AFTER_PERMISSION, startAfterPermission)
        outState.putBoolean(KEY_PERMISSION_REQUESTED, permissionRequested)
    }

    override fun onDestroy() {
        handler.removeCallbacksAndMessages(null)
        super.onDestroy()
    }

    // ------------------------------------------------------------------ listeners

    private fun setupListeners() {
        binding.switchListening.setOnCheckedChangeListener { _, isChecked ->
            if (updatingUi) return@setOnCheckedChangeListener
            if (isChecked) {
                handleStartRequested()
            } else {
                handleStopRequested()
            }
        }

        binding.groupMode.addOnButtonCheckedListener { _, checkedId, isChecked ->
            if (!isChecked || updatingUi) return@addOnButtonCheckedListener
            onModeButtonSelected(checkedId)
        }

        binding.sliderVolume.addOnChangeListener { _, value, fromUser ->
            if (!fromUser) return@addOnChangeListener
            val percent = value.roundToInt().coerceIn(0, 100)
            updateVolumeLabel(percent)
            val normalized = percent / 100f
            Prefs.setVolume(this, normalized)
            if (ReceiverStatusStore.snapshot().isActive) {
                sendServiceCommand(ReceiverService.ACTION_SET_VOLUME) { intent ->
                    intent.putExtra(ReceiverService.EXTRA_VOLUME, normalized)
                }
            }
        }

        binding.buttonDisconnect.setOnClickListener {
            sendServiceCommand(ReceiverService.ACTION_DISCONNECT)
        }

        binding.buttonNotificationSettings.setOnClickListener {
            openNotificationSettings()
        }

        binding.switchAutoMusicOnScreenOff.setOnCheckedChangeListener { _, isChecked ->
            // The runtime reads the preference for every SCREEN_ON/SCREEN_OFF broadcast, so
            // no service command is needed here.
            Prefs.setAutoMusicOnScreenOff(this, isChecked)
        }
    }

    private fun handleStartRequested() {
        if (pendingStart) return
        if (needsNotificationPermission() && !permissionRequested) {
            permissionRequested = true
            Prefs.setNotificationPermissionRequested(this)
            startAfterPermission = true
            pendingStart = true
            pendingStartAt = SystemClock.elapsedRealtime()
            pendingStop = false
            publishStartingStatusLocally()
            render()
            try {
                notificationPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
            } catch (_: Throwable) {
                beginStart()
            }
            return
        }
        beginStart()
    }

    private fun handleStopRequested() {
        pendingStop = true
        pendingStopAt = SystemClock.elapsedRealtime()
        pendingStart = false
        startAfterPermission = false
        optimisticMode = null
        sawPendingModeSwitch = false
        render()
        sendServiceCommand(ReceiverService.ACTION_STOP)
    }

    private fun beginStart() {
        val selected = Prefs.getSelectedMode(this)
        pendingStart = true
        pendingStartAt = SystemClock.elapsedRealtime()
        pendingStop = false
        startAfterPermission = false
        optimisticMode = null
        sawPendingModeSwitch = false
        ReceiverStatusStore.publish(
            ReceiverStatus(
                state = ServiceState.STOPPED,
                mode = selected,
                selectedMode = selected,
                errorMessage = null,
            ),
        )
        render()
        sendServiceCommand(ReceiverService.ACTION_START)
    }

    private fun onModeButtonSelected(checkedId: Int) {
        val mode = when (checkedId) {
            R.id.button_mode_low -> AudioMode.LOW
            R.id.button_mode_balanced -> AudioMode.BALANCED
            R.id.button_mode_music -> AudioMode.MUSIC
            else -> return
        }
        val status = ReceiverStatusStore.snapshot()
        if (!status.isActive || pendingStart || pendingStop) {
            // Service is not running: remember the choice for the next session.
            Prefs.setSelectedMode(this, mode)
            render()
            return
        }
        if (status.pendingModeSwitch) {
            render()
            return
        }
        optimisticMode = mode
        optimisticModeAt = SystemClock.elapsedRealtime()
        sawPendingModeSwitch = false
        sendServiceCommand(ReceiverService.ACTION_SET_MODE) { intent ->
            intent.putExtra(ReceiverService.EXTRA_MODE, mode.jsonName)
        }
        render()
    }

    private fun sendServiceCommand(action: String, configure: (Intent) -> Unit = {}) {
        val intent = Intent(this, ReceiverService::class.java).setAction(action).also(configure)
        try {
            if (action == ReceiverService.ACTION_START || action == ReceiverService.ACTION_STOP) {
                ContextCompat.startForegroundService(this, intent)
            } else {
                startService(intent)
            }
        } catch (t: Throwable) {
            if (action == ReceiverService.ACTION_START) {
                pendingStart = false
                startAfterPermission = false
                val mode = Prefs.getSelectedMode(this)
                ReceiverStatusStore.publish(
                    ReceiverStatus(
                        state = ServiceState.STOPPED,
                        mode = mode,
                        selectedMode = mode,
                        errorMessage = "无法启动前台服务：${t.message ?: t.javaClass.simpleName}",
                    ),
                )
                render()
            }
        }
    }

    private fun openNotificationSettings() {
        val intent = Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).apply {
            putExtra(Settings.EXTRA_APP_PACKAGE, packageName)
        }
        runCatching { startActivity(intent) }
    }

    private fun publishStartingStatusLocally() {
        val selected = Prefs.getSelectedMode(this)
        ReceiverStatusStore.publish(
            ReceiverStatus(
                state = ServiceState.STOPPED,
                mode = selected,
                selectedMode = selected,
                errorMessage = null,
            ),
        )
    }

    // ------------------------------------------------------------------ rendering

    private fun render() {
        val status = ReceiverStatusStore.snapshot()
        val now = SystemClock.elapsedRealtime()

        if (pendingStart) {
            if (status.state != ServiceState.STOPPED) {
                pendingStart = false
            } else if (status.errorMessage != null || now - pendingStartAt > PENDING_TIMEOUT_MS) {
                pendingStart = false
            }
        }
        if (pendingStop) {
            if (status.state == ServiceState.STOPPED || now - pendingStopAt > PENDING_TIMEOUT_MS) {
                pendingStop = false
            }
        }

        val starting = pendingStart && status.state == ServiceState.STOPPED
        val stopping = pendingStop && status.state != ServiceState.STOPPED
        val selectedMode = if (status.state == ServiceState.STOPPED) {
            Prefs.getSelectedMode(this)
        } else {
            status.mode
        }

        // Start/stop switch mirrors the service, including optimistic pending states.
        val switchChecked = (status.state != ServiceState.STOPPED || pendingStart) && !pendingStop
        if (binding.switchListening.isChecked != switchChecked) {
            updatingUi = true
            binding.switchListening.isChecked = switchChecked
            updatingUi = false
        }

        // Mode selector mirrors the effective/selected mode, or the requested target while
        // a hot switch is pending. An optimistic target bridges the short gap before the
        // service publishes the pre-applied mode (and is dropped if the switch fails).
        var targetMode = selectedMode
        val optimistic = optimisticMode
        if (optimistic != null) {
            if (status.pendingModeSwitch) {
                sawPendingModeSwitch = true
            }
            when {
                status.state == ServiceState.STOPPED -> {
                    optimisticMode = null
                    sawPendingModeSwitch = false
                }
                status.mode == optimistic -> {
                    optimisticMode = null
                    sawPendingModeSwitch = false
                }
                status.pendingModeSwitch -> {
                    targetMode = optimistic
                }
                sawPendingModeSwitch -> {
                    // The pending switch ended with a different mode (rejected/failed).
                    optimisticMode = null
                    sawPendingModeSwitch = false
                }
                now - optimisticModeAt > MODE_OPTIMISM_TIMEOUT_MS -> {
                    optimisticMode = null
                    sawPendingModeSwitch = false
                }
                else -> {
                    targetMode = optimistic
                }
            }
        }
        val modeButtonId = when (targetMode) {
            AudioMode.LOW -> R.id.button_mode_low
            AudioMode.BALANCED -> R.id.button_mode_balanced
            AudioMode.MUSIC -> R.id.button_mode_music
        }
        if (binding.groupMode.checkedButtonId != modeButtonId) {
            updatingUi = true
            binding.groupMode.check(modeButtonId)
            updatingUi = false
        }
        setModeButtonsEnabled(!(pendingStart || pendingStop || status.pendingModeSwitch || optimisticMode != null))
        binding.textModeHint.text = if (status.pendingModeSwitch) {
            getString(R.string.mode_hint_switching)
        } else {
            getString(modeHintRes(targetMode))
        }

        // Local IP + fixed ports.
        if (localIp == null || ipTicks <= 0) {
            localIp = NetworkUtils.localIpv4Address()
            ipTicks = IP_REFRESH_TICKS
        } else {
            ipTicks -= 1
        }
        binding.textLocalIp.text = localIp ?: getString(R.string.ip_unknown)
        binding.textPorts.text = getString(
            R.string.ports_format,
            Protocol.DISCOVERY_PORT,
            Protocol.CONTROL_PORT,
            Protocol.AUDIO_PORT,
        )

        // State badge + human-readable status line.
        val peer = status.pcName?.takeIf { it.isNotBlank() } ?: status.pcIp?.takeIf { it.isNotBlank() }
        val modeLabel = NotificationHelper.modeLabel(this, targetMode)
        var badge = ""
        var detail = ""
        when {
            starting -> {
                badge = getString(R.string.badge_starting)
                detail = getString(R.string.status_starting)
            }
            stopping -> {
                badge = getString(R.string.badge_stopping)
                detail = getString(R.string.status_stopping)
            }
            status.state == ServiceState.STOPPED -> {
                badge = getString(R.string.badge_stopped)
                detail = getString(R.string.status_stopped)
            }
            status.state == ServiceState.LISTENING -> {
                badge = getString(R.string.badge_listening)
                detail = getString(R.string.status_listening)
            }
            status.pendingModeSwitch -> {
                badge = getString(R.string.badge_switching)
                detail = getString(R.string.status_switching, modeLabel)
            }
            else -> {
                badge = if (status.playing) {
                    getString(R.string.badge_playing)
                } else {
                    getString(R.string.badge_streaming)
                }
                val peerLabel = peer ?: getString(R.string.peer_unknown_short)
                detail = if (status.playing) {
                    getString(R.string.status_streaming_playing, peerLabel, modeLabel)
                } else {
                    getString(R.string.status_streaming, peerLabel, modeLabel)
                }
            }
        }
        binding.textStateBadge.text = badge
        binding.textStateDetail.text = detail

        val error = status.errorMessage
        if (error != null && error.isNotBlank() && !starting) {
            binding.textError.text = error
            binding.textError.visibility = View.VISIBLE
        } else {
            binding.textError.visibility = View.GONE
        }

        // Diagnostics.
        val streaming = status.state == ServiceState.STREAMING
        binding.textPlaying.text = when {
            !streaming -> getString(R.string.value_dash)
            status.playing -> getString(R.string.value_playing)
            else -> getString(R.string.value_prebuffering)
        }
        binding.textPeer.text = if (streaming) {
            when {
                !status.pcName.isNullOrBlank() && !status.pcIp.isNullOrBlank() ->
                    getString(R.string.value_peer, status.pcName, status.pcIp)
                !status.pcName.isNullOrBlank() -> status.pcName
                !status.pcIp.isNullOrBlank() -> status.pcIp
                else -> getString(R.string.value_peer_unknown)
            }
        } else {
            getString(R.string.value_peer_unknown)
        }
        binding.textLatency.text = if (streaming) formatMs(status.latencyMs) else getString(R.string.value_dash)
        binding.textBuffer.text = if (streaming) formatMs(status.bufferMs) else getString(R.string.value_dash)
        binding.textJitter.text = if (streaming) formatMs(status.jitterMs) else getString(R.string.value_dash)
        binding.textPacketsReceived.text = (if (streaming) status.packetsReceived else 0L).toString()
        binding.textPacketsLost.text = (if (streaming) status.packetsLost else 0L).toString()
        binding.textPacketsRecovered.text = (if (streaming) status.packetsRecovered else 0L).toString()
        binding.textNackRequests.text = (if (streaming) status.nackRequests else 0L).toString()
        binding.textUnderruns.text = (if (streaming) status.underruns else 0L).toString()

        binding.buttonDisconnect.visibility =
            if (streaming && !pendingStop) View.VISIBLE else View.GONE

        // Only warn about a denied notification permission after we have actually asked
        // at least once: before that, the note would be premature noise on Android 13+.
        val showPermissionNote = needsNotificationPermission() &&
            (permissionRequested || Prefs.wasNotificationPermissionRequested(this))
        binding.groupPermissionNote.visibility =
            if (showPermissionNote) View.VISIBLE else View.GONE
    }

    private fun setModeButtonsEnabled(enabled: Boolean) {
        for (index in 0 until binding.groupMode.childCount) {
            binding.groupMode.getChildAt(index).isEnabled = enabled
        }
    }

    private fun updateVolumeLabel(percent: Int) {
        binding.textVolumeValue.text = getString(R.string.volume_value, percent.coerceIn(0, 100))
    }

    private fun formatMs(value: Double): String {
        return getString(R.string.value_ms, String.format(Locale.US, "%.1f", value))
    }

    private fun modeHintRes(mode: AudioMode): Int {
        return when (mode) {
            AudioMode.LOW -> R.string.mode_hint_low
            AudioMode.BALANCED -> R.string.mode_hint_balanced
            AudioMode.MUSIC -> R.string.mode_hint_music
        }
    }

    private fun needsNotificationPermission(): Boolean {
        return Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) !=
            PackageManager.PERMISSION_GRANTED
    }

    private companion object {
        const val POLL_INTERVAL_MS: Long = 200L
        const val PENDING_TIMEOUT_MS: Long = 4000L
        const val MODE_OPTIMISM_TIMEOUT_MS: Long = 800L
        const val IP_REFRESH_TICKS: Int = 25

        const val KEY_PENDING_START = "pending_start"
        const val KEY_PENDING_STOP = "pending_stop"
        const val KEY_PENDING_START_AT = "pending_start_at"
        const val KEY_PENDING_STOP_AT = "pending_stop_at"
        const val KEY_START_AFTER_PERMISSION = "start_after_permission"
        const val KEY_PERMISSION_REQUESTED = "permission_requested"
    }
}
