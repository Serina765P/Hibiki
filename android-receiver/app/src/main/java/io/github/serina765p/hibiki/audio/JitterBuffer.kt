package io.github.serina765p.hibiki.audio

import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.AudioPacket
import io.github.serina765p.hibiki.protocol.NackPacket
import io.github.serina765p.hibiki.protocol.Protocol
import io.github.serina765p.hibiki.protocol.SequenceMath
import java.util.TreeMap
import kotlin.math.abs

/** Lifecycle of the receive buffer for one mode/session. */
enum class JitterState {
    /** No baseline audio has been accepted yet (initial state or after an underrun reset). */
    IDLE,

    /** First packet seen; waiting for the prebuffer target before starting playback. */
    PREBUFFERING,

    /** Pulling one packet (or one conceal slot) per packet duration. */
    PLAYING,
}

/**
 * One pull from the playback loop.
 *
 *  - [None]: nothing is due right now.
 *  - [Play]: emit one packet duration. When [Play.concealed] is true, [Play.packet] is
 *    null and the engine must write one packet of silence for [Play.sequence]; when it
 *    is false, [Play.packet] is the real packet to play.
 *  - [Rebuffer]: the buffer ran dry while playing; the engine must pause/flush
 *    AudioTrack. A new prebuffer cycle begins with the next accepted packet.
 */
sealed interface PlaybackAction {
    object None : PlaybackAction

    data class Play(
        val packet: AudioPacket?,
        val sequence: Long,
        val concealed: Boolean,
    ) : PlaybackAction

    object Rebuffer : PlaybackAction
}

/** Thread-safe diagnostic view of the buffer. */
data class JitterSnapshot(
    val mode: AudioMode,
    val state: JitterState,
    val playing: Boolean,
    val bufferMs: Double,
    val bufferedPackets: Int,
    val jitterMs: Double,
    val targetMs: Int,
    val prebufferTargetMs: Int,
    val packetsReceived: Long,
    val packetsLost: Long,
    val packetsRecovered: Long,
    val nackRequests: Long,
    val underruns: Long,
    val highestSequence: Long?,
    val nextSequence: Long?,
    val missingPackets: Int,
    val pendingNackPackets: Int,
)

/**
 * Pure-Kotlin, clock-injectable jitter buffer implementing the receiver contract of
 * docs/protocol.md §8 (and the music NACK sender of §6.2).
 *
 * Behaviour summary:
 *  - Prebuffer: the first accepted packet starts [JitterState.PREBUFFERING]. Playback
 *    starts once [prebufferTargetMs] has elapsed and data is available. Prebuffer target
 *    is the mode's initial target (low 20 ms, balanced 60 ms, music 320 ms); a rebuffer
 *    uses the mode's current target. Balanced adjusts its target smoothly in 10 ms steps
 *    within 50..80 ms based on measured jitter and underruns; low/music use fixed targets.
 *  - Consumption: one packet duration per output slot. A missing playhead sequence with
 *    newer data buffered is concealed (one slot of silence) and the playhead advances; a
 *    completely empty buffer while playing enters rebuffer and counts one underrun. The
 *    stream baseline then resets so the next accepted packet starts a fresh prebuffer.
 *  - Reordering/recovery: packets are stored in a wrap-aware sequence map. A sequence
 *    gap is discovered when a newer packet arrives: every hole is counted once in
 *    `packetsLost`, tracked for late/NACK recovery, and (music only) requested via NACK
 *    if it is still within the 600 ms / 30-packet retransmit window and not yet passed.
 *    A tracked hole that arrives before the playhead passes it increments
 *    `packetsRecovered`; duplicates/old/skipped packets are ignored.
 *  - Overflow: after every accepted packet the buffer is trimmed from the oldest end
 *    until `bufferedMs <= mode.maxBufferMs`; the playhead advances with dropped packets
 *    and abandoned holes are removed from the missing set, so overflow never inflates
 *    `packetsLost` or produces conceal slots.
 *  - NACK: only music. First discovery triggers an immediate datagram; each missing
 *    sequence is requested at most 3 times with at least 25 ms between requests; at
 *    most 64 ascending sequences per datagram; requestId increments per datagram and
 *    wraps at 65536. The sink callback returns whether the datagram was handed to the
 *    socket; `nackRequests` counts sent datagrams.
 *
 * All public methods synchronize on an internal monitor. [nackSink] is invoked while
 * holding that monitor (the network callback only performs a non-blocking UDP send and
 * must not call back into this buffer).
 */
class JitterBuffer(
    val mode: AudioMode,
    private val sessionId: Long,
    private val clock: () -> Long = { System.nanoTime() / 1_000_000L },
    private val nackSink: ((NackPacket) -> Boolean)? = null,
) {
    private class MissingInfo(
        var attempts: Int,
        val firstSeenMs: Long,
        var nextRequestAtMs: Long,
    )

    private val lock = Any()
    private val buffer = TreeMap<Long, AudioPacket>(SequenceMath.comparator())
    private val missing = TreeMap<Long, MissingInfo>(SequenceMath.comparator())

    private var currentState: JitterState = JitterState.IDLE
    private var baselineSet: Boolean = false
    private var nextSequence: Long = 0L
    private var highestSequence: Long = 0L
    private var lastHighestArrivalMs: Long = -1L

    private var jitterMs: Double = 0.0
    private var jitterInitialized: Boolean = false

    private var targetMs: Int = mode.initialTargetMs
    private var lastAdaptationMs: Long = 0L
    private var adaptationInitialized: Boolean = false
    private var lastUnderrunMs: Long = -1L

    private var prebufferStartMs: Long = 0L
    private var prebufferTargetMs: Int = mode.initialTargetMs
    private var nextOutputAtMs: Long = 0L

    private var packetsReceived: Long = 0L
    private var packetsLost: Long = 0L
    private var packetsRecovered: Long = 0L
    private var nackRequests: Long = 0L
    private var underruns: Long = 0L
    private var nextNackRequestId: Int = 0

    init {
        require(sessionId in 1L..Protocol.MAX_UINT32) { "Invalid sessionId: $sessionId" }
    }

    // ------------------------------------------------------------------ public API

    /** True while the buffer is in PLAYING state (prebuffer/rebuffer are false). */
    val isPlaying: Boolean
        get() = synchronized(lock) { currentState == JitterState.PLAYING }

    fun onPacket(packet: AudioPacket) = onPacket(packet, clock())

    fun onPacket(packet: AudioPacket, nowMs: Long) {
        if (packet.mode != mode || packet.payload.size != mode.payloadBytes) return
        synchronized(lock) {
            acceptLocked(packet, nowMs)
        }
    }

    fun poll(): PlaybackAction = poll(clock())

    fun poll(nowMs: Long): PlaybackAction {
        synchronized(lock) {
            adaptTargetLocked(nowMs)
            // Consume/emit first, then schedule NACKs: if the playhead has just reached a
            // missing slot and concealed it, that hole must no longer be requested.
            val action: PlaybackAction = when (currentState) {
                JitterState.IDLE -> PlaybackAction.None
                JitterState.PREBUFFERING -> {
                    val elapsed = nowMs - prebufferStartMs
                    if (!baselineSet || elapsed < prebufferTargetMs.toLong() || buffer.isEmpty()) {
                        PlaybackAction.None
                    } else {
                        currentState = JitterState.PLAYING
                        if (mode == AudioMode.BALANCED && !adaptationInitialized) {
                            adaptationInitialized = true
                            lastAdaptationMs = nowMs
                        }
                        nextOutputAtMs = nowMs
                        emitDueLocked(nowMs)
                    }
                }
                JitterState.PLAYING -> {
                    if (nowMs < nextOutputAtMs) {
                        PlaybackAction.None
                    } else {
                        emitDueLocked(nowMs)
                    }
                }
            }
            flushNacksLocked(nowMs)
            return action
        }
    }

    fun snapshot(): JitterSnapshot {
        synchronized(lock) {
            val pendingNack = if (mode.nackEnabled && baselineSet) {
                missing.values.count { it.attempts < Protocol.NACK_MAX_ATTEMPTS }
            } else {
                0
            }
            return JitterSnapshot(
                mode = mode,
                state = currentState,
                playing = currentState == JitterState.PLAYING,
                bufferMs = buffer.size.toDouble() * mode.packetMs.toDouble(),
                bufferedPackets = buffer.size,
                jitterMs = if (jitterMs.isFinite()) jitterMs else 0.0,
                targetMs = targetMs,
                prebufferTargetMs = if (currentState == JitterState.PREBUFFERING) prebufferTargetMs else targetMs,
                packetsReceived = packetsReceived,
                packetsLost = packetsLost,
                packetsRecovered = packetsRecovered,
                nackRequests = nackRequests,
                underruns = underruns,
                highestSequence = if (baselineSet) highestSequence else null,
                nextSequence = if (baselineSet) nextSequence else null,
                missingPackets = missing.size,
                pendingNackPackets = pendingNack,
            )
        }
    }

    /** Milliseconds until the playback loop next needs to call [poll] (0 = immediately). */
    fun millisUntilNextAction(): Long = millisUntilNextAction(clock())

    fun millisUntilNextAction(nowMs: Long): Long {
        synchronized(lock) {
            var wait = IDLE_WAIT_MS
            when (currentState) {
                JitterState.IDLE -> wait = IDLE_WAIT_MS
                JitterState.PREBUFFERING -> {
                    val remaining = prebufferStartMs + prebufferTargetMs.toLong() - nowMs
                    wait = when {
                        remaining > 0L -> remaining
                        buffer.isEmpty() -> 5L
                        else -> 0L
                    }
                }
                JitterState.PLAYING -> {
                    val remaining = nextOutputAtMs - nowMs
                    wait = if (remaining > 0L) remaining else 0L
                }
            }
            if (mode.nackEnabled && nackSink != null && baselineSet && missing.isNotEmpty()) {
                for ((seq, info) in missing) {
                    if (!isNackCandidateLocked(seq, info, nowMs)) continue
                    // Wake up for a future retry as well as for an already-due request, so
                    // the 25 ms retry cadence is driven by the playback loop and not only
                    // by new packet arrivals.
                    val due = info.nextRequestAtMs - nowMs
                    val candidate = if (due > 0L) due else 0L
                    if (candidate < wait) wait = candidate
                }
            }
            return wait.coerceIn(0L, MAX_WAIT_MS)
        }
    }

    // ------------------------------------------------------------------ packet intake

    private fun acceptLocked(packet: AudioPacket, now: Long) {
        val seq = packet.sequence
        if (!baselineSet) {
            baselineSet = true
            currentState = JitterState.PREBUFFERING
            prebufferStartMs = now
            prebufferTargetMs = targetMs
            nextSequence = seq
            highestSequence = seq
            lastHighestArrivalMs = now
            buffer[seq] = packet
            packetsReceived++
            trimOverflowLocked()
            flushNacksLocked(now)
            return
        }

        if (SequenceMath.diff(seq, nextSequence) < 0) {
            // The playhead has already passed this sequence: late/stale, discard.
            return
        }
        if (buffer.containsKey(seq)) {
            // Duplicate: never counted again.
            return
        }
        if (missing.containsKey(seq)) {
            // Late original or NACK retransmission arriving in time: recover the hole.
            missing.remove(seq)
            buffer[seq] = packet
            packetsReceived++
            packetsRecovered++
            trimOverflowLocked()
            flushNacksLocked(now)
            return
        }
        if (SequenceMath.diff(seq, highestSequence) <= 0) {
            // Between playhead and highest, but neither buffered nor tracked as missing:
            // it was already skipped/dropped earlier, so it is not accepted again.
            return
        }

        // A new highest sequence: any gap is a newly discovered run of missing packets.
        val previousHighest = highestSequence
        val gap = SequenceMath.diff(seq, previousHighest) - 1
        updateJitterLocked(now, previousHighest, seq)
        if (gap > 0) {
            packetsLost += gap.toLong()
            val tracked = minOf(gap, MAX_TRACKED_MISSING)
            val start = SequenceMath.add(seq, -tracked)
            for (i in 0 until tracked) {
                val missingSeq = SequenceMath.add(start, i)
                if (!buffer.containsKey(missingSeq) && !missing.containsKey(missingSeq)) {
                    missing[missingSeq] = MissingInfo(
                        attempts = 0,
                        firstSeenMs = now,
                        nextRequestAtMs = now,
                    )
                }
            }
        }
        highestSequence = seq
        buffer[seq] = packet
        packetsReceived++
        trimOverflowLocked()
        flushNacksLocked(now)
    }

    private fun updateJitterLocked(now: Long, previousHighest: Long, newHighest: Long) {
        val previousArrival = lastHighestArrivalMs
        if (previousArrival >= 0L) {
            val steps = SequenceMath.diff(newHighest, previousHighest).toLong()
            val expected = steps * mode.packetMs.toLong()
            val actual = now - previousArrival
            if (steps >= 1L && actual >= 0L) {
                val delta = abs(actual - expected).toDouble().coerceAtMost(MAX_JITTER_DELTA_MS)
                if (jitterInitialized) {
                    jitterMs += (delta - jitterMs) / JITTER_EWMA_DIVISOR
                } else {
                    jitterMs = delta
                    jitterInitialized = true
                }
            }
        }
        lastHighestArrivalMs = now
    }

    private fun trimOverflowLocked() {
        while (buffer.size * mode.packetMs > mode.maxBufferMs) {
            val oldest = buffer.firstKey()
            buffer.remove(oldest)
            val advanced = SequenceMath.next(oldest)
            if (SequenceMath.diff(advanced, nextSequence) > 0) {
                nextSequence = advanced
            }
            // Holes skipped by the advancing playhead are abandoned: they stay counted in
            // packetsLost but can no longer be recovered or requested.
            while (missing.isNotEmpty() && SequenceMath.diff(missing.firstKey(), nextSequence) < 0) {
                missing.remove(missing.firstKey())
            }
        }
    }

    // ------------------------------------------------------------------ playback

    private fun emitDueLocked(now: Long): PlaybackAction {
        if (!baselineSet) {
            enterUnderrunLocked(now)
            return PlaybackAction.Rebuffer
        }
        val exact = buffer[nextSequence]
        if (exact != null) {
            buffer.remove(nextSequence)
            val seq = nextSequence
            nextSequence = SequenceMath.next(nextSequence)
            advanceOutputClockLocked(now)
            return PlaybackAction.Play(packet = exact, sequence = seq, concealed = false)
        }
        if (buffer.isEmpty()) {
            enterUnderrunLocked(now)
            return PlaybackAction.Rebuffer
        }

        val oldestBuffered = buffer.firstKey()
        val distance = SequenceMath.diff(oldestBuffered, nextSequence)
        if (distance > MAX_CONCEAL_AHEAD_PACKETS) {
            // Pathological jump (e.g. a huge sequence discontinuity): do not spend minutes
            // emitting silence for unrecoverable holes; resume at the oldest data we have.
            nextSequence = oldestBuffered
            while (missing.isNotEmpty() && SequenceMath.diff(missing.firstKey(), nextSequence) < 0) {
                missing.remove(missing.firstKey())
            }
            val packet = buffer.remove(nextSequence) ?: return PlaybackAction.None
            val seq = nextSequence
            nextSequence = SequenceMath.next(nextSequence)
            advanceOutputClockLocked(now)
            return PlaybackAction.Play(packet = packet, sequence = seq, concealed = false)
        }

        // Missing playhead slot with newer data available: conceal one packet duration.
        val seq = nextSequence
        nextSequence = SequenceMath.next(nextSequence)
        missing.remove(seq)
        advanceOutputClockLocked(now)
        return PlaybackAction.Play(packet = null, sequence = seq, concealed = true)
    }

    private fun advanceOutputClockLocked(now: Long) {
        nextOutputAtMs += mode.packetMs.toLong()
        if (nextOutputAtMs <= now) {
            // The playback thread woke up late; restart the cadence from now instead of
            // bursting catch-up packets into AudioTrack (which would add latency).
            nextOutputAtMs = now + mode.packetMs.toLong()
        }
    }

    private fun enterUnderrunLocked(now: Long) {
        underruns++
        if (mode == AudioMode.BALANCED) {
            targetMs = (targetMs + BALANCED_TARGET_STEP_MS).coerceAtMost(mode.targetMaxMs)
            adaptationInitialized = true
            lastAdaptationMs = now
        }
        lastUnderrunMs = now
        buffer.clear()
        missing.clear()
        baselineSet = false
        nextSequence = 0L
        highestSequence = 0L
        nextOutputAtMs = 0L
        prebufferStartMs = 0L
        prebufferTargetMs = targetMs
        lastHighestArrivalMs = -1L
        currentState = JitterState.IDLE
    }

    private fun adaptTargetLocked(now: Long) {
        if (mode != AudioMode.BALANCED) return
        if (currentState != JitterState.PLAYING || !adaptationInitialized) return
        if (now - lastAdaptationMs < BALANCED_TARGET_EVAL_INTERVAL_MS) return
        lastAdaptationMs = now

        val desired = when {
            jitterMs >= 15.0 -> mode.targetMaxMs
            jitterMs >= 7.0 -> 70
            jitterMs >= 3.0 -> 60
            else -> mode.targetMinMs
        }
        val holdAfterUnderrun = lastUnderrunMs >= 0L &&
            now - lastUnderrunMs < BALANCED_HOLD_AFTER_UNDERRUN_MS
        var next = targetMs
        if (desired > targetMs) {
            next = targetMs + BALANCED_TARGET_STEP_MS
        } else if (desired < targetMs && !holdAfterUnderrun) {
            next = targetMs - BALANCED_TARGET_STEP_MS
        }
        targetMs = next.coerceIn(mode.targetMinMs, mode.targetMaxMs)
    }

    // ------------------------------------------------------------------ NACK scheduling

    /**
     * A missing sequence is a NACK candidate while it is still inside the retransmit
     * window (last 30 packets / 600 ms), has attempts left and has not been passed by
     * the playhead. [isNackCandidateLocked] ignores the retry timer so the playback loop
     * can schedule a wake-up for the next attempt; [isNackDueLocked] additionally
     * enforces the >= 25 ms spacing before a datagram is actually sent.
     */
    private fun isNackCandidateLocked(seq: Long, info: MissingInfo, now: Long): Boolean {
        if (info.attempts >= Protocol.NACK_MAX_ATTEMPTS) return false
        if (now - info.firstSeenMs > Protocol.RETRANSMIT_WINDOW_MS.toLong()) return false
        val behindHighest = SequenceMath.diff(highestSequence, seq)
        if (behindHighest !in 1 until Protocol.RETRANSMIT_WINDOW_PACKETS) return false
        if (SequenceMath.diff(seq, nextSequence) < 0) return false
        return true
    }

    private fun isNackDueLocked(seq: Long, info: MissingInfo, now: Long): Boolean {
        return isNackCandidateLocked(seq, info, now) && now >= info.nextRequestAtMs
    }

    private fun flushNacksLocked(now: Long) {
        val sink = nackSink ?: return
        if (!mode.nackEnabled || !baselineSet || missing.isEmpty()) return

        val eligible = ArrayList<Long>()
        for ((seq, info) in missing) {
            if (isNackDueLocked(seq, info, now)) {
                eligible.add(seq)
            }
        }
        if (eligible.isEmpty()) return

        val sorted = eligible.sorted()
        var index = 0
        while (index < sorted.size) {
            val end = minOf(index + Protocol.NACK_MAX_SEQUENCES, sorted.size)
            val chunk = sorted.subList(index, end)
            val requestId = nextNackRequestId
            val packet = NackPacket.build(sessionId, requestId, chunk)
            nextNackRequestId = (nextNackRequestId + 1) and Protocol.MAX_UINT16
            var sent = false
            try {
                sent = sink.invoke(packet)
            } catch (_: Throwable) {
                sent = false
            }
            if (sent) {
                nackRequests++
            }
            // Count the attempt even if the socket send failed so a broken socket cannot
            // cause an unbounded request loop; retries are still spaced by 25 ms.
            for (seq in chunk) {
                val info = missing[seq]
                if (info != null) {
                    info.attempts++
                    info.nextRequestAtMs = now + Protocol.NACK_RETRY_INTERVAL_MS.toLong()
                }
            }
            index = end
        }
    }

    private companion object {
        const val IDLE_WAIT_MS: Long = 20L
        const val MAX_WAIT_MS: Long = 1000L
        const val MAX_TRACKED_MISSING: Int = 512
        const val MAX_CONCEAL_AHEAD_PACKETS: Int = 64
        const val BALANCED_TARGET_STEP_MS: Int = 10
        const val BALANCED_TARGET_EVAL_INTERVAL_MS: Long = 1000L
        const val BALANCED_HOLD_AFTER_UNDERRUN_MS: Long = 3000L
        const val JITTER_EWMA_DIVISOR: Double = 16.0
        const val MAX_JITTER_DELTA_MS: Double = 1000.0
    }
}
