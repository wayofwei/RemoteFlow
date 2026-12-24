package com.remoteflow.android

import android.util.Base64
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.PBEKeySpec
import javax.crypto.spec.SecretKeySpec

/**
 * 协议 v2 端到端加密工具，与 Windows 端 RemoteFlow/Crypto.cs（FrameCrypto）逐字节一致。
 *
 * 握手：PBKDF2-HMAC-SHA256(密码, 随机盐, 12 万轮) 派生 32 字节主密钥 K →
 * 双方各算一个 HMAC 暗号互相证明知道密码（密码本身不在网络上传输）→
 * 从 K 派生两个方向的会话密钥：kC2H（控制端→被控端）、kH2C（被控端→控制端）。
 * 传输：每帧 AES-256-GCM 加密，格式 nonce(12B) || 密文 || 校验标签(16B)，帧类型字节作为附加认证数据（AAD）。
 */
object Crypto {
    const val PBKDF2_ITERATIONS = 120_000
    const val KEY_SIZE = 32
    const val NONCE_SIZE = 12
    const val TAG_SIZE = 16
    const val SALT_SIZE = 16

    private val rng = SecureRandom()

    fun randomBytes(n: Int): ByteArray {
        val b = ByteArray(n)
        rng.nextBytes(b)
        return b
    }

    fun b64(b: ByteArray): String = Base64.encodeToString(b, Base64.NO_WRAP)

    fun fromB64(s: String): ByteArray {
        if (s.isEmpty()) return ByteArray(0)
        return try {
            Base64.decode(s, Base64.NO_WRAP)
        } catch (e: Exception) {
            ByteArray(0)
        }
    }

    /** PBKDF2-HMAC-SHA256 派生主密钥（JCA 的 PBEKeySpec 单位是字符，这里密码只允许字母/数字以保证跨平台一致）。 */
    fun deriveMasterKey(password: String, salt: ByteArray): ByteArray {
        val spec = PBEKeySpec(password.toCharArray(), salt, PBKDF2_ITERATIONS, KEY_SIZE * 8)
        return SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).encoded
    }

    fun hmac(key: ByteArray, data: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        return mac.doFinal(data)
    }

    /** 挑战应答暗号：HMAC(K, "RF2-<label>|" || viewerNonce || "|" || hostNonce)，label 取 "viewer" 或 "host"。 */
    fun proof(master: ByteArray, label: String, viewerNonce: ByteArray, hostNonce: ByteArray): ByteArray {
        val prefix = "RF2-${label}|".toByteArray(Charsets.US_ASCII)
        val data = prefix + viewerNonce + byteArrayOf('|'.code.toByte()) + hostNonce
        return hmac(master, data)
    }

    fun deriveC2H(master: ByteArray): ByteArray = hmac(master, "RF2-c2h".toByteArray(Charsets.US_ASCII))
    fun deriveH2C(master: ByteArray): ByteArray = hmac(master, "RF2-h2c".toByteArray(Charsets.US_ASCII))

    /** 恒定时间比较，防止时序侧信道。 */
    fun sameBytes(a: ByteArray, b: ByteArray): Boolean =
        a.isNotEmpty() && a.size == b.size && MessageDigest.isEqual(a, b)

    /** 加密一帧：输出 nonce(12) || 密文 || 标签(16)，AAD = 帧类型字节。 */
    fun seal(key: ByteArray, frameType: Int, plaintext: ByteArray): ByteArray {
        val nonce = randomBytes(NONCE_SIZE)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(TAG_SIZE * 8, nonce))
        cipher.updateAAD(byteArrayOf(frameType.toByte()))
        val out = cipher.doFinal(plaintext) // 密文 || 标签
        return nonce + out
    }

    /** 解密一帧；长度不对、被篡改或密钥不对时返回 null。 */
    fun open(key: ByteArray, frameType: Int, envelope: ByteArray): ByteArray? {
        if (envelope.size < NONCE_SIZE + TAG_SIZE) return null
        return try {
            val nonce = envelope.copyOfRange(0, NONCE_SIZE)
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(TAG_SIZE * 8, nonce))
            cipher.updateAAD(byteArrayOf(frameType.toByte()))
            cipher.doFinal(envelope, NONCE_SIZE, envelope.size - NONCE_SIZE)
        } catch (e: Exception) {
            null
        }
    }
}