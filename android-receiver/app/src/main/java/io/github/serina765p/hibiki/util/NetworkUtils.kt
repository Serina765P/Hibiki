package io.github.serina765p.hibiki.util

import java.net.Inet4Address
import java.net.NetworkInterface
import java.util.Collections

/** Resolves the most likely LAN IPv4 address of this device without extra permissions. */
object NetworkUtils {
    fun localIpv4Address(): String? {
        return try {
            val interfaces = NetworkInterface.getNetworkInterfaces() ?: return null
            var fallback: String? = null
            for (iface in Collections.list(interfaces)) {
                if (!iface.isUp || iface.isLoopback) continue
                val name = iface.name.lowercase()
                val wifiLike = name.startsWith("wlan") ||
                    name.startsWith("wifi") ||
                    name.startsWith("swlan") ||
                    name.startsWith("eth")
                for (address in Collections.list(iface.inetAddresses)) {
                    if (address !is Inet4Address) continue
                    if (address.isLoopbackAddress || address.isLinkLocalAddress) continue
                    val ip = address.hostAddress ?: continue
                    if (wifiLike) return ip
                    if (fallback == null) fallback = ip
                }
            }
            fallback
        } catch (_: Throwable) {
            null
        }
    }
}
