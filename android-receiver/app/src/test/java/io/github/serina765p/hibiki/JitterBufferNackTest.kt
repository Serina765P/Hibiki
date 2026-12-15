package io.github.serina765p.hibiki

import io.github.serina765p.hibiki.audio.JitterBuffer
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.NackPacket
import io.github.serina765p.hibiki.protocol.Protocol
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Music-mode NACK scheduling (§6.2): immediate request on gap discovery, max 3 attempts
 * with >= 25 ms spacing, only holes inside the 600 ms / 30-packet window and not yet
 * passed by the playhead, real `nackRequests` accounting, recovery counters, and the
 * guarantee that low/balanced never send NACKs.
 */
class JitterBufferNackTest {
    private fun collector(): Pair<ArrayList<NackPacket>, (NackPacket) -> Boolean> {
        val sent = ArrayList<NackPacket>()
        val sink: (NackPacket) -> Boolean = { packet ->
            sent.add(packet)
            true
        }
        return sent to sink
    }

    @Test
    fun immediateNackRetriesWithBackoffAndStopsAfterThreeAttempts() {
        val (sent, sink) = collector()
        val buffer = JitterBuffer(AudioMode.MUSIC, TEST_SESSION_ID, nackSink = sink)

        buffer.onPacket(makePacket(AudioMode.MUSIC, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.MUSIC, 1L), 20L)
        assertTrue("No holes yet, so no NACK", sent.isEmpty())

        // Sequence 3 arrives at 60 ms: hole 2 is discovered and must be NACKed immediately.
        buffer.onPacket(makePacket(AudioMode.MUSIC, 3L), 60L)
        assertEquals(1, sent.size)
        val first = sent[0]
        assertEquals(TEST_SESSION_ID, first.sessionId)
        assertEquals(0, first.requestId)
        assertEquals(listOf(2L), first.sequences)
        assertEquals(1, first.count)

        var snapshot = buffer.snapshot()
        assertEquals(1L, snapshot.packetsLost)
        assertEquals(0L, snapshot.packetsRecovered)
        assertEquals(1, snapshot.missingPackets)
        assertEquals(1, snapshot.pendingNackPackets)
        assertEquals(1L, snapshot.nackRequests)
        assertEquals(3L, snapshot.packetsReceived)

        // The playback loop must wake for the 25 ms retry even though prebuffer ends at 320 ms.
        assertEquals(25L, buffer.millisUntilNextAction(60L))
        assertNone(buffer.poll(84L))
        assertEquals(1, sent.size)
        assertEquals(1L, buffer.millisUntilNextAction(84L))

        // Attempt 2 at +25 ms.
        assertNone(buffer.poll(85L))
        assertEquals(2, sent.size)
        assertEquals(1, sent[1].requestId)
        assertEquals(listOf(2L), sent[1].sequences)
        assertNone(buffer.poll(109L))
        assertEquals(2, sent.size)

        // Attempt 3 at +50 ms.
        assertNone(buffer.poll(110L))
        assertEquals(3, sent.size)
        assertEquals(2, sent[2].requestId)
        assertEquals(listOf(2L), sent[2].sequences)

        // Never a fourth attempt, even after more waiting.
        assertNone(buffer.poll(135L))
        assertNone(buffer.poll(200L))
        assertEquals(3, sent.size)
        assertEquals(3L, buffer.snapshot().nackRequests)
        assertEquals(0, buffer.snapshot().pendingNackPackets)

        // A retransmission arriving before the playhead passes the hole is recovered.
        buffer.onPacket(makePacket(AudioMode.MUSIC, 2L, flags = Protocol.FLAG_RETRANSMIT), 300L)
        snapshot = buffer.snapshot()
        assertEquals(4L, snapshot.packetsReceived)
        assertEquals(1L, snapshot.packetsLost)
        assertEquals(1L, snapshot.packetsRecovered)
        assertEquals(0, snapshot.missingPackets)
        assertEquals(3L, snapshot.nackRequests)

        assertNone(buffer.poll(300L))
        assertPlay(buffer.poll(320L), 0L)
        assertPlay(buffer.poll(340L), 1L)
        assertPlay(buffer.poll(360L), 2L)
        assertPlay(buffer.poll(380L), 3L)
        assertEquals(3, sent.size)
    }

    @Test
    fun nacksOnlyHolesInsideTheRetransmitWindow() {
        val (sent, sink) = collector()
        val buffer = JitterBuffer(AudioMode.MUSIC, 42L, nackSink = sink)

        buffer.onPacket(makePacket(AudioMode.MUSIC, 0L, sessionId = 42L), 0L)
        // Jump to sequence 40: holes 1..39 are discovered at once.
        buffer.onPacket(makePacket(AudioMode.MUSIC, 40L, sessionId = 42L), 20L)

        var snapshot = buffer.snapshot()
        assertEquals(39L, snapshot.packetsLost)
        assertEquals(39, snapshot.missingPackets)
        assertEquals(1, sent.size)
        assertEquals(0, sent[0].requestId)
        assertEquals(42L, sent[0].sessionId)
        // Only the last 30-packet window (behind highest 40 => sequences 11..39) is requested.
        assertEquals((11L..39L).toList(), sent[0].sequences)
        assertEquals(29, sent[0].sequences.size)
        assertEquals(1L, snapshot.nackRequests)

        // Retries still only mention in-window sequences.
        assertNone(buffer.poll(45L))
        assertNone(buffer.poll(70L))
        assertEquals(3, sent.size)
        for ((index, packet) in sent.withIndex()) {
            assertEquals(index, packet.requestId)
            assertEquals((11L..39L).toList(), packet.sequences)
            assertEquals(42L, packet.sessionId)
        }
        assertEquals(3L, buffer.snapshot().nackRequests)
    }

    @Test
    fun recoveryBeforeTheNextRetryCancelsFurtherNacks() {
        val (sent, sink) = collector()
        val buffer = JitterBuffer(AudioMode.MUSIC, TEST_SESSION_ID, nackSink = sink)

        buffer.onPacket(makePacket(AudioMode.MUSIC, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.MUSIC, 2L), 20L) // hole 1
        assertEquals(1, sent.size)
        assertEquals(listOf(1L), sent[0].sequences)

        // The original packet arrives late at 30 ms, before the first retry is due at 45 ms.
        buffer.onPacket(makePacket(AudioMode.MUSIC, 1L), 30L)
        val snapshot = buffer.snapshot()
        assertEquals(1L, snapshot.packetsLost)
        assertEquals(1L, snapshot.packetsRecovered)
        assertEquals(0, snapshot.missingPackets)
        assertEquals(1L, snapshot.nackRequests)
        assertEquals(3L, snapshot.packetsReceived)

        assertNone(buffer.poll(44L))
        assertNone(buffer.poll(45L))
        assertNone(buffer.poll(70L))
        assertNone(buffer.poll(100L))
        assertEquals("Recovered holes must not be retried", 1, sent.size)

        assertPlay(buffer.poll(320L), 0L)
        assertPlay(buffer.poll(340L), 1L)
        assertPlay(buffer.poll(360L), 2L)
        assertEquals(1, sent.size)
    }

    @Test
    fun unrecoveredHolesAreConcealedInOrderWithThreeNacks() {
        val (sent, sink) = collector()
        val buffer = JitterBuffer(AudioMode.MUSIC, TEST_SESSION_ID, nackSink = sink)

        buffer.onPacket(makePacket(AudioMode.MUSIC, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.MUSIC, 4L), 20L) // holes 1,2,3
        buffer.onPacket(makePacket(AudioMode.MUSIC, 5L), 40L)

        var snapshot = buffer.snapshot()
        assertEquals(3L, snapshot.packetsLost)
        assertEquals(3, snapshot.missingPackets)
        assertEquals(1, sent.size)
        assertEquals(listOf(1L, 2L, 3L), sent[0].sequences)
        assertEquals(0, sent[0].requestId)

        // Two retries at >= 25 ms spacing; the third datagram exhausts the 3 attempts.
        assertNone(buffer.poll(45L))
        assertNone(buffer.poll(70L))
        assertEquals(3, sent.size)
        assertEquals(listOf(0, 1, 2), sent.map { it.requestId })
        for (packet in sent) {
            assertEquals(listOf(1L, 2L, 3L), packet.sequences)
        }
        assertEquals(3L, buffer.snapshot().nackRequests)
        assertEquals(0, buffer.snapshot().pendingNackPackets)

        // Playback: packet 0, conceal slots 1..3, then packets 4 and 5.
        assertPlay(buffer.poll(320L), 0L)
        assertConceal(buffer.poll(340L), 1L)
        assertConceal(buffer.poll(360L), 2L)
        assertConceal(buffer.poll(380L), 3L)
        assertPlay(buffer.poll(400L), 4L)
        assertPlay(buffer.poll(420L), 5L)

        snapshot = buffer.snapshot()
        assertEquals(3L, snapshot.packetsReceived)
        assertEquals(3L, snapshot.packetsLost)
        assertEquals(0L, snapshot.packetsRecovered)
        assertEquals(0, snapshot.missingPackets)
        assertTrue(snapshot.packetsRecovered <= snapshot.packetsLost)

        assertRebuffer(buffer.poll(440L))
        assertEquals(1L, buffer.snapshot().underruns)
        assertEquals(3, sent.size)
    }

    @Test
    fun sendFailuresAreNotCountedAsSentNacks() {
        var sinkCalls = 0
        val buffer = JitterBuffer(
            AudioMode.MUSIC,
            TEST_SESSION_ID,
            nackSink = {
                sinkCalls++
                false
            },
        )
        buffer.onPacket(makePacket(AudioMode.MUSIC, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.MUSIC, 2L), 20L)

        assertEquals(1, sinkCalls)
        assertEquals(0L, buffer.snapshot().nackRequests)

        assertNone(buffer.poll(45L))
        assertNone(buffer.poll(70L))
        assertNone(buffer.poll(95L))
        // Attempts are still capped at 3 even when every send fails; nackRequests only
        // counts datagrams the socket accepted.
        assertEquals(3, sinkCalls)
        assertEquals(0L, buffer.snapshot().nackRequests)
    }

    @Test
    fun lowAndBalancedNeverSendNack() {
        for (mode in listOf(AudioMode.LOW, AudioMode.BALANCED)) {
            var sinkCalls = 0
            val buffer = JitterBuffer(
                mode,
                TEST_SESSION_ID,
                nackSink = {
                    sinkCalls++
                    true
                },
            )
            buffer.onPacket(makePacket(mode, 0L), 0L)
            buffer.onPacket(makePacket(mode, 5L), 10L) // holes 1..4

            var snapshot = buffer.snapshot()
            assertEquals(mode.jsonName, 4L, snapshot.packetsLost)
            assertEquals(mode.jsonName, 4, snapshot.missingPackets)
            assertEquals(mode.jsonName, 0L, snapshot.nackRequests)
            assertEquals(mode.jsonName, 0, snapshot.pendingNackPackets)
            assertEquals(mode.jsonName, 0, sinkCalls)

            val step = mode.packetMs.toLong()
            var now = mode.initialTargetMs.toLong()
            assertNone(buffer.poll(now - 1L))
            assertPlay(buffer.poll(now), 0L)
            now += step
            for (expectedSequence in 1L..4L) {
                assertConceal(buffer.poll(now), expectedSequence)
                now += step
            }
            assertPlay(buffer.poll(now), 5L)

            assertEquals(mode.jsonName, 0, sinkCalls)
            snapshot = buffer.snapshot()
            assertEquals(mode.jsonName, 0L, snapshot.nackRequests)
            assertEquals(mode.jsonName, 4L, snapshot.packetsLost)
            assertEquals(mode.jsonName, 0L, snapshot.packetsRecovered)
            assertEquals(mode.jsonName, 2L, snapshot.packetsReceived)
        }
    }

    @Test
    fun retriesStopAfterThe600msWindowExpires() {
        val (sent, sink) = collector()
        val buffer = JitterBuffer(AudioMode.MUSIC, TEST_SESSION_ID, nackSink = sink)

        buffer.onPacket(makePacket(AudioMode.MUSIC, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.MUSIC, 1L), 20L)
        buffer.onPacket(makePacket(AudioMode.MUSIC, 3L), 40L) // hole 2 discovered at 40 ms
        assertEquals(1, sent.size)
        assertEquals(listOf(2L), sent[0].sequences)
        assertEquals(1L, buffer.snapshot().nackRequests)

        // No poll happens until 700 ms: the hole is 660 ms old, outside the 600 ms window,
        // so no retry is sent even though only one attempt was made.
        assertPlay(buffer.poll(700L), 0L)
        assertEquals(1, sent.size)
        assertPlay(buffer.poll(720L), 1L)
        assertConceal(buffer.poll(740L), 2L)
        assertPlay(buffer.poll(760L), 3L)

        assertEquals(1, sent.size)
        assertEquals(1L, buffer.snapshot().nackRequests)
        assertEquals(1L, buffer.snapshot().packetsLost)
        assertEquals(0L, buffer.snapshot().packetsRecovered)
    }

    @Test
    fun playheadPassingAHoleStopsFurtherRequestsForIt() {
        val (sent, sink) = collector()
        val buffer = JitterBuffer(AudioMode.MUSIC, TEST_SESSION_ID, nackSink = sink)

        buffer.onPacket(makePacket(AudioMode.MUSIC, 0L), 0L)
        buffer.onPacket(makePacket(AudioMode.MUSIC, 2L), 20L) // hole 1, first NACK at 20 ms
        buffer.onPacket(makePacket(AudioMode.MUSIC, 3L), 40L)
        assertEquals(1, sent.size)
        assertEquals(listOf(1L), sent[0].sequences)

        // When the playhead reaches hole 1 at 340 ms, the hole is still "not yet passed"
        // and one last-chance retry may be emitted at 320 ms; concealing it removes it from
        // the missing set, so nothing is requested afterwards.
        assertPlay(buffer.poll(320L), 0L)
        assertTrue("At most one extra retry while the hole is still ahead", sent.size <= 2)
        assertConceal(buffer.poll(340L), 1L)
        val afterConceal = sent.size
        assertPlay(buffer.poll(360L), 2L)
        assertPlay(buffer.poll(380L), 3L)
        assertEquals(afterConceal, sent.size)
        assertEquals(0, buffer.snapshot().missingPackets)
        for (packet in sent) {
            assertEquals(listOf(1L), packet.sequences)
        }
    }
}
