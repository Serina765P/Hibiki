package io.github.serina765p.hibiki.service

import android.os.SystemClock
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.ControlCodec
import io.github.serina765p.hibiki.protocol.ControlException
import io.github.serina765p.hibiki.protocol.ControlMessage
import io.github.serina765p.hibiki.protocol.ErrorCode
import io.github.serina765p.hibiki.protocol.ModeSwitchError
import io.github.serina765p.hibiki.protocol.NdjsonLineReader
import io.github.serina765p.hibiki.protocol.Protocol
import java.io.BufferedInputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.Socket
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

/**
 * One TCP control connection (port 47821) implementing the full handshake, heartbeat,
 * stats, mode-switch and timeout state machine of docs/protocol.md §4 and §7.3.
 *
 * Threads:
 *  - reader: bounded NDJSON line reader; parses and dispatches every inbound message;
 *  - writer: periodic 1 s heartbeat, 500 ms stats, handshake timeout (3 s), idle timeout
 *    (5 s) and Android-initiated mode-switch timeout (2 s).
 *
 * A single [stateLock] serializes all protocol state changes, including UI-initiated
 * mode switches (via [requestModeSwitch]) and writer timeouts. Outbound lines are
 * serialized separately by [writeLock]. Cleanup ([finish]) is idempotent and always ends
 * the audio session and releases the active-connection slot.
 */
class ControlConnection(
    private val socket: Socket,
    private val runtime: ReceiverRuntime,
    private val onClosed: (ControlConnection) -> Unit,
    private val clock: () -> Long = { SystemClock.elapsedRealtime() },
) {
    private val peerAddress: InetAddress = socket.inetAddress
    private val peerIp: String = peerAddress.hostAddress ?: ""
    private val acceptedAtMs: Long = clock()
    private val input: InputStream = BufferedInputStream(socket.getInputStream())
    private val output: OutputStream = socket.getOutputStream()
    private val lineReader = NdjsonLineReader(input, Protocol.CONTROL_MAX_LINE_BYTES)

    private val writeLock = Any()
    private val stateLock = Any()

    @Volatile
    private var closing: Boolean = false

    private val closeRequested = AtomicBoolean(false)
    private val cleanupDone = AtomicBoolean(false)

    private var readerThread: Thread? = null
    private var writerThread: Thread? = null

    // Guarded by stateLock.
    private var established: Boolean = false
    private var establishedAtMs: Long = 0L
    private var sessionStarted: Boolean = false
    private var sessionId: Long = 0L
    private var currentMode: AudioMode = AudioMode.BALANCED
    private var pending: PendingSwitch? = null
    private var lastValidMessageAtMs: Long = 0L
    private var heartbeatSeq: Long = 0L
    private var nextHeartbeatAtMs: Long = 0L
    private var nextStatsAtMs: Long = 0L

    private data class PendingSwitch(
        val requestId: String,
        val targetMode: AudioMode,
        val previousMode: AudioMode,
        val startedAtMs: Long,
    )

    fun start() {
        val reader = Thread({ readerLoop() }, "hibiki-control-reader")
        reader.isDaemon = true
        val writer = Thread({ writerLoop() }, "hibiki-control-writer")
        writer.isDaemon = true
        readerThread = reader
        writerThread = writer
        reader.start()
        writer.start()
    }

    /**
     * Asks the PC to hot-switch to [target]. Called from the service (UI action) while
     * this connection is established. Returns false when a switch is already pending,
     * the connection is closing, or applying the new local mode failed.
     */
    fun requestModeSwitch(target: AudioMode): Boolean {
        synchronized(stateLock) {
            if (closing || closeRequested.get() || !established) return false
            if (pending != null) return false
            if (target == currentMode) return true
            val previous = currentMode
            val requestId = UUID.randomUUID().toString()
            runtime.setModeSwitchPending(true)
            val applied = runtime.applyAudioMode(target)
            if (!applied) {
                runtime.setModeSwitchPending(false)
                return false
            }
            currentMode = target
            pending = PendingSwitch(
                requestId = requestId,
                targetMode = target,
                previousMode = previous,
                startedAtMs = clock(),
            )
            val line = ControlCodec.buildSetMode(requestId, target)
            if (!writeLine(line)) {
                pending = null
                runtime.setModeSwitchPending(false)
                initiateClose(sendBye = false, reason = null)
                return false
            }
            return true
        }
    }

    /** Sends `bye` (when requested) and closes the socket; reader/writer threads exit. */
    fun initiateClose(sendBye: Boolean, reason: String?) {
        if (!closeRequested.compareAndSet(false, true)) return
        if (sendBye) {
            val line = ControlCodec.buildBye(reason)
            writeLine(line, allowDuringClose = true)
        }
        closing = true
        runCatching { socket.close() }
    }

    /** Waits for both connection threads to finish after [initiateClose]. */
    fun join(timeoutMs: Long) {
        val reader = readerThread
        if (reader != null && reader !== Thread.currentThread()) {
            runCatching { reader.join(timeoutMs) }
        }
        val writer = writerThread
        if (writer != null && writer !== Thread.currentThread()) {
            runCatching { writer.join(timeoutMs) }
        }
    }

    // ------------------------------------------------------------------ reader

    private fun readerLoop() {
        try {
            while (!closing) {
                when (val result = lineReader.nextLine()) {
                    is NdjsonLineReader.LineResult.Eof -> return
                    is NdjsonLineReader.LineResult.TooLong -> {
                        sendErrorAndStop(
                            ErrorCode.BAD_MESSAGE,
                            "Control line exceeds ${Protocol.CONTROL_MAX_LINE_BYTES} bytes.",
                        )
                        return
                    }
                    is NdjsonLineReader.LineResult.Line -> {
                        if (!handleLine(result.text)) return
                    }
                }
            }
        } catch (_: Throwable) {
            // Socket closed by writer/stop or peer reset: fall through to cleanup.
        } finally {
            finish()
        }
    }

    private fun handleLine(line: String): Boolean {
        val now = clock()
        val message: ControlMessage = try {
            ControlCodec.parse(line)
        } catch (e: ControlException) {
            // After the handshake, a second hello is simply a message that is not allowed
            // in this state (§4.2) even if its version or preferredMode is also invalid.
            val alreadyEstablished = synchronized(stateLock) { established }
            val code = if (alreadyEstablished &&
                (e.code == ErrorCode.UNSUPPORTED_VERSION || e.code == ErrorCode.INVALID_MODE)
            ) {
                ErrorCode.BAD_MESSAGE
            } else {
                e.code
            }
            sendErrorAndStop(code, e.message ?: "Invalid control message.", e.requestId)
            return false
        }
        synchronized(stateLock) {
            if (closing) return false
            return if (!established) {
                handleHandshakeLocked(message, now)
            } else {
                handleEstablishedLocked(message, now)
            }
        }
    }

    private fun handleHandshakeLocked(message: ControlMessage, now: Long): Boolean {
        return when (message) {
            is ControlMessage.Hello -> {
                val mode = message.preferredMode
                val started = try {
                    runtime.startAudioSession(
                        sessionId = message.sessionId,
                        mode = mode,
                        pcDeviceName = message.deviceName,
                        peerAddress = peerAddress,
                        peerIp = peerIp,
                    )
                } catch (_: Throwable) {
                    false
                }
                if (!started) {
                    if (runtime.hasActiveSession()) {
                        sendErrorAndStop(ErrorCode.BUSY, "A sender is already connected.")
                    } else {
                        sendErrorAndStop(ErrorCode.INTERNAL_ERROR, "Unable to start the audio session.")
                    }
                    return false
                }
                sessionStarted = true
                sessionId = message.sessionId
                currentMode = mode
                established = true
                establishedAtMs = now
                lastValidMessageAtMs = now
                heartbeatSeq = 0L
                nextHeartbeatAtMs = now + Protocol.HEARTBEAT_INTERVAL_MS.toLong()
                nextStatsAtMs = now + Protocol.STATS_INTERVAL_MS.toLong()
                val ack = ControlCodec.buildHelloAck(
                    deviceId = runtime.deviceId,
                    deviceName = runtime.deviceName,
                    sessionId = message.sessionId,
                    mode = mode,
                )
                val ackSent = writeLine(ack)
                if (ackSent) {
                    // A session that starts while the screen is already off must also pick up
                    // the large-buffer Music mode (see ScreenModeCoordinator).
                    runtime.onSessionEstablished()
                }
                ackSent
            }
            is ControlMessage.Error -> false
            else -> {
                sendErrorAndStop(ErrorCode.BAD_MESSAGE, "Expected hello message.")
                false
            }
        }
    }

    private fun handleEstablishedLocked(message: ControlMessage, now: Long): Boolean {
        lastValidMessageAtMs = now
        return when (message) {
            is ControlMessage.Heartbeat -> true
            is ControlMessage.Bye -> false
            is ControlMessage.Error -> false
            is ControlMessage.SetMode -> handleSetModeLocked(message)
            is ControlMessage.ModeChanged -> handleModeChangedLocked(message)
            is ControlMessage.Hello -> {
                sendErrorAndStop(ErrorCode.BAD_MESSAGE, "Unexpected hello after handshake.")
                false
            }
            is ControlMessage.HelloAck -> {
                sendErrorAndStop(ErrorCode.BAD_MESSAGE, "Unexpected helloAck from sender.")
                false
            }
            is ControlMessage.Stats -> {
                sendErrorAndStop(ErrorCode.BAD_MESSAGE, "Unexpected stats from sender.")
                false
            }
        }
    }

    // ------------------------------------------------------------------ mode switching

    private fun handleSetModeLocked(message: ControlMessage.SetMode): Boolean {
        if (pending != null) {
            // The PC's request races with our own pending Android-initiated switch.
            // Reject the PC's request; the PC keeps its pre-request mode.
            return sendModeChanged(
                requestId = message.requestId,
                mode = currentMode,
                ok = false,
                error = ModeSwitchError.SWITCH_IN_PROGRESS,
            )
        }
        val target = message.mode
        if (target == null) {
            return sendModeChanged(
                requestId = message.requestId,
                mode = currentMode,
                ok = false,
                error = ModeSwitchError.INVALID_MODE,
            )
        }
        val applied = runtime.applyAudioMode(target)
        if (!applied) {
            return sendModeChanged(
                requestId = message.requestId,
                mode = currentMode,
                ok = false,
                error = ModeSwitchError.INTERNAL_ERROR,
            )
        }
        currentMode = target
        return sendModeChanged(
            requestId = message.requestId,
            mode = target,
            ok = true,
            error = null,
        )
    }

    private fun handleModeChangedLocked(message: ControlMessage.ModeChanged): Boolean {
        val active = pending
        if (active == null || active.requestId != message.requestId) {
            sendErrorAndStop(ErrorCode.BAD_MESSAGE, "Unexpected modeChanged message.")
            return false
        }
        if (message.ok) {
            if (message.mode != active.targetMode) {
                sendErrorAndStop(
                    ErrorCode.BAD_MESSAGE,
                    "modeChanged mode does not match the pending setMode request.",
                )
                return false
            }
            // The target pipeline was pre-applied; keep packets already buffered for it.
            pending = null
            runtime.setModeSwitchPending(false)
            currentMode = active.targetMode
            return true
        }
        // Rejected: restore the mode reported as still effective by the PC, clear the
        // buffer/statistics and wait for the PC to continue its old sequence stream.
        val restoreMode = message.mode
        val restored = runtime.applyAudioMode(restoreMode)
        pending = null
        runtime.setModeSwitchPending(false)
        if (!restored) {
            currentMode = active.targetMode
            sendErrorAndStop(ErrorCode.INTERNAL_ERROR, "Unable to restore the previous audio mode.")
            return false
        }
        currentMode = restoreMode
        return true
    }

    private fun sendModeChanged(
        requestId: String,
        mode: AudioMode,
        ok: Boolean,
        error: ModeSwitchError?,
    ): Boolean {
        val line = ControlCodec.buildModeChanged(requestId, mode, ok, error)
        return writeLine(line)
    }

    // ------------------------------------------------------------------ writer

    private fun writerLoop() {
        try {
            while (!closing && !closeRequested.get()) {
                val now = clock()
                var stopNow = false
                var handshakeTimeout = false
                var modeSwitchTimedOut = false
                var timedOutPreviousMode: AudioMode? = null
                var idleTimeout = false
                var lines: List<String> = emptyList()

                synchronized(stateLock) {
                    if (closing || closeRequested.get()) {
                        stopNow = true
                    } else if (!established) {
                        if (now - acceptedAtMs >= Protocol.HANDSHAKE_TIMEOUT_MS.toLong()) {
                            handshakeTimeout = true
                        }
                    } else {
                        val active = pending
                        if (active != null &&
                            now - active.startedAtMs >= Protocol.MODE_SWITCH_TIMEOUT_MS.toLong()
                        ) {
                            pending = null
                            currentMode = active.previousMode
                            timedOutPreviousMode = active.previousMode
                            modeSwitchTimedOut = true
                        } else if (now - lastValidMessageAtMs >= Protocol.IDLE_TIMEOUT_MS.toLong()) {
                            idleTimeout = true
                        } else {
                            val outgoing = ArrayList<String>(2)
                            if (now >= nextHeartbeatAtMs) {
                                heartbeatSeq++
                                outgoing.add(
                                    ControlCodec.buildHeartbeat(heartbeatSeq, System.currentTimeMillis()),
                                )
                                nextHeartbeatAtMs = advanceSchedule(
                                    nextHeartbeatAtMs,
                                    now,
                                    Protocol.HEARTBEAT_INTERVAL_MS,
                                )
                            }
                            if (now >= nextStatsAtMs) {
                                outgoing.add(buildStatsLineLocked())
                                nextStatsAtMs = advanceSchedule(
                                    nextStatsAtMs,
                                    now,
                                    Protocol.STATS_INTERVAL_MS,
                                )
                            }
                            if (outgoing.isNotEmpty()) {
                                lines = outgoing
                            }
                        }
                    }
                }

                if (stopNow) return
                if (handshakeTimeout) {
                    closeWithError(ErrorCode.TIMEOUT, "Handshake timed out.")
                    return
                }
                if (modeSwitchTimedOut) {
                    // Session ends on timeout; keep the user-facing selected mode consistent
                    // with the mode that was active before the failed switch.
                    val previous = timedOutPreviousMode
                    if (previous != null) {
                        runtime.setSelectedMode(previous)
                    }
                    runtime.setModeSwitchPending(false)
                    initiateClose(sendBye = true, reason = "modeSwitchTimeout")
                    return
                }
                if (idleTimeout) {
                    initiateClose(sendBye = false, reason = null)
                    return
                }
                for (line in lines) {
                    if (!writeLine(line)) {
                        initiateClose(sendBye = false, reason = null)
                        return
                    }
                }
                Thread.sleep(WRITER_TICK_MS)
            }
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        } catch (_: Throwable) {
            // Any unexpected error ends the writer; finish() tears the connection down.
        } finally {
            finish()
        }
    }

    private fun buildStatsLineLocked(): String {
        val snapshot = runtime.audioSnapshot()
        val stats = ControlMessage.Stats(
            mode = snapshot?.mode ?: currentMode,
            playing = snapshot?.playing ?: false,
            bufferMs = snapshot?.bufferMs ?: 0.0,
            latencyMs = snapshot?.latencyMs ?: 0.0,
            jitterMs = snapshot?.jitterMs ?: 0.0,
            packetsReceived = snapshot?.packetsReceived ?: 0L,
            packetsLost = snapshot?.packetsLost ?: 0L,
            packetsRecovered = snapshot?.packetsRecovered ?: 0L,
            nackRequests = snapshot?.nackRequests ?: 0L,
            underruns = snapshot?.underruns ?: 0L,
        )
        return ControlCodec.buildStats(stats)
    }

    private fun advanceSchedule(scheduledMs: Long, nowMs: Long, intervalMs: Int): Long {
        val interval = intervalMs.toLong()
        var next = scheduledMs + interval
        if (next <= nowMs) {
            val missed = (nowMs - next) / interval + 1L
            next += missed * interval
        }
        return next
    }

    private fun closeWithError(code: ErrorCode, message: String) {
        writeLine(ControlCodec.buildError(code, message))
        initiateClose(sendBye = false, reason = null)
    }

    // ------------------------------------------------------------------ output + cleanup

    private fun sendErrorAndStop(code: ErrorCode, message: String, requestId: String? = null) {
        writeLine(ControlCodec.buildError(code, message, requestId))
    }

    private fun writeLine(line: String, allowDuringClose: Boolean = false): Boolean {
        val bytes = (line + "\n").toByteArray(Charsets.UTF_8)
        if (bytes.size > Protocol.CONTROL_MAX_LINE_BYTES + 1) return false
        synchronized(writeLock) {
            if (closing || socket.isClosed) return false
            if (!allowDuringClose && closeRequested.get()) return false
            return try {
                output.write(bytes)
                output.flush()
                true
            } catch (_: Throwable) {
                false
            }
        }
    }

    private fun finish() {
        closing = true
        runCatching { socket.close() }
        if (!cleanupDone.compareAndSet(false, true)) return
        var wasStarted = false
        var endedSessionId = 0L
        var hadPending = false
        synchronized(stateLock) {
            wasStarted = sessionStarted
            endedSessionId = sessionId
            hadPending = pending != null
            pending = null
            established = false
        }
        if (hadPending) {
            runCatching { runtime.setModeSwitchPending(false) }
        }
        if (wasStarted) {
            runCatching { runtime.endAudioSession(endedSessionId) }
        }
        runCatching { onClosed(this) }
    }

    private companion object {
        const val WRITER_TICK_MS: Long = 20L
    }
}
