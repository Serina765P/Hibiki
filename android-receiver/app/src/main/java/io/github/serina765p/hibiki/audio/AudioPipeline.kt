package io.github.serina765p.hibiki.audio

import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.AudioPacket
import io.github.serina765p.hibiki.protocol.NackPacket

/** Thread-safe audio diagnostics for one pipeline (one mode, one session). */
data class PipelineSnapshot(
    val mode: AudioMode,
    val playing: Boolean,
    val bufferMs: Double,
    val latencyMs: Double,
    val jitterMs: Double,
    val targetMs: Int,
    val packetsReceived: Long,
    val packetsLost: Long,
    val packetsRecovered: Long,
    val nackRequests: Long,
    val underruns: Long,
    val audioError: String?,
)

/**
 * Real-time playback driver for one (session, mode) pair.
 *
 * A dedicated playback thread owns the [AudioTrack] and pulls from the pure
 * [JitterBuffer] exactly at packet cadence. It:
 *  - creates the mode's AudioTrack lazily and keeps retrying if the platform refuses it;
 *  - calls play() when the jitter buffer enters PLAYING, and pauses/flushes on rebuffer;
 *  - writes real packets or one packet of silence for concealed slots;
 *  - reports bufferMs, jitterMs and latencyMs = bufferMs + AudioTrack latency while playing;
 *  - recovers from write/play failures by releasing and rebuilding the AudioTrack.
 *
 * [stop] interrupts the thread and joins it; if a blocking write delays the exit, the
 * AudioTrack is force-aborted as a last resort.
 */
class AudioPipeline(
    val mode: AudioMode,
    val sessionId: Long,
    private val nackSink: (NackPacket) -> Boolean,
    initialVolume: Float,
    private val clock: () -> Long = { System.nanoTime() / 1_000_000L },
) {
    private val jitter = JitterBuffer(mode, sessionId, clock, nackSink)

    @Volatile
    private var volume: Float = initialVolume.coerceIn(0.0f, 1.0f)

    @Volatile
    private var stopRequested: Boolean = false

    @Volatile
    private var audioPlaying: Boolean = false

    @Volatile
    private var audioLatencyMs: Int = 0

    @Volatile
    private var audioError: String? = null

    @Volatile
    private var currentOutput: AudioOutput? = null

    private val thread: Thread = Thread({ playbackLoop() }, "hibiki-audio-${mode.jsonName}").apply {
        isDaemon = true
    }

    init {
        thread.start()
    }

    fun onPacket(packet: AudioPacket) {
        if (stopRequested || packet.mode != mode) return
        jitter.onPacket(packet)
    }

    fun setVolume(value: Float) {
        volume = value.coerceIn(0.0f, 1.0f)
    }

    fun snapshot(): PipelineSnapshot {
        val js = jitter.snapshot()
        val playingNow = PlaybackMetrics.effectivePlaying(js.playing, audioPlaying)
        val latencyMs = PlaybackMetrics.latencyMs(js.bufferMs, audioLatencyMs, playingNow)
        return PipelineSnapshot(
            mode = mode,
            playing = playingNow,
            bufferMs = PlaybackMetrics.round1(js.bufferMs),
            latencyMs = latencyMs,
            jitterMs = PlaybackMetrics.round1(js.jitterMs),
            targetMs = js.targetMs,
            packetsReceived = js.packetsReceived,
            packetsLost = js.packetsLost,
            packetsRecovered = js.packetsRecovered,
            nackRequests = js.nackRequests,
            underruns = js.underruns,
            audioError = audioError,
        )
    }

    /** Stops the playback thread and releases the AudioTrack. Idempotent. */
    fun stop() {
        stopRequested = true
        thread.interrupt()
        if (!joinQuietly(thread, 700L)) {
            // The thread is probably blocked in a native write; force the track closed.
            currentOutput?.abort()
            currentOutput = null
            joinQuietly(thread, 500L)
        }
        audioPlaying = false
        audioLatencyMs = 0
    }

    private fun joinQuietly(target: Thread, timeoutMs: Long): Boolean {
        return try {
            target.join(timeoutMs)
            !target.isAlive
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
            !target.isAlive
        }
    }

    private fun playbackLoop() {
        var output: AudioOutput? = null
        var lastInitAttemptMs = 0L
        try {
            while (!stopRequested) {
                val now = clock()
                if (output == null) {
                    if (lastInitAttemptMs == 0L || now - lastInitAttemptMs >= INIT_RETRY_INTERVAL_MS) {
                        lastInitAttemptMs = now
                        val candidate = AudioOutput(mode)
                        if (candidate.open(volume)) {
                            output = candidate
                            currentOutput = candidate
                            audioError = null
                        } else {
                            audioError = "音频输出初始化失败，正在重试…"
                            candidate.release()
                        }
                    }
                    if (output == null) {
                        Thread.sleep(INIT_RETRY_INTERVAL_MS)
                        continue
                    }
                }

                val out: AudioOutput = output ?: continue
                val pollNow = clock()
                val action = jitter.poll(pollNow)
                var writeOk = true
                // Keep AudioTrack running whenever the jitter buffer is in PLAYING state,
                // including a loop where no new packet is due yet.
                if (jitter.isPlaying && !out.isPlaying) {
                    if (!out.play()) writeOk = false
                }
                when (action) {
                    is PlaybackAction.None -> Unit
                    is PlaybackAction.Rebuffer -> {
                        out.pauseAndFlush()
                        audioPlaying = false
                        audioLatencyMs = 0
                    }
                    is PlaybackAction.Play -> {
                        if (writeOk) {
                            writeOk = if (action.concealed) {
                                out.writeSilence(mode.payloadBytes)
                            } else {
                                val packet = action.packet
                                if (packet == null) {
                                    false
                                } else {
                                    out.writePayload(packet.payload)
                                }
                            }
                        }
                    }
                }

                if (!writeOk) {
                    audioError = "音频输出异常，正在恢复…"
                    audioPlaying = false
                    audioLatencyMs = 0
                    currentOutput = null
                    runCatching { out.release() }
                    output = null
                    lastInitAttemptMs = clock()
                    continue
                }

                out.setVolume(volume)
                if (out.isPlaying) {
                    audioPlaying = true
                    audioLatencyMs = out.latencyMs()
                } else {
                    audioPlaying = false
                    audioLatencyMs = 0
                }

                val waitMs = jitter.millisUntilNextAction(clock())
                if (waitMs > 0L) {
                    Thread.sleep(waitMs)
                }
            }
        } catch (_: InterruptedException) {
            Thread.currentThread().interrupt()
        } catch (t: Throwable) {
            audioError = "音频输出线程异常：${t.message ?: t.javaClass.simpleName}"
        } finally {
            audioPlaying = false
            audioLatencyMs = 0
            currentOutput = null
            runCatching { output?.release() }
        }
    }

    private companion object {
        const val INIT_RETRY_INTERVAL_MS: Long = 500L
    }
}
