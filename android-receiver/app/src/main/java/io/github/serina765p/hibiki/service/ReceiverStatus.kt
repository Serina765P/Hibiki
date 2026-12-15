package io.github.serina765p.hibiki.service

import io.github.serina765p.hibiki.protocol.AudioMode
import java.util.concurrent.atomic.AtomicReference

/** Lifecycle states of the receiver service (§7.1). */
enum class ServiceState {
    STOPPED,
    LISTENING,
    STREAMING,
}

/**
 * Immutable snapshot polled by the UI and used to render the foreground notification.
 * Produced by [ReceiverRuntime] and published through [ReceiverStatusStore].
 */
data class ReceiverStatus(
    val state: ServiceState = ServiceState.STOPPED,
    /** Effective local mode: selected mode while listening, session/pending mode while streaming. */
    val mode: AudioMode = AudioMode.BALANCED,
    /** User-selected mode persisted for the next session. */
    val selectedMode: AudioMode = mode,
    val pendingModeSwitch: Boolean = false,
    val playing: Boolean = false,
    val bufferMs: Double = 0.0,
    val latencyMs: Double = 0.0,
    val jitterMs: Double = 0.0,
    val packetsReceived: Long = 0L,
    val packetsLost: Long = 0L,
    val packetsRecovered: Long = 0L,
    val nackRequests: Long = 0L,
    val underruns: Long = 0L,
    val pcName: String? = null,
    val pcIp: String? = null,
    val sessionId: Long? = null,
    /** User-readable error (start/bind/audio failure). Null when healthy. */
    val errorMessage: String? = null,
) {
    val isActive: Boolean get() = state != ServiceState.STOPPED

    val isStreaming: Boolean get() = state == ServiceState.STREAMING
}

/** Process-wide status holder; lets the activity poll the service without binding. */
object ReceiverStatusStore {
    private val ref = AtomicReference(ReceiverStatus())

    fun publish(status: ReceiverStatus) {
        ref.set(status)
    }

    fun snapshot(): ReceiverStatus = ref.get()
}
