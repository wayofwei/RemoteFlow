package com.remoteflow.android

import android.app.Activity
import android.app.AlertDialog
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.text.InputType
import android.view.WindowManager
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import org.json.JSONObject
import java.io.OutputStream
import java.net.Socket
import java.util.Locale
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit

/**
 * 控制端页面：连接中继/直连 → 鉴权 → 显示远程画面 → 把触摸、导航、文字发送给被控端。
 */
class ControlActivity : Activity() {

    private lateinit var canvas: RemoteCanvasView
    private lateinit var tvStatus: TextView

    @Volatile
    private var socket: Socket? = null

    @Volatile
    private var out: OutputStream? = null

    @Volatile
    private var connected = false

    @Volatile
    private var stopping = false

    // 协议 v2：控制端→被控端方向会话密钥；输入事件走有界队列，由后台线程加密写 socket（界面线程只入队，不卡顿）
    @Volatile
    private var sendKey: ByteArray? = null

    @Volatile
    private var outQueue: LinkedBlockingQueue<OutItem>? = null

    private class OutItem(val type: Int, val payload: ByteArray)

    private val mainHandler = Handler(Looper.getMainLooper())
    private val frameLock = Any()
    private var pendingFrame: Bitmap? = null
    private var fpsWindowStart = 0L
    private var fpsFrames = 0
    private var deviceInfo = ""

    private val showFrameRunnable = Runnable {
        val bmp = synchronized(frameLock) {
            val b = pendingFrame
            pendingFrame = null
            b
        }
        if (bmp == null) return@Runnable
        if (isFinishing || isDestroyed) {
            bmp.recycle()
            return@Runnable
        }
        canvas.setFrameNow(bmp)
        updateFps()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        setContentView(R.layout.activity_control)

        canvas = findViewById(R.id.remoteCanvas)
        tvStatus = findViewById(R.id.tvStatus)

        val target = intent.getStringExtra("target") ?: ""
        val password = intent.getStringExtra("password") ?: ""
        val relayHost = intent.getStringExtra("relayHost") ?: ""
        val relayPort = intent.getIntExtra("relayPort", 9800)

        canvas.onTouchAction = { action, nx, ny ->
            sendFrame(MsgType.TOUCH, Proto.touch(action, nx, ny))
        }
        findViewById<Button>(R.id.btnBack).setOnClickListener { sendNav(0) }
        findViewById<Button>(R.id.btnHome).setOnClickListener { sendNav(1) }
        findViewById<Button>(R.id.btnRecents).setOnClickListener { sendNav(2) }
        findViewById<Button>(R.id.btnKeyboard).setOnClickListener { showTextDialog() }
        findViewById<Button>(R.id.btnDisconnect).setOnClickListener { finish() }

        Thread({ runSession(target, password, relayHost, relayPort) }, "rf-control").start()
    }

    private fun runSession(target: String, password: String, relayHost: String, relayPort: Int) {
        var sock: Socket? = null
        var error: String? = null
        try {
            if (Net.isSixDigitCode(target)) {
                if (relayHost.isEmpty()) throw IllegalStateException("未配置中继服务器")
                sock = Net.connectTcp(relayHost, relayPort, 6000)
                Net.relayConnect(sock, target)
            } else {
                val (h, p) = Net.parseHostPort(target, 9900)
                sock = Net.connectTcp(h, if (p == 0) 9900 else p, 6000)
            }
            socket = sock
            val os = sock.getOutputStream()
            out = os
            val input = sock.getInputStream()

            // ---------- 协议 v2 握手：挑战应答（密码不上线），之后全链路 AES-256-GCM 加密 ----------
            sock.soTimeout = 10000
            val viewerNonce = Crypto.randomBytes(16)
            Proto.writeFrame(os, MsgType.AUTH, Proto.authHello(Crypto.b64(viewerNonce)))

            // 1) 等被控端下发 CHALLENGE（中间可能夹杂旧会话残留的帧，跳过）
            var salt = ByteArray(0)
            var hostNonce = ByteArray(0)
            while (!stopping) {
                val f = Proto.readFrame(input) ?: throw Exception("远端已断开连接")
                if (f.type != MsgType.CHALLENGE) continue
                val json = JSONObject(String(f.payload, Charsets.UTF_8))
                salt = Crypto.fromB64(json.optString("salt"))
                hostNonce = Crypto.fromB64(json.optString("nonce"))
                break
            }
            if (stopping) return
            if (salt.size < 8 || hostNonce.size < 8) throw Exception("对端握手数据异常（请确认控制端与被控端版本一致）")

            // 2) 用密码 + 随机盐派生主密钥，算出暗号发回去
            val master = Crypto.deriveMasterKey(password, salt)
            Proto.writeFrame(os, MsgType.AUTH, Proto.authProof(Crypto.b64(Crypto.proof(master, "viewer", viewerNonce, hostNonce))))

            // 3) 等 AUTH_RESULT，并校验被控端回执的暗号（确认对方也知道密码，防中间人伪造）
            var authed = false
            var kC2H: ByteArray? = null
            var kH2C: ByteArray? = null
            while (!stopping) {
                val f = Proto.readFrame(input) ?: throw Exception("远端已断开连接")
                if (f.type != MsgType.AUTH_RESULT) continue
                val json = JSONObject(String(f.payload, Charsets.UTF_8))
                if (!json.optBoolean("ok", false)) {
                    val reason = json.optString("reason")
                    throw Exception(if (reason.isNotEmpty()) reason else "鉴权失败")
                }
                val expectedHostProof = Crypto.proof(master, "host", viewerNonce, hostNonce)
                if (!Crypto.sameBytes(expectedHostProof, Crypto.fromB64(json.optString("proof")))) {
                    throw Exception("被控端身份校验失败（密码不一致或连接被篡改）")
                }
                val w = json.optInt("width")
                val h = json.optInt("height")
                val name = json.optString("name")
                deviceInfo = (if (name.isNotEmpty()) "$name · " else "") + "${w}×${h}"
                kC2H = Crypto.deriveC2H(master)
                kH2C = Crypto.deriveH2C(master)
                authed = true
                break
            }
            if (!authed || kC2H == null || kH2C == null) throw Exception("未收到鉴权结果")
            sock.soTimeout = 0

            sendKey = kC2H
            startOutbound(os, kC2H)
            connected = true
            mainHandler.post {
                if (isFinishing || isDestroyed) return@post
                canvas.connected = true
                canvas.clearFrame("已连接，等待画面…")
                tvStatus.text = "已连接 · $deviceInfo"
            }
            Thread({ heartbeatLoop(os, kC2H) }, "rf-heartbeat").start()

            // 收帧循环：每一帧都先 AES-GCM 解密校验，再交给界面逻辑
            while (!stopping) {
                val rf = Proto.readFrame(input) ?: break
                val plain = Crypto.open(kH2C, rf.type, rf.payload)
                if (plain == null) {
                    error = "接收数据校验失败（可能被篡改）"
                    break
                }
                val f = Frame(rf.type, plain)
                when (f.type) {
                    MsgType.VIDEO_FRAME -> {
                        if (f.payload.size > 9) {
                            val codec = f.payload[8].toInt() and 0xFF
                            if (codec == 1) {
                                val bmp = try {
                                    BitmapFactory.decodeByteArray(f.payload, 9, f.payload.size - 9)
                                } catch (_: Throwable) {
                                    null
                                }
                                if (bmp != null) offerFrame(bmp)
                            }
                        }
                    }

                    MsgType.SCREEN_INFO -> {
                        try {
                            val j = JSONObject(String(f.payload, Charsets.UTF_8))
                            val w = j.optInt("width")
                            val h = j.optInt("height")
                            if (w > 0 && h > 0) deviceInfo = "${w}×${h}"
                        } catch (_: Throwable) {
                        }
                    }

                    MsgType.PONG -> {
                        // 心跳回应，暂不统计延迟
                    }
                }
            }
            if (!stopping) error = "远端已断开连接"
        } catch (t: Throwable) {
            if (!stopping) error = t.message ?: t.javaClass.simpleName
        } finally {
            connected = false
            sendKey = null
            val q = outQueue
            outQueue = null
            try { q?.clear() } catch (_: Throwable) {}
            try { sock?.close() } catch (_: Throwable) {}
            socket = null
            out = null
            mainHandler.post {
                if (isFinishing || isDestroyed || stopping) return@post
                canvas.connected = false
                canvas.clearFrame("连接已断开")
                tvStatus.text = if (error != null) "连接已断开：$error" else "连接已断开"
                Toast.makeText(this, error ?: "连接已断开", Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun offerFrame(bmp: Bitmap) {
        val old = synchronized(frameLock) {
            val o = pendingFrame
            pendingFrame = bmp
            o
        }
        old?.recycle()
        mainHandler.removeCallbacks(showFrameRunnable)
        mainHandler.post(showFrameRunnable)
    }

    private fun updateFps() {
        val now = SystemClock.elapsedRealtime()
        if (fpsWindowStart == 0L) fpsWindowStart = now
        fpsFrames++
        val elapsed = now - fpsWindowStart
        if (elapsed >= 1000) {
            val fps = fpsFrames * 1000f / elapsed
            tvStatus.text = "已连接 · $deviceInfo · ${String.format(Locale.US, "%.0f", fps)} fps"
            fpsWindowStart = now
            fpsFrames = 0
        }
    }

    private fun heartbeatLoop(os: OutputStream, key: ByteArray) {
        try {
            while (!stopping && connected) {
                val plain = Proto.ping(System.currentTimeMillis())
                Proto.writeFrame(os, MsgType.PING, Crypto.seal(key, MsgType.PING, plain))
                Thread.sleep(3000)
            }
        } catch (_: Throwable) {
        }
    }

    /** 启动后台发送线程：从有界队列取输入事件，AES-GCM 加密后写 socket。 */
    private fun startOutbound(os: OutputStream, key: ByteArray) {
        val q = LinkedBlockingQueue<OutItem>(1024)
        outQueue = q
        Thread({
            try {
                while (!stopping && connected) {
                    val item = try {
                        q.poll(500, TimeUnit.MILLISECONDS)
                    } catch (_: InterruptedException) {
                        break
                    } ?: continue
                    try {
                        Proto.writeFrame(os, item.type, Crypto.seal(key, item.type, item.payload))
                    } catch (_: Throwable) {
                        break // socket 已断开
                    }
                }
            } catch (_: Throwable) {
            }
        }, "rf-control-out").start()
    }

    /** 输入事件入队（界面线程调用，不阻塞）；队列积压时丢最旧事件，保证最新输入尽快送达。 */
    private fun sendFrame(type: Int, payload: ByteArray) {
        if (!connected || sendKey == null) return
        val q = outQueue ?: return
        try {
            while (q.size >= 1024) {
                q.poll() ?: break
            }
            q.offer(OutItem(type, payload))
        } catch (_: Throwable) {
        }
    }

    private fun sendNav(action: Int) {
        if (!connected) return
        sendFrame(MsgType.NAV_ACTION, Proto.navAction(action))
    }

    private fun showTextDialog() {
        if (!connected) {
            Toast.makeText(this, "尚未连接", Toast.LENGTH_SHORT).show()
            return
        }
        val pad = (24 * resources.displayMetrics.density).toInt()
        val edit = EditText(this).apply {
            hint = "发送到被控端当前焦点输入框"
            inputType = InputType.TYPE_CLASS_TEXT
            setSingleLine()
        }
        val container = LinearLayout(this).apply {
            setPadding(pad, pad / 2, pad, 0)
            addView(edit)
        }
        AlertDialog.Builder(this)
            .setTitle("发送文字")
            .setView(container)
            .setPositiveButton("发送") { _, _ ->
                val text = edit.text.toString()
                if (text.isNotEmpty()) {
                    sendFrame(MsgType.TEXT_INPUT, text.toByteArray(Charsets.UTF_8))
                }
            }
            .setNegativeButton("取消", null)
            .show()
    }

    override fun onDestroy() {
        stopping = true
        connected = false
        sendKey = null
        outQueue?.clear()
        outQueue = null
        canvas.connected = false
        try { socket?.close() } catch (_: Throwable) {}
        socket = null
        out = null
        mainHandler.removeCallbacks(showFrameRunnable)
        val pending = synchronized(frameLock) {
            val b = pendingFrame
            pendingFrame = null
            b
        }
        pending?.recycle()
        super.onDestroy()
    }
}