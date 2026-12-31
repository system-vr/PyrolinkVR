package com.pyrolinkvr.client

import android.content.Context
import android.net.wifi.WifiManager
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException

/**
 * Shared LAN streamer discovery scanner (UDP 40210 Probe -> Announce) used by [VrActivity].
 * Enumerates directed subnet broadcasts via [NetworkInterface] (plus optional
 * saved-host unicast fallback) and automatically expires streamers that stop responding.
 */
class DiscoveryScanner(
    private val context: Context,
    private val savedHostProvider: () -> String?,
    private val onHostDiscovered: (ip: String, name: String) -> Unit,
    private val onHostExpired: (ip: String) -> Unit = {}
) {
    companion object {
        private const val DISCOVERY_PORT = 40210
        private const val PROBE_INTERVAL_MS = 850L
        private const val HOST_TTL_MS = 5500L
        private val IPV4_LITERAL = Regex("""^\d{1,3}(\.\d{1,3}){3}$""")
    }

    @Volatile
    private var stopRequested = false
    private val socketLock = Any()
    private var activeSocket: DatagramSocket? = null
    private var thread: Thread? = null

    @Synchronized
    fun start() {
        if (thread?.isAlive == true) return
        stopRequested = false
        thread = Thread({ runLoop() }, "PyrolinkDiscovery").apply {
            isDaemon = true
            start()
        }
    }

    @Synchronized
    fun stop() {
        stopRequested = true
        // Close the active socket so DatagramSocket.receive() unblocks immediately instead of
        // waiting up to soTimeout (850 ms) because receive() ignores Thread.interrupt().
        val toClose = synchronized(socketLock) {
            val s = activeSocket
            activeSocket = null
            s
        }
        try { toClose?.close() } catch (_: Throwable) {}
        thread?.interrupt()
        thread = null
    }

    private fun runLoop() {
        var sock: DatagramSocket? = null
        val lastSeenMs = HashMap<String, Long>()
        try {
            sock = DatagramSocket().apply {
                broadcast = true
                soTimeout = PROBE_INTERVAL_MS.toInt()
            }
            val alreadyStopped = synchronized(socketLock) {
                if (stopRequested) {
                    true
                } else {
                    activeSocket = sock
                    false
                }
            }
            if (alreadyStopped) return
            val probe = ByteArray(37)
            probe[0] = 0xA6.toByte()
            probe[1] = 1
            probe[2] = 1 // Probe
            probe[3] = 1
            probe[4] = 0

            val recvBuf = ByteArray(256)
            while (!stopRequested && !Thread.currentThread().isInterrupted) {
                for (target in collectProbeTargets()) {
                    try {
                        sock.send(DatagramPacket(probe, probe.size, target, DISCOVERY_PORT))
                    } catch (_: Throwable) {
                    }
                }

                val deadline = System.currentTimeMillis() + PROBE_INTERVAL_MS
                while (!stopRequested && System.currentTimeMillis() < deadline) {
                    try {
                        val pkt = DatagramPacket(recvBuf, recvBuf.size)
                        sock.receive(pkt)
                        if (pkt.length >= 37 &&
                            recvBuf[0] == 0xA6.toByte() &&
                            recvBuf[1] == 1.toByte() &&
                            recvBuf[2] == 2.toByte()
                        ) {
                            val nameLen = (recvBuf[4].toInt() and 0xFF).coerceAtMost(pkt.length - 37)
                            val name = String(recvBuf, 37, nameLen, Charsets.UTF_8)
                            val ip = pkt.address?.hostAddress ?: continue
                            lastSeenMs[ip] = System.currentTimeMillis()
                            onHostDiscovered(ip, name)
                        }
                    } catch (_: SocketTimeoutException) {
                        break
                    } catch (_: Throwable) {
                        break
                    }
                }

                val now = System.currentTimeMillis()
                val expired = lastSeenMs.entries
                    .filter { now - it.value > HOST_TTL_MS }
                    .map { it.key }
                for (ip in expired) {
                    lastSeenMs.remove(ip)
                    onHostExpired(ip)
                }
            }
        } catch (_: Throwable) {
        } finally {
            synchronized(socketLock) {
                if (activeSocket === sock) {
                    activeSocket = null
                }
            }
            try { sock?.close() } catch (_: Throwable) {}
        }
    }

    @Suppress("DEPRECATION")
    private fun collectProbeTargets(): List<InetAddress> {
        val seen = LinkedHashSet<InetAddress>()
        runCatching { seen.add(InetAddress.getByName("255.255.255.255")) }

        // Prefer active interface directed broadcasts; wm.dhcpInfo.netmask is frequently 0 on newer Android.
        runCatching {
            val interfaces = NetworkInterface.getNetworkInterfaces()
            while (interfaces != null && interfaces.hasMoreElements()) {
                val iface = interfaces.nextElement()
                if (!iface.isUp || iface.isLoopback) continue
                for (addr in iface.interfaceAddresses) {
                    val bcast = addr.broadcast
                    if (bcast is Inet4Address) {
                        seen.add(bcast)
                    }
                }
            }
        }

        runCatching {
            val wm = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            val dhcp = wm?.dhcpInfo
            if (dhcp != null && dhcp.ipAddress != 0 && dhcp.netmask != 0) {
                val bcast = (dhcp.ipAddress and dhcp.netmask) or dhcp.netmask.inv()
                val bytes = byteArrayOf(
                    (bcast and 0xFF).toByte(),
                    ((bcast shr 8) and 0xFF).toByte(),
                    ((bcast shr 16) and 0xFF).toByte(),
                    ((bcast shr 24) and 0xFF).toByte()
                )
                seen.add(InetAddress.getByAddress(bytes))
            }
        }

        val saved = savedHostProvider()?.trim()
        if (!saved.isNullOrEmpty() && IPV4_LITERAL.matches(saved)) {
            runCatching { seen.add(InetAddress.getByName(saved)) }
        }
        return seen.toList()
    }
}
