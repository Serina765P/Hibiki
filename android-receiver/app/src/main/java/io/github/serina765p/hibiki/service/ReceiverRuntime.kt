package io.github.serina765p.hibiki.service

import android.content.Context
import android.content.BroadcastReceiver
import android.content.Intent
import android.content.IntentFilter
import android.os.PowerManager
import android.os.SystemClock
import io.github.serina765p.hibiki.audio.AudioPipeline
import io.github.serina765p.hibiki.audio.PipelineSnapshot
import io.github.serina765p.hibiki.audio.ScreenModeCoordinator
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.AudioPacket
import io.github.serina765p.hibiki.protocol.NackPacket
import io.github.serina765p.hibiki.protocol.Protocol
import io.github.serina765p.hibiki.util.DeviceIdentity
import io.github.serina765p.hibiki.util.Prefs
import java.net.InetAddress
import java.net.InetSocketAddress
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Owns everything that exists while the receiver is listening:
 *
 *  - discovery responder (UDP 47820), TCP control server (47821), audio UDP socket (47822);
 *  - the current playback session: session metadata, audio pipeline, wake/Wi-Fi locks;
 *  - NACK routing via the audio socket to the recorded PC endpoint;
 *  - a polling status publisher consumed by the activity and the foreground notification.
 *
 * Session and pipeline transitions are serialized by [sessionLock]. Audio datagrams are
 * validated and delivered while holding that lock, so a mode switch or session teardown
 * can never feed a stale packet into a new pipeline. The NACK callback is deliberately
 * lock-free (volatile endpoint/session fields) because it runs inside the jitter buffer
 * monitor and on both the audio-receive and playback threads.
 */
class ReceiverRuntime(
    context: Context,
    private val onStatus: (ReceiverStatus) -> Unit,
    private val onPersistSelectedMode: (AudioMode) -> Unit,
    private val clock: () -> Long = { SystemClock.elapsedRealtime() },
) {
    private val appContext = context.applicationContext

    val deviceId: String = Prefs.getOrCreateDeviceId(appContext)
    val deviceName: String = DeviceIdentity.deviceName(appContext)

    private val sessionLock = Any()
    private val publishLock = Any()
    private val closeLock = Any()
    private var started = false
    private var closed = false
    private val running = AtomicBoolean(false)

    private class SessionState(
        val sessionId: Long,
        val peerAddress: InetAddress,
        val peerIp: String,
        val pcName: String,
        var mode: AudioMode,
        var pipeline: AudioPipeline?,
    )

    private data class SessionMeta(
        val sessionId: Long,
        val peerIp: String,
        val pcName: String,
        val mode: AudioMode,
    )

    private var session: SessionState? = null

    @Volatile
    private var selectedMode: AudioMode = Prefs.getSelectedMode(appContext)

    @Volatile
    private var currentVolume: Float = Prefs.getVolume(appContext)

    @Volatile
    private var modeSwitchPending: Boolean = false

    @Volatile
    private var runtimeError: String? = null

    @Volatile
    private var sessionActive: Boolean = false

    @Volatile
    private var nackEndpoint: InetSocketAddress? = null

    @Volatile
    private var nackSessionId: Long = 0L

    private var locks: SystemLocks? = null

    @Volatile
    private var audioReceiver: AudioUdpReceiver? = null

    @Volatile
    private var discoveryResponder: DiscoveryResponder? = null

    @Volatile
    private var controlServer: ControlServer? = null

    private var statusThread: Thread? = null

    /**
     * Switches to the large-buffer Music mode while the screen is off, because Android only
     * honours WIFI_MODE_FULL_LOW_LATENCY with the screen on. See ScreenModeCoordinator.
     */
    private val autoScreenMode = ScreenModeCoordinator()

    private var screenReceiverRegistered: Boolean = false

    private val screenReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            val screenOn = when (intent?.action) {
                Intent.ACTION_SCREEN_ON -> true
                Intent.ACTION_SCREEN_OFF -> false
                else -> return
            }
            // The switch itself stops the old AudioTrack pipeline, which can take a moment;
            // never do that on the main thread inside a broadcast receiver.
            Thread({ onScreenStateChanged(screenOn) }, "hibiki-screen-event").apply {
                isDaemon = true
            }.start()
        }
    }

    /**
     * Binds all three LAN sockets and starts the listener threads. Throws
     * [SocketBindException] when a frozen port is unavailable; all partially acquired
     * resources are released before throwing.
     */
    fun start() {
        // Holding closeLock for the whole setup makes start/close mutually exclusive: a
        // concurrent onDestroy teardown waits until the listeners are fully up, then
        // closes them, so no socket or thread can be leaked by a shutdown racing startup.
        synchronized(closeLock) {
            if (started || closed) throw IllegalStateException("ReceiverRuntime cannot be restarted")
            started = true
            val newLocks = SystemLocks(appContext)
            var receiverRef: AudioUdpReceiver? = null
            var discoveryRef: DiscoveryResponder? = null
            var controlRef: ControlServer? = null
            try {
                val receiver = AudioUdpReceiver(Protocol.AUDIO_PORT, ::onAudioDatagram)
                receiverRef = receiver
                val discovery = DiscoveryResponder(
                    port = Protocol.DISCOVERY_PORT,
                    deviceId = deviceId,
                    deviceName = deviceName,
                    isStreaming = { sessionActive },
                )
                discoveryRef = discovery
                val control = ControlServer(
                    port = Protocol.CONTROL_PORT,
                    runtime = this,
                    clock = clock,
                )
                controlRef = control
                locks = newLocks
                audioReceiver = receiver
                discoveryResponder = discovery
                controlServer = control
                running.set(true)
                receiver.start()
                discovery.start()
                control.start()
                newLocks.acquireMulticast()
                registerScreenReceiver()
            } catch (e: Throwable) {
                running.set(false)
                unregisterScreenReceiver()
                runCatching { controlRef?.close(sendBye = false, reason = null) }
                runCatching { discoveryRef?.close() }
                runCatching { receiverRef?.close() }
                runCatching { newLocks.releaseAll() }
                locks = null
                audioReceiver = null
                discoveryResponder = null
                controlServer = null
                if (e is SocketBindException) throw e
                throw IllegalStateException(e.message ?: e.javaClass.simpleName, e)
            }
            val status = Thread({ statusLoop() }, "hibiki-status").apply { isDaemon = true }
            statusThread = status
            status.start()
            publishNow()
        }
    }

    // ------------------------------------------------------------------ session lifecycle

    /**
     * Starts a playback session when `hello` is accepted. Creates the pre-applied audio
     * pipeline (the caller sends `helloAck` afterwards), marks discovery state as
     * streaming, persists the handshake mode and acquires the wake/Wi-Fi locks.
     */
    fun startAudioSession(
        sessionId: Long,
        mode: AudioMode,
        pcDeviceName: String,
        peerAddress: InetAddress,
        peerIp: String,
    ): Boolean {
        if (!running.get()) return false
        val pipeline = try {
            AudioPipeline(mode, sessionId, ::sendNack, currentVolume)
        } catch (_: Throwable) {
            return false
        }
        var accepted = false
        synchronized(sessionLock) {
            if (!running.get() || session != null) {
                accepted = false
            } else {
                session = SessionState(
                    sessionId = sessionId,
                    peerAddress = peerAddress,
                    peerIp = peerIp,
                    pcName = pcDeviceName,
                    mode = mode,
                    pipeline = pipeline,
                )
                sessionActive = true
                nackSessionId = sessionId
                nackEndpoint = null
                selectedMode = mode
                runtimeError = null
                modeSwitchPending = false
                accepted = true
            }
        }
        if (!accepted) {
            pipeline.stop()
            return false
        }
        runCatching { onPersistSelectedMode(mode) }
        runCatching { locks?.acquireSessionLocks() }
        publishNow()
        return true
    }

    /**
     * Replaces the current pipeline with one for [newMode], resetting the jitter buffer
     * and all per-mode counters. The old pipeline is detached before it is stopped so
     * late packets for the previous mode are dropped during the rebuild. Returns false
     * and restores the previous pipeline when creation fails.
     */
    fun applyAudioMode(newMode: AudioMode): Boolean {
        var oldPipeline: AudioPipeline? = null
        var sid = 0L
        var previousMode = newMode
        synchronized(sessionLock) {
            val s = session ?: return false
            oldPipeline = s.pipeline
            previousMode = s.mode
            sid = s.sessionId
            s.pipeline = null
        }
        oldPipeline?.stop()

        val replacement = try {
            AudioPipeline(newMode, sid, ::sendNack, currentVolume)
        } catch (_: Throwable) {
            restorePipelineAfterFailedSwitch(sid, previousMode)
            runtimeError = "无法切换音频模式，已保持原模式"
            publishNow()
            return false
        }

        var installed = false
        synchronized(sessionLock) {
            val s = session
            if (s != null && s.sessionId == sid && s.pipeline == null) {
                s.pipeline = replacement
                s.mode = newMode
                selectedMode = newMode
                installed = true
            }
        }
        if (!installed) {
            replacement.stop()
            return false
        }
        runtimeError = null
        runCatching { onPersistSelectedMode(newMode) }
        publishNow()
        return true
    }

    private fun restorePipelineAfterFailedSwitch(sid: Long, previousMode: AudioMode) {
        val restored = try {
            AudioPipeline(previousMode, sid, ::sendNack, currentVolume)
        } catch (_: Throwable) {
            null
        }
        var stopRestored = false
        synchronized(sessionLock) {
            val s = session
            if (s != null && s.sessionId == sid && s.pipeline == null) {
                s.pipeline = restored
                if (restored != null) {
                    s.mode = previousMode
                }
            } else {
                stopRestored = true
            }
        }
        if (stopRestored) {
            restored?.stop()
        }
    }

    /**
     * Ends the session whose id matches [expectedSessionId] (or any session when 0),
     * stops the pipeline, releases wake/Wi-Fi locks and returns to listening.
     * Idempotent and safe to call from connection cleanup and runtime close.
     */
    fun endAudioSession(expectedSessionId: Long) {
        var pipeline: AudioPipeline? = null
        var ended = false
        synchronized(sessionLock) {
            val s = session ?: return
            if (expectedSessionId != 0L && s.sessionId != expectedSessionId) return
            pipeline = s.pipeline
            s.pipeline = null
            session = null
            sessionActive = false
            nackEndpoint = null
            nackSessionId = 0L
            modeSwitchPending = false
            runtimeError = null
            ended = true
        }
        if (!ended) return
        pipeline?.stop()
        // The automatic screen-off switch may have changed the persisted mode; put the
        // user's own selection back when the session ends while it is still active.
        val autoOriginal = autoScreenMode.onSessionEnded()
        if (autoOriginal != null) {
            selectedMode = autoOriginal
            runCatching { onPersistSelectedMode(autoOriginal) }
        }
        runCatching { locks?.releaseSessionLocks() }
        publishNow()
    }

    fun hasActiveSession(): Boolean = sessionActive

    // ------------------------------------------------------------------ screen off / on

    /**
     * Called from the SCREEN_ON / SCREEN_OFF broadcasts (and from the control connection
     * once a session is established) to switch to Music while locked and restore the
     * user's mode afterwards.
     */
    fun onScreenStateChanged(screenOn: Boolean) {
        if (!running.get()) return
        if (screenOn) restoreModeAfterScreenOn() else maybeSwitchToMusic()
    }

    /** Called by the control connection once helloAck has been sent. */
    fun onSessionEstablished() {
        if (!running.get()) return
        if (!isScreenOn()) {
            maybeSwitchToMusic()
        }
    }

    private fun isScreenOn(): Boolean {
        val power = appContext.getSystemService(Context.POWER_SERVICE) as? PowerManager
        return power?.isInteractive ?: true
    }

    private fun maybeSwitchToMusic() {
        if (!sessionActive || !running.get()) return
        if (!Prefs.getAutoMusicOnScreenOff(appContext)) return
        if (isScreenOn()) return
        if (modeSwitchPending) return
        val current = synchronized(sessionLock) { session?.mode } ?: return
        val target = autoScreenMode.onScreenOff(current, switchPending = false, enabled = true) ?: return
        val server = controlServer
        if (server == null || !server.requestModeSwitch(target)) {
            autoScreenMode.cancelPending()
            return
        }
        publishNow()
    }

    private fun restoreModeAfterScreenOn() {
        if (!autoScreenMode.isActive) return
        if (modeSwitchPending) {
            // The automatic setMode is still being answered; retry once it settles.
            scheduleScreenOnRestoreRetry()
            return
        }
        val current = synchronized(sessionLock) { session?.mode }
        if (current == null) {
            autoScreenMode.onSessionEnded()
            return
        }
        val restore = autoScreenMode.onScreenOn(current, switchPending = false) ?: return
        controlServer?.requestModeSwitch(restore)
        publishNow()
    }

    private var restoreRetryGeneration: Int = 0

    @Synchronized
    private fun scheduleScreenOnRestoreRetry() {
        val generation = ++restoreRetryGeneration
        Thread({
            val deadline = SystemClock.elapsedRealtime() + SCREEN_RESTORE_RETRY_MS
            var keepWaiting = true
            while (keepWaiting && running.get() && generation == restoreRetryGeneration && isScreenOn() &&
                modeSwitchPending && SystemClock.elapsedRealtime() < deadline
            ) {
                try {
                    Thread.sleep(100L)
                } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                    keepWaiting = false
                }
            }
            if (running.get() && generation == restoreRetryGeneration && isScreenOn() && !modeSwitchPending) {
                restoreModeAfterScreenOn()
            }
        }, "hibiki-screen-restore").apply {
            isDaemon = true
        }.start()
    }

    private fun registerScreenReceiver() {
        if (screenReceiverRegistered) return
        runCatching {
            val filter = IntentFilter().apply {
                addAction(Intent.ACTION_SCREEN_ON)
                addAction(Intent.ACTION_SCREEN_OFF)
            }
            appContext.registerReceiver(screenReceiver, filter)
            screenReceiverRegistered = true
        }
    }

    private fun unregisterScreenReceiver() {
        if (!screenReceiverRegistered) return
        screenReceiverRegistered = false
        runCatching { appContext.unregisterReceiver(screenReceiver) }
    }

    /** Notification/UI disconnect action: graceful `bye` for the session, keep listening. */
    fun disconnectSession(): Boolean {
        val server = controlServer
        val wasActive = sessionActive
        val closedConnection = server?.disconnectActive("userDisconnected") ?: false
        if (!closedConnection && wasActive) {
            // Defensive fallback: never leave an orphaned audio session behind.
            endAudioSession(0L)
        }
        return wasActive
    }

    // ------------------------------------------------------------------ UI commands

    /**
     * UI mode selection. While streaming this initiates an Android -> PC hot switch
     * through the control connection; while listening it just changes the selected mode
     * for the next session.
     */
    fun requestModeSwitch(mode: AudioMode) {
        if (!running.get()) return
        if (sessionActive) {
            controlServer?.requestModeSwitch(mode)
        } else {
            setSelectedMode(mode)
        }
    }

    fun setSelectedMode(mode: AudioMode) {
        selectedMode = mode
        runCatching { onPersistSelectedMode(mode) }
        if (!sessionActive) {
            publishNow()
        }
    }

    fun setModeSwitchPending(pending: Boolean) {
        if (modeSwitchPending == pending) return
        modeSwitchPending = pending
        publishNow()
    }

    fun setVolume(volume: Float) {
        val clamped = volume.coerceIn(0.0f, 1.0f)
        currentVolume = clamped
        val pipeline = synchronized(sessionLock) { session?.pipeline }
        pipeline?.setVolume(clamped)
    }

    // ------------------------------------------------------------------ audio / NACK

    /**
     * Validates an inbound UDP audio datagram against §5.4 while holding [sessionLock]:
     * active session, source IP equal to the control peer, exact wire format, sessionId
     * and current mode. The first valid packet records the PC audio endpoint used for
     * NACKs for the remainder of the session. Invalid packets are silently dropped.
     */
    private fun onAudioDatagram(data: ByteArray, address: InetAddress, port: Int) {
        synchronized(sessionLock) {
            val s = session ?: return
            if (!sessionActive) return
            val pipeline = s.pipeline ?: return
            if (s.peerAddress != address) return
            val packet = AudioPacket.tryParse(data) ?: return
            if (packet.sessionId != s.sessionId || packet.mode != s.mode) return
            if (nackEndpoint == null) {
                nackEndpoint = InetSocketAddress(address, port)
            }
            pipeline.onPacket(packet)
        }
    }

    /**
     * Called by JitterBuffer (under its monitor) and by the playback thread for retries.
     * Lock-free with respect to [sessionLock]: the endpoint and session id are volatile
     * and written before the first packet is handed to the pipeline.
     */
    private fun sendNack(packet: NackPacket): Boolean {
        if (!sessionActive || nackSessionId != packet.sessionId) return false
        val endpoint = nackEndpoint ?: return false
        val receiver = audioReceiver ?: return false
        return receiver.sendNack(packet.toBytes(), endpoint)
    }

    /** Snapshot used by ControlConnection for periodic `stats`. */
    fun audioSnapshot(): PipelineSnapshot? {
        val pipeline = synchronized(sessionLock) { session?.pipeline }
        return pipeline?.snapshot()
    }

    // ------------------------------------------------------------------ status

    private fun statusLoop() {
        try {
            while (running.get()) {
                publishNow()
                Thread.sleep(STATUS_INTERVAL_MS)
            }
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        }
    }

    private fun publishNow() {
        if (!running.get()) return
        synchronized(publishLock) {
            if (!running.get()) return
            val status = buildStatus()
            runCatching { onStatus(status) }
        }
    }

    private fun buildStatus(): ReceiverStatus {
        var meta: SessionMeta? = null
        var pipeline: AudioPipeline? = null
        var selected: AudioMode = selectedMode
        var pending = false
        var error: String? = null
        synchronized(sessionLock) {
            val s = session
            if (s != null) {
                meta = SessionMeta(s.sessionId, s.peerIp, s.pcName, s.mode)
                pipeline = s.pipeline
            }
            selected = selectedMode
            pending = modeSwitchPending
            error = runtimeError
        }
        val ps: PipelineSnapshot? = pipeline?.snapshot()
        val mode = ps?.mode ?: meta?.mode ?: selected
        val effectiveError = ps?.audioError ?: error
        return ReceiverStatus(
            state = if (meta != null) ServiceState.STREAMING else ServiceState.LISTENING,
            mode = mode,
            selectedMode = selected,
            pendingModeSwitch = pending,
            playing = ps?.playing ?: false,
            bufferMs = ps?.bufferMs ?: 0.0,
            latencyMs = ps?.latencyMs ?: 0.0,
            jitterMs = ps?.jitterMs ?: 0.0,
            packetsReceived = ps?.packetsReceived ?: 0L,
            packetsLost = ps?.packetsLost ?: 0L,
            packetsRecovered = ps?.packetsRecovered ?: 0L,
            nackRequests = ps?.nackRequests ?: 0L,
            underruns = ps?.underruns ?: 0L,
            pcName = meta?.pcName,
            pcIp = meta?.peerIp,
            sessionId = meta?.sessionId,
            errorMessage = effectiveError,
        )
    }

    // ------------------------------------------------------------------ shutdown

    /**
     * Stops listeners and the playback session, optionally sends `bye` with [byeReason]
     * (null = no bye, e.g. process teardown), releases every socket/thread/lock and stops
     * status publication. Blocking; called from the service's background lifecycle
     * executor (and from onDestroy). Idempotent.
     */
    fun close(byeReason: String?) {
        synchronized(closeLock) {
            if (closed) return
            closed = true
            running.set(false)
            unregisterScreenReceiver()
            val status = statusThread
            if (status != null) {
                status.interrupt()
                if (status !== Thread.currentThread()) {
                    runCatching { status.join(500L) }
                }
            }
            statusThread = null
            val control = controlServer
            val discovery = discoveryResponder
            val receiver = audioReceiver
            runCatching { control?.close(sendBye = byeReason != null, reason = byeReason) }
            runCatching { discovery?.close() }
            runCatching { receiver?.close() }
            endAudioSession(0L)
            runCatching { locks?.releaseAll() }
            controlServer = null
            discoveryResponder = null
            audioReceiver = null
            locks = null
            sessionActive = false
        }
    }

    private companion object {
        const val STATUS_INTERVAL_MS: Long = 150L
        const val SCREEN_RESTORE_RETRY_MS: Long = 3000L
    }
}
