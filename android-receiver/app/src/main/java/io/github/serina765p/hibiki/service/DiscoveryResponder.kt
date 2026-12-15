package io.github.serina765p.hibiki.service

import io.github.serina765p.hibiki.protocol.DiscoveryCodec
import io.github.serina765p.hibiki.protocol.Protocol
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.SocketAddress
import java.net.SocketException
import java.util.concurrent.atomic.AtomicBoolean

/**
 * UDP discovery responder on port 47820 (§3).
 *
 * Listens for `discover` datagrams and immediately unicasts exactly one `announce`
 * back to the request's source IP/port. Responses are never broadcast. Invalid or
 * non-discover datagrams (including other announce packets and our own traffic) are
 * silently ignored. `state` reflects whether a playback session is active.
 */
class DiscoveryResponder(
    private val port: Int,
    private val deviceId: String,
    private val deviceName: String,
    private val isStreaming: () -> Boolean,
) {
    private val socket: DatagramSocket = createSocket(port)
    private val thread: Thread = Thread({ receiveLoop() }, "hibiki-discovery").apply { isDaemon = true }
    private val running = AtomicBoolean(false)
    private val sendLock = Any()

    private fun createSocket(bindPort: Int): DatagramSocket {
        val created = DatagramSocket(null as SocketAddress?)
        try {
            created.reuseAddress = true
            created.bind(InetSocketAddress(bindPort))
            runCatching {
                if (created.receiveBufferSize < SOCKET_RECEIVE_BUFFER_BYTES) {
                    created.receiveBufferSize = SOCKET_RECEIVE_BUFFER_BYTES
                }
            }
            return created
        } catch (e: Exception) {
            runCatching { created.close() }
            throw SocketBindException(bindPort, e)
        }
    }

    fun start() {
        if (running.compareAndSet(false, true)) {
            thread.start()
        }
    }

    private fun receiveLoop() {
        val buffer = ByteArray(RECEIVE_BUFFER_BYTES)
        while (running.get() && !socket.isClosed) {
            try {
                val packet = DatagramPacket(buffer, buffer.size)
                socket.receive(packet)
                handleDatagram(packet)
            } catch (_: SocketException) {
                if (!running.get() || socket.isClosed) break
                runCatching { Thread.sleep(10L) }
            } catch (_: IOException) {
                if (!running.get() || socket.isClosed) break
                runCatching { Thread.sleep(10L) }
            } catch (_: Throwable) {
                if (!running.get() || socket.isClosed) break
            }
        }
    }

    private fun handleDatagram(packet: DatagramPacket) {
        val length = packet.length
        if (length <= 0 || length > Protocol.DISCOVERY_MAX_DATAGRAM_BYTES) return
        val line = String(packet.data, packet.offset, length, Charsets.UTF_8)
        val request = DiscoveryCodec.parseDiscover(line) ?: return
        val state = try {
            if (isStreaming()) DiscoveryCodec.STATE_STREAMING else DiscoveryCodec.STATE_LISTENING
        } catch (_: Throwable) {
            DiscoveryCodec.STATE_LISTENING
        }
        val announce = try {
            DiscoveryCodec.buildAnnounce(
                deviceId = deviceId,
                deviceName = deviceName,
                state = state,
                requestId = request.requestId,
            )
        } catch (_: Throwable) {
            return
        }
        val response = announce.toByteArray(Charsets.UTF_8)
        if (response.size > Protocol.DISCOVERY_MAX_DATAGRAM_BYTES) return
        synchronized(sendLock) {
            try {
                socket.send(DatagramPacket(response, response.size, packet.address, packet.port))
            } catch (_: Throwable) {
                // Per-datagram send failure is ignored; the next request will be answered.
            }
        }
    }

    fun close() {
        running.set(false)
        runCatching { socket.close() }
        if (thread.isAlive && Thread.currentThread() !== thread) {
            runCatching { thread.join(500L) }
        }
    }

    private companion object {
        /** Requests are capped at 1200 bytes; keep headroom to detect oversize datagrams. */
        const val RECEIVE_BUFFER_BYTES = 1500
        const val SOCKET_RECEIVE_BUFFER_BYTES = 1 shl 16
    }
}
