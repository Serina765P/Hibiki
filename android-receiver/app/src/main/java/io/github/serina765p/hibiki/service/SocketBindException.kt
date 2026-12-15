package io.github.serina765p.hibiki.service

/** Raised when a listener cannot bind its frozen LAN port. */
class SocketBindException(
    val port: Int,
    cause: Throwable,
) : Exception("无法绑定端口 $port：${cause.message ?: cause.javaClass.simpleName}", cause)
