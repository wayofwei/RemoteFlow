package com.remoteflow.android

import org.json.JSONObject
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer

/** 协议常量（与 docs/协议与架构.md 一致） */
object MsgType {
    const val AUTH = 0x01
    const val AUTH_RESULT = 0x02
    const val CHALLENGE = 0x03
    const val VIDEO_FRAME = 0x10
    const val SCREEN_INFO = 0x11
    const val MOUSE_MOVE = 0x20
    const val MOUSE_BUTTON = 0x21
    const val MOUSE_WHEEL = 0x22
    const val KEY_EVENT = 0x23
    const val TOUCH = 0x24
    const val TEXT_INPUT = 0x25
    const val NAV_ACTION = 0x26
    const val PING = 0x40
    const val PONG = 0x41
    const val CONTROL = 0x42
}

class Frame(val type: Int, val payload: ByteArray)

/** 帧读写与负载编解码 */
object Proto {
    const val MAX_PAYLOAD = 8 * 1024 * 1024

    @Throws(IOException::class)
    fun writeFrame(out: OutputStream, type: Int, payload: ByteArray) {
        if (payload.size > MAX_PAYLOAD) throw IOException("帧过大")
        val header = ByteArray(5)
        header[0] = type.toByte()
        header[1] = (payload.size ushr 24).toByte()
        header[2] = (payload.size ushr 16).toByte()
        header[3] = (payload.size ushr 8).toByte()
        header[4] = payload.size.toByte()
        synchronized(out) {
            out.write(header)
            if (payload.isNotEmpty()) out.write(payload)
            out.flush()
        }
    }

    /** 读取一帧；对端正常关闭返回 null */
    @Throws(IOException::class)
    fun readFrame(input: InputStream): Frame? {
        val first = input.read()
        if (first < 0) return null
        val lenBuf = readExactly(input, 4)
        val len = ((lenBuf[0].toInt() and 0xFF) shl 24) or
                ((lenBuf[1].toInt() and 0xFF) shl 16) or
                ((lenBuf[2].toInt() and 0xFF) shl 8) or
                (lenBuf[3].toInt() and 0xFF)
        if (len < 0 || len > MAX_PAYLOAD) throw IOException("帧长度非法：$len")
        val payload = if (len > 0) readExactly(input, len) else ByteArray(0)
        return Frame(first, payload)
    }

    @Throws(IOException::class)
    fun readExactly(input: InputStream, n: Int): ByteArray {
        val buf = ByteArray(n)
        var off = 0
        while (off < n) {
            val r = input.read(buf, off, n - off)
            if (r < 0) throw EOFException("连接已关闭")
            off += r
        }
        return buf
    }

    /** 逐字节读取一行（用于中继文本握手），不吞掉后续二进制帧 */
    @Throws(IOException::class)
    fun readLine(input: InputStream, maxLen: Int = 4096): String? {
        val sb = StringBuilder()
        while (sb.length <= maxLen) {
            val b = input.read()
            if (b < 0) return if (sb.isEmpty()) null else sb.toString()
            if (b == '\n'.code) return sb.toString().trimEnd('\r')
            sb.append(b.toChar())
        }
        throw IOException("握手行过长")
    }

    fun writeJsonLine(out: OutputStream, json: String) {
        out.write((json + "\n").toByteArray(Charsets.UTF_8))
        out.flush()
    }

    private fun u16(v: Int) = byteArrayOf(((v shr 8) and 0xFF).toByte(), (v and 0xFF).toByte())

    // ---------- 负载构造 ----------
    /** v2 握手第 1 步：控制端打招呼，带上自己的随机数（Base64） */
    fun authHello(nonceB64: String): ByteArray =
        JSONObject().put("v", 2).put("nonce", nonceB64).toString().toByteArray(Charsets.UTF_8)

    /** v2 握手第 3 步：控制端交暗号（Base64），密码本身不上线 */
    fun authProof(proofB64: String): ByteArray =
        JSONObject().put("v", 2).put("proof", proofB64).toString().toByteArray(Charsets.UTF_8)

    /** v2 握手第 2 步：被控端下发随机盐 + 随机数（均为 Base64） */
    fun challenge(saltB64: String, nonceB64: String): ByteArray =
        JSONObject().put("v", 2).put("salt", saltB64).put("nonce", nonceB64).toString().toByteArray(Charsets.UTF_8)

    fun authResult(ok: Boolean, reason: String, width: Int, height: Int, name: String, proof: String = ""): ByteArray =
        JSONObject()
            .put("ok", ok)
            .put("reason", reason)
            .put("width", width)
            .put("height", height)
            .put("name", name)
            .put("proof", proof)
            .toString().toByteArray(Charsets.UTF_8)

    fun screenInfo(width: Int, height: Int): ByteArray =
        JSONObject().put("width", width).put("height", height).toString().toByteArray(Charsets.UTF_8)

    fun videoFrame(width: Int, height: Int, jpeg: ByteArray): ByteArray {
        val buf = ByteBuffer.allocate(9 + jpeg.size)
        buf.putInt(width)
        buf.putInt(height)
        buf.put(1) // codec: JPEG
        buf.put(jpeg)
        return buf.array()
    }

    fun mouseMove(nx: Int, ny: Int): ByteArray = u16(nx) + u16(ny)

    fun mouseButton(button: Int, down: Boolean, nx: Int, ny: Int): ByteArray =
        byteArrayOf(button.toByte(), (if (down) 1 else 0).toByte()) + u16(nx) + u16(ny)

    fun touch(action: Int, nx: Int, ny: Int): ByteArray =
        byteArrayOf(action.toByte()) + u16(nx) + u16(ny)

    fun navAction(action: Int): ByteArray = byteArrayOf(action.toByte())

    fun keyEvent(vk: Int, scan: Int, down: Boolean, extended: Boolean): ByteArray {
        val flags = (if (down) 1 else 0) or (if (extended) 2 else 0)
        return u16(vk) + u16(scan) + byteArrayOf(flags.toByte())
    }

    fun ping(timestampMs: Long): ByteArray = ByteBuffer.allocate(8).putLong(timestampMs).array()

    // ---------- 单元读取 ----------
    fun readU16(b: ByteArray, offset: Int): Int =
        ((b[offset].toInt() and 0xFF) shl 8) or (b[offset + 1].toInt() and 0xFF)

    fun readI16(b: ByteArray, offset: Int): Int = readU16(b, offset).toShort().toInt()

    fun readI32(b: ByteArray, offset: Int): Int =
        ((b[offset].toInt() and 0xFF) shl 24) or
                ((b[offset + 1].toInt() and 0xFF) shl 16) or
                ((b[offset + 2].toInt() and 0xFF) shl 8) or
                (b[offset + 3].toInt() and 0xFF)

    fun readI64(b: ByteArray, offset: Int): Long {
        var v = 0L
        for (i in 0 until 8) v = (v shl 8) or (b[offset + i].toLong() and 0xFF)
        return v
    }
}