package com.remoteflow.android

import org.json.JSONObject
import java.io.IOException
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.Socket
import java.net.SocketTimeoutException

/** TCP 连接、中继文本行握手与地址解析。 */
object Net {

    fun connectTcp(host: String, port: Int, timeoutMs: Int = 6000): Socket {
        val socket = Socket()
        socket.tcpNoDelay = true
        socket.connect(InetSocketAddress(host, port), timeoutMs)
        return socket
    }

    /** 被控端：向中继注册并返回分配的 6 位连接码。 */
    @Throws(IOException::class)
    fun relayRegister(socket: Socket): String {
        val out = socket.getOutputStream()
        val input = socket.getInputStream()
        val oldTimeout = socket.soTimeout
        socket.soTimeout = 8000
        try {
            Proto.writeJsonLine(out, JSONObject().put("type", "register").put("role", "host").toString())
            val line = Proto.readLine(input) ?: throw IOException("中继未响应")
            val json = JSONObject(line)
            if (json.optString("type") != "registered") {
                val msg = json.optString("message")
                throw IOException(if (msg.isNotEmpty()) msg else "中继注册失败")
            }
            val code = json.optString("code")
            if (code.isEmpty()) throw IOException("中继未返回连接码")
            return code
        } finally {
            socket.soTimeout = oldTimeout
        }
    }

    /** 控制端：凭连接码请中继配对；失败抛出带原因的 IOException。 */
    @Throws(IOException::class)
    fun relayConnect(socket: Socket, code: String) {
        val out = socket.getOutputStream()
        val input = socket.getInputStream()
        val oldTimeout = socket.soTimeout
        socket.soTimeout = 8000
        try {
            Proto.writeJsonLine(out, JSONObject().put("type", "connect").put("code", code).toString())
            val line = Proto.readLine(input) ?: throw IOException("中继未响应")
            val json = JSONObject(line)
            if (json.optString("type") != "connected") {
                val msg = json.optString("message")
                throw IOException(if (msg.isNotEmpty()) msg else "中继配对失败")
            }
        } finally {
            socket.soTimeout = oldTimeout
        }
    }

    fun isSixDigitCode(s: String): Boolean = s.length == 6 && s.all { it in '0'..'9' }

    /** 解析 "host:port"；不含端口时使用 defaultPort。 */
    fun parseHostPort(text: String, defaultPort: Int): Pair<String, Int> {
        val s = text.trim()
        if (s.isEmpty()) throw IllegalArgumentException("地址为空")
        val idx = s.lastIndexOf(':')
        if (idx < 0) return Pair(s, defaultPort)
        val host = s.substring(0, idx).trim()
        val portStr = s.substring(idx + 1).trim()
        if (host.isEmpty()) throw IllegalArgumentException("主机为空")
        val port = portStr.toIntOrNull() ?: throw IllegalArgumentException("端口无效")
        if (port <= 0 || port > 65535) throw IllegalArgumentException("端口无效")
        return Pair(host, port)
    }

    /** 获取本机局域网 IPv4（用于界面提示直连地址）。 */
    fun localIpv4(): String {
        var fallback = ""
        try {
            val ifaces = NetworkInterface.getNetworkInterfaces() ?: return "127.0.0.1"
            for (ni in ifaces) {
                if (!ni.isUp || ni.isLoopback) continue
                for (addr in ni.inetAddresses) {
                    if (addr is Inet4Address) {
                        val ip = addr.hostAddress ?: continue
                        if (ip.startsWith("169.254.")) continue
                        if (ip.startsWith("192.168.") || ip.startsWith("10.") || ip.startsWith("172.")) return ip
                        if (fallback.isEmpty()) fallback = ip
                    }
                }
            }
        } catch (_: Throwable) {
        }
        return if (fallback.isNotEmpty()) fallback else "127.0.0.1"
    }
}

/** 判断是否超时异常，方便统一捕获 */
fun Throwable.isTimeout(): Boolean = this is SocketTimeoutException