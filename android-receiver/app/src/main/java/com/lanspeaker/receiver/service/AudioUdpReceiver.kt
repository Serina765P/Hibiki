package com.lanspeaker.receiver.service

import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketAddress
import java.net.SocketException
import java.util.concurrent.atomic.AtomicBoolean

/**
 * UDP audio receiver on port 47822 plus the NACK sender.
 *
 * The socket stays bound for the whole listening lifetime; the runtime decides whether a
 * datagram is valid for the current session (source IP, sessionId, mode). The same
 * socket sends music-mode NACKs back to the recorded PC audio endpoint, so NACK source
 * port is 47822 as required by §6.1.
 *
 * This class never logs per-datagram errors and never lets a callback exception kill the
 * receive loop.
 */
class AudioUdpReceiver(
    private val port: Int,
    private val onDatagram: (data: ByteArray, address: InetAddress, port: Int) -> Unit,
) {
    private val socket: DatagramSocket = createSocket(port)
    private val thread: Thread = Thread({ receiveLoop() }, "lanspeaker-audio-rx").apply { isDaemon = true }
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

    /**
     * Sends one already-encoded NACK datagram to the recorded PC audio endpoint using
     * the audio socket. Returns false when the socket is closed or the send failed.
     */
    fun sendNack(payload: ByteArray, endpoint: InetSocketAddress): Boolean {
        synchronized(sendLock) {
            return try {
                if (socket.isClosed) {
                    false
                } else {
                    socket.send(DatagramPacket(payload, payload.size, endpoint))
                    true
                }
            } catch (_: Throwable) {
                false
            }
        }
    }

    private fun receiveLoop() {
        val buffer = ByteArray(RECEIVE_BUFFER_BYTES)
        while (running.get() && !socket.isClosed) {
            try {
                val packet = DatagramPacket(buffer, buffer.size)
                socket.receive(packet)
                if (packet.length <= 0) continue
                val data = packet.data.copyOfRange(packet.offset, packet.offset + packet.length)
                onDatagram(data, packet.address, packet.port)
            } catch (_: SocketException) {
                if (!running.get() || socket.isClosed) break
                runCatching { Thread.sleep(10L) }
            } catch (_: IOException) {
                if (!running.get() || socket.isClosed) break
                runCatching { Thread.sleep(10L) }
            } catch (_: Throwable) {
                // Defensive: a bug in the callback must not terminate the loop.
                if (!running.get() || socket.isClosed) break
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
        /** Large enough to detect oversize datagrams: valid packets are at most 7708 bytes. */
        const val RECEIVE_BUFFER_BYTES = 16384
        const val SOCKET_RECEIVE_BUFFER_BYTES = 1 shl 20
    }
}
