package io.github.serina765p.hibiki.service

import android.os.SystemClock
import io.github.serina765p.hibiki.protocol.AudioMode
import io.github.serina765p.hibiki.protocol.ControlCodec
import io.github.serina765p.hibiki.protocol.ErrorCode
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketException
import java.util.concurrent.atomic.AtomicBoolean

/**
 * TCP control server on port 47821 (§4).
 *
 * The accept loop always runs while the service is listening. Only one sender may be
 * active at a time: a second connection receives `error(code:"busy")` and is closed
 * without disturbing the existing session. The active slot is reserved from accept time
 * (including the 3 s handshake window) and is released by [ControlConnection] cleanup.
 */
class ControlServer(
    private val port: Int,
    private val runtime: ReceiverRuntime,
    private val clock: () -> Long = { SystemClock.elapsedRealtime() },
) {
    private val serverSocket: ServerSocket = createServerSocket(port)
    private val acceptThread: Thread = Thread({ acceptLoop() }, "hibiki-control-accept").apply {
        isDaemon = true
    }
    private val running = AtomicBoolean(false)
    private val activeLock = Any()
    private var active: ControlConnection? = null

    private fun createServerSocket(bindPort: Int): ServerSocket {
        val created = ServerSocket()
        try {
            created.reuseAddress = true
            created.bind(InetSocketAddress(bindPort))
            return created
        } catch (e: Exception) {
            runCatching { created.close() }
            throw SocketBindException(bindPort, e)
        }
    }

    fun start() {
        if (running.compareAndSet(false, true)) {
            acceptThread.start()
        }
    }

    private fun acceptLoop() {
        while (running.get() && !serverSocket.isClosed) {
            val socket: Socket = try {
                serverSocket.accept()
            } catch (_: SocketException) {
                if (!running.get() || serverSocket.isClosed) break
                runCatching { Thread.sleep(20L) }
                continue
            } catch (_: Throwable) {
                if (!running.get() || serverSocket.isClosed) break
                runCatching { Thread.sleep(20L) }
                continue
            }
            handleAccepted(socket)
        }
    }

    private fun handleAccepted(socket: Socket) {
        runCatching { socket.tcpNoDelay = true }
        runCatching { socket.keepAlive = true }

        var busy = false
        var connection: ControlConnection? = null
        synchronized(activeLock) {
            if (active != null) {
                busy = true
            } else {
                val created = try {
                    ControlConnection(
                        socket = socket,
                        runtime = runtime,
                        onClosed = { closed -> onConnectionClosed(closed) },
                        clock = clock,
                    )
                } catch (_: Throwable) {
                    null
                }
                if (created == null) {
                    runCatching { socket.close() }
                    return
                }
                active = created
                connection = created
            }
        }

        if (busy) {
            sendBusyAndClose(socket)
            return
        }
        val conn = connection
        if (conn == null) {
            runCatching { socket.close() }
            return
        }
        try {
            conn.start()
        } catch (_: Throwable) {
            synchronized(activeLock) {
                if (active === conn) active = null
            }
            conn.initiateClose(sendBye = false, reason = null)
            runCatching { socket.close() }
        }
    }

    private fun sendBusyAndClose(socket: Socket) {
        try {
            val line = ControlCodec.buildError(ErrorCode.BUSY, "A sender is already connected.")
            val bytes = (line + "\n").toByteArray(Charsets.UTF_8)
            val output = socket.getOutputStream()
            output.write(bytes)
            output.flush()
        } catch (_: Throwable) {
            // Best effort; the peer may already be gone.
        }
        runCatching { socket.close() }
    }

    private fun onConnectionClosed(connection: ControlConnection) {
        synchronized(activeLock) {
            if (active === connection) active = null
        }
    }

    /** UI-initiated mode switch: forwards to the active connection if it is established. */
    fun requestModeSwitch(mode: AudioMode): Boolean {
        val conn = synchronized(activeLock) { active }
        return conn?.requestModeSwitch(mode) ?: false
    }

    /**
     * Notification/UI "disconnect" action: end the active session but keep listening.
     * Returns false when there is no active connection to close.
     */
    fun disconnectActive(reason: String): Boolean {
        val conn = synchronized(activeLock) { active } ?: return false
        conn.initiateClose(sendBye = true, reason = reason)
        return true
    }

    /**
     * Stops accepting, optionally sends `bye` on the active session, and waits briefly
     * for connection threads to unwind. Called from the runtime's close path.
     */
    fun close(sendBye: Boolean, reason: String?) {
        running.set(false)
        runCatching { serverSocket.close() }
        val conn = synchronized(activeLock) { active }
        if (conn != null) {
            conn.initiateClose(sendBye, reason)
        }
        if (acceptThread.isAlive && Thread.currentThread() !== acceptThread) {
            runCatching { acceptThread.join(500L) }
        }
        if (conn != null) {
            conn.join(1000L)
        }
        synchronized(activeLock) {
            if (active === conn) active = null
        }
    }
}
