package com.remoteflow.android

import android.accessibilityservice.AccessibilityService
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.content.res.Configuration
import android.graphics.Bitmap
import android.graphics.Path
import android.graphics.PixelFormat
import android.graphics.Point
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.Image
import android.media.ImageReader
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.view.WindowManager
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.atomic.AtomicInteger
import kotlin.math.abs
import kotlin.math.hypot
import kotlin.math.max
import kotlin.math.min

/**
 * 被控端前台服务：
 *  - MediaProjection + ImageReader 采集屏幕，缩放并编码 JPEG 发送；
 *  - 连接中继注册连接码，同时监听局域网直连端口；
 *  - 鉴权通过后接收控制端的触摸/鼠标/文字/导航指令，通过无障碍服务注入本机。
 */
class HostService : Service() {

    companion object {
        const val ACTION_START = "com.remoteflow.android.action.START"
        const val ACTION_STOP = "com.remoteflow.android.action.STOP"
        const val EXTRA_RESULT_CODE = "resultCode"
        const val EXTRA_RESULT_DATA = "resultData"
        const val EXTRA_RELAY_HOST = "relayHost"
        const val EXTRA_RELAY_PORT = "relayPort"
        const val EXTRA_PASSWORD = "password"
        const val EXTRA_DIRECT_PORT = "directPort"

        private const val CHANNEL_ID = "remote_flow_host"
        private const val NOTIF_ID = 1001
        private const val MAX_WIDTH = 720          // 发送画面最大宽度
        private const val JPEG_QUALITY = 55
        private const val FRAME_INTERVAL_MS = 66L  // 约 15 帧/秒
        private const val HEARTBEAT_TIMEOUT_MS = 10_000L

        private const val AUTH_REJECT = 0
        private const val AUTH_OK = 1
        private const val AUTH_CLOSE = 2
        private const val MAX_AUTH_FAILURES = 5
        private const val AUTH_LOCKOUT_MS = 30_000L
    }

    /** 一次握手的中间状态（hello 时生成，proof 时用来算暗号） */
    private class PendingAuth(val viewerNonce: ByteArray, val salt: ByteArray, val hostNonce: ByteArray)

    /** handleAuth 的结果：下一步动作、新的 pending、握手成功时的收/发方向会话密钥 */
    private class AuthOutcome(val action: Int, val pending: PendingAuth?, val recvKey: ByteArray?, val sendKey: ByteArray?)

    @Volatile
    private var running = false

    private var projection: MediaProjection? = null
    private var captureThread: HandlerThread? = null
    private var captureHandler: Handler? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var imageReader: ImageReader? = null
    private val captureLock = Any()

    @Volatile
    private var screenW = 0

    @Volatile
    private var screenH = 0

    private var relayHost = "127.0.0.1"
    private var relayPort = 9800
    private var directPort = 9900

    @Volatile
    private var password = ""
    private val passwordLock = Any()

    // 网络会话状态（全局只允许一个控制端）
    private val sessionLock = Any()

    @Volatile
    private var currentSocket: Socket? = null

    @Volatile
    private var currentOut: OutputStream? = null

    @Volatile
    private var viewerReady = false

    @Volatile
    private var relaySocket: Socket? = null

    @Volatile
    private var directServer: ServerSocket? = null

    // 鉴权防暴力破解：失败计数与锁定时间是服务级全局状态，重连不能清零
    private val failCount = AtomicInteger(0)

    @Volatile
    private var authLockUntil = 0L

    // 被控端→控制端方向的会话密钥（AES-256-GCM）；鉴权通过后才非空
    @Volatile
    private var sessionSendKey: ByteArray? = null

    @Volatile
    private var lastFrameSent = 0L

    private val sendLock = Any()
    private val mainHandler = Handler(Looper.getMainLooper())

    // 手势状态（同一时刻只有活动控制端会调用）
    private val inputLock = Any()
    private var gesturePath: Path? = null
    private var gestureStart = 0L
    private var gestureStartX = 0f
    private var gestureStartY = 0f
    private var gestureMoved = false
    private var mouseDown = false

    @Volatile
    private var lastAccessibilityLogAt = 0L

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopShare()
                return START_NOT_STICKY
            }
            ACTION_START -> {
                if (running) return START_NOT_STICKY
                startShare(intent)
                return START_NOT_STICKY
            }
        }
        return START_NOT_STICKY
    }

    // ================= 启动 / 停止 =================
    private fun startShare(intent: Intent) {
        startForegroundCompat()

        val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0)
        val data: Intent? = if (Build.VERSION.SDK_INT >= 33) {
            intent.getParcelableExtra(EXTRA_RESULT_DATA, Intent::class.java)
        } else {
            @Suppress("DEPRECATION")
            intent.getParcelableExtra(EXTRA_RESULT_DATA)
        }
        if (data == null) {
            HostState.log("缺少录屏授权数据")
            stopSelf()
            return
        }

        relayHost = intent.getStringExtra(EXTRA_RELAY_HOST) ?: ""
        relayPort = intent.getIntExtra(EXTRA_RELAY_PORT, 0)
        directPort = intent.getIntExtra(EXTRA_DIRECT_PORT, 9900)
        synchronized(passwordLock) {
            password = intent.getStringExtra(EXTRA_PASSWORD) ?: ""
        }

        val mpm = getSystemService(MediaProjectionManager::class.java)
        val mp = try {
            mpm.getMediaProjection(resultCode, data)
        } catch (t: Throwable) {
            HostState.log("获取录屏授权失败：${t.message}")
            null
        }
        if (mp == null) {
            HostState.log("录屏授权无效，无法共享")
            stopSelf()
            return
        }

        projection = mp
        mp.registerCallback(object : MediaProjection.Callback() {
            override fun onStop() {
                HostState.log("系统已停止屏幕录制")
                mainHandler.post { if (running) stopShare() }
            }
        }, mainHandler)

        running = true
        synchronized(sessionLock) {
            sessionSendKey = null
            viewerReady = false
        }
        failCount.set(0)
        authLockUntil = 0L
        lastAccessibilityLogAt = 0L
        HostState.resetForStart()

        // 先创建虚拟屏幕，再启动网络
        startCaptureThread()
        Thread({ directLoop() }, "rf-direct").start()
        if (relayHost.isNotBlank() && relayPort > 0) {
            Thread({ networkLoop() }, "rf-relay").start()
        } else {
            // 中继留空：不连中继，只开局域网直连（不产生中继重试日志，也不依赖任何服务器）
            HostState.relayStatus = "仅局域网直连（未配置中继）"
            HostState.log("未配置中继：仅开启局域网直连")
        }
        HostState.log("被控服务已启动")
    }

    private fun stopShare() {
        if (!running && projection == null) {
            stopSelf()
            return
        }
        running = false
        viewerReady = false
        synchronized(sessionLock) {
            try { currentSocket?.close() } catch (_: Throwable) {}
            currentSocket = null
            currentOut = null
            sessionSendKey = null
        }
        failCount.set(0)
        authLockUntil = 0L
        try { relaySocket?.close() } catch (_: Throwable) {}
        relaySocket = null
        try { directServer?.close() } catch (_: Throwable) {}
        directServer = null

        captureHandler?.post {
            synchronized(captureLock) { releaseDisplayLocked() }
        }
        try { projection?.stop() } catch (_: Throwable) {}
        projection = null

        val t = captureThread
        captureThread = null
        captureHandler = null
        t?.quitSafely()

        HostState.resetForStop()
        HostState.log("已停止共享")
        try {
            stopForeground(STOP_FOREGROUND_REMOVE)
        } catch (_: Throwable) {
        }
        stopSelf()
    }

    override fun onDestroy() {
        running = false
        viewerReady = false
        sessionSendKey = null
        try { currentSocket?.close() } catch (_: Throwable) {}
        try { relaySocket?.close() } catch (_: Throwable) {}
        try { directServer?.close() } catch (_: Throwable) {}
        captureHandler?.post { synchronized(captureLock) { releaseDisplayLocked() } }
        try { projection?.stop() } catch (_: Throwable) {}
        projection = null
        captureThread?.quitSafely()
        captureThread = null
        captureHandler = null
        HostState.resetForStop()
        super.onDestroy()
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        if (running) {
            // 旋转/尺寸变化：调整现有虚拟屏幕尺寸（Android 14 起不允许对同一授权再次 createVirtualDisplay），稍等系统更新显示参数
            captureHandler?.postDelayed({ setupVirtualDisplay() }, 350)
        }
    }

    // ================= 前台通知 =================
    private fun createNotificationChannel() {
        val channel = NotificationChannel(
            CHANNEL_ID,
            "RemoteFlow 屏幕共享",
            NotificationManager.IMPORTANCE_LOW
        )
        channel.description = "共享本机屏幕时显示的状态通知"
        getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
    }

    private fun startForegroundCompat() {
        val contentIntent = PendingIntent.getActivity(
            this, 2, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val stopIntent = Intent(this, HostService::class.java).setAction(ACTION_STOP)
        val stopPi = PendingIntent.getService(
            this, 1, stopIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val notification: Notification = Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat)
            .setContentTitle("RemoteFlow 正在共享本机屏幕")
            .setContentText("打开应用查看连接码，或点击「停止共享」结束")
            .setOngoing(true)
            .setContentIntent(contentIntent)
            .addAction(
                Notification.Action.Builder(
                    android.R.drawable.ic_menu_close_clear_cancel, "停止共享", stopPi
                ).build()
            )
            .build()
        if (Build.VERSION.SDK_INT >= 29) {
            startForeground(NOTIF_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
        } else {
            startForeground(NOTIF_ID, notification)
        }
    }

    // ================= 屏幕采集 =================
    private fun startCaptureThread() {
        val t = HandlerThread("rf-capture")
        t.start()
        captureThread = t
        val handler = Handler(t.looper)
        captureHandler = handler
        handler.post { setupVirtualDisplay() }
    }

    private fun currentScreenSize(): Point {
        val wm = getSystemService(WindowManager::class.java)
        return if (Build.VERSION.SDK_INT >= 30) {
            val b = wm.maximumWindowMetrics.bounds
            Point(b.width(), b.height())
        } else {
            val p = Point()
            @Suppress("DEPRECATION")
            wm.defaultDisplay.getRealSize(p)
            p
        }
    }

    private fun setupVirtualDisplay() {
        if (!running) return
        val mp = projection ?: return
        var sizeChanged = false
        synchronized(captureLock) {
            val size = currentScreenSize()
            if (size.x <= 0 || size.y <= 0) return
            if (screenW == size.x && screenH == size.y && virtualDisplay != null) return
            val density = resources.displayMetrics.densityDpi
            val existing = virtualDisplay

            val reader = try {
                ImageReader.newInstance(size.x, size.y, PixelFormat.RGBA_8888, 3)
            } catch (t: Throwable) {
                HostState.log("创建 ImageReader 失败：${t.message}")
                return
            }
            reader.setOnImageAvailableListener({ r -> onImageAvailable(r) }, captureHandler)

            if (existing == null) {
                // 首次：用本次录屏授权创建虚拟屏幕（Android 14 起同一授权只能 createVirtualDisplay 一次）
                val vd = try {
                    mp.createVirtualDisplay(
                        "RemoteFlow", size.x, size.y, density,
                        DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
                        reader.surface, null, captureHandler
                    )
                } catch (t: Throwable) {
                    HostState.log("创建虚拟屏幕失败：${t.message}")
                    null
                }
                if (vd == null) {
                    reader.close()
                    return
                }
                imageReader = reader
                virtualDisplay = vd
            } else {
                // 旋转/尺寸变化：不能重建虚拟屏幕，改为调整尺寸并换到新尺寸的 Surface（Android 14 官方要求）
                val old = imageReader
                try {
                    existing.resize(size.x, size.y, density)
                    existing.setSurface(reader.surface)
                } catch (t: Throwable) {
                    HostState.log("调整虚拟屏幕尺寸失败：${t.message}")
                    reader.close()
                    // 尽量把旧 Surface 换回去，继续按旧尺寸采集
                    try { old?.surface?.let { existing.setSurface(it) } } catch (_: Throwable) {}
                    return
                }
                imageReader = reader
                try { old?.setOnImageAvailableListener(null, null) } catch (_: Throwable) {}
                try { old?.close() } catch (_: Throwable) {}
            }
            screenW = size.x
            screenH = size.y
            sizeChanged = true
            HostState.log("屏幕采集 ${size.x}x${size.y}")
        }
        if (sizeChanged && viewerReady) {
            sendFrame(MsgType.SCREEN_INFO, Proto.screenInfo(screenW, screenH))
        }
    }

    private fun releaseDisplayLocked() {
        try { virtualDisplay?.release() } catch (_: Throwable) {}
        virtualDisplay = null
        try { imageReader?.setOnImageAvailableListener(null, null) } catch (_: Throwable) {}
        try { imageReader?.close() } catch (_: Throwable) {}
        imageReader = null
    }

    private fun onImageAvailable(reader: ImageReader) {
        val image: Image? = try {
            reader.acquireLatestImage()
        } catch (_: Throwable) {
            null
        }
        if (image == null) return
        try {
            if (!running || !viewerReady) return
            val now = SystemClock.elapsedRealtime()
            if (now - lastFrameSent < FRAME_INTERVAL_MS) return
            // 以实际图像尺寸为准：旋转后新尺寸的 ImageReader 可能先于 screenW/screenH 更新，按图像自身尺寸取不会错位
            val w = image.width
            val h = image.height
            if (w <= 0 || h <= 0) return

            var src: Bitmap? = null
            var out: Bitmap? = null
            try {
                src = imageToBitmap(image, w, h)
                var outW = w
                var outH = h
                if (w > MAX_WIDTH) {
                    outW = MAX_WIDTH
                    outH = max(2, h * MAX_WIDTH / w)
                }
                out = if (outW != w) Bitmap.createScaledBitmap(src, outW, outH, true) else src
                val baos = ByteArrayOutputStream(128 * 1024)
                if (!out.compress(Bitmap.CompressFormat.JPEG, JPEG_QUALITY, baos)) return
                val jpeg = baos.toByteArray()
                lastFrameSent = now
                sendFrame(MsgType.VIDEO_FRAME, Proto.videoFrame(out.width, out.height, jpeg))
            } catch (_: Throwable) {
                // 忽略单帧编码/发送错误
            } finally {
                if (out != null && out !== src) out.recycle()
                src?.recycle()
            }
        } finally {
            try { image.close() } catch (_: Throwable) {}
        }
    }

    private fun imageToBitmap(image: Image, width: Int, height: Int): Bitmap {
        val plane = image.planes[0]
        val buffer = plane.buffer
        buffer.rewind()
        val pixelStride = plane.pixelStride
        val rowStride = plane.rowStride
        val rowPadding = rowStride - pixelStride * width
        val bmpWidth = width + (if (pixelStride > 0) rowPadding / pixelStride else 0)
        val bmp = Bitmap.createBitmap(bmpWidth, height, Bitmap.Config.ARGB_8888)
        bmp.copyPixelsFromBuffer(buffer)
        if (bmpWidth != width) {
            val cropped = Bitmap.createBitmap(bmp, 0, 0, width, height)
            bmp.recycle()
            return cropped
        }
        return bmp
    }

    // ================= 中继连接（自动重连） =================
    private fun networkLoop() {
        while (running) {
            var socket: Socket? = null
            try {
                HostState.relayStatus = "正在连接中继…"
                socket = Net.connectTcp(relayHost, relayPort, 5000)
                relaySocket = socket
                val code = Net.relayRegister(socket)
                if (!running) break
                HostState.code = code
                HostState.relayStatus = "已连接中继 $relayHost:$relayPort"
                HostState.sessionStatus = "等待控制端输入连接码"
                HostState.log("已连接中继，本机连接码：$code")
                serveConnection(socket, "中继")
            } catch (t: Throwable) {
                if (running) HostState.log("中继连接失败：${t.message ?: t.javaClass.simpleName}")
            } finally {
                if (relaySocket === socket) relaySocket = null
                try { socket?.close() } catch (_: Throwable) {}
                if (running) {
                    HostState.code = ""
                    HostState.relayStatus = "中继未连接，3 秒后重试"
                }
            }
            if (!running) break
            try {
                Thread.sleep(3000)
            } catch (_: InterruptedException) {
                break
            }
        }
    }

    // ================= 局域网直连监听 =================
    private fun directLoop() {
        while (running) {
            var server: ServerSocket? = null
            try {
                server = ServerSocket(directPort)
                directServer = server
                HostState.directStatus = "${Net.localIpv4()}:$directPort"
                HostState.log("局域网直连监听 ${HostState.directStatus}")
                while (running) {
                    val client = server.accept()
                    client.tcpNoDelay = true
                    Thread({ serveConnection(client, "直连") }, "rf-direct-client").start()
                }
            } catch (t: Throwable) {
                if (running) {
                    HostState.log("直连监听失败：${t.message ?: t.javaClass.simpleName}")
                    try {
                        Thread.sleep(3000)
                    } catch (_: InterruptedException) {
                        break
                    }
                }
            } finally {
                if (directServer === server) directServer = null
                try { server?.close() } catch (_: Throwable) {}
                if (running) HostState.directStatus = ""
            }
        }
    }

    // ================= 单条控制端连接 =================
    private fun serveConnection(socket: Socket, channel: String) {
        val input: InputStream
        val out: OutputStream
        try {
            input = socket.getInputStream()
            out = socket.getOutputStream()
        } catch (_: Throwable) {
            try { socket.close() } catch (_: Throwable) {}
            return
        }

        var recvKey: ByteArray? = null    // 控制端→被控端方向（本端解密用）
        var sendKey: ByteArray? = null    // 被控端→控制端方向（本端加密用）
        var pending: PendingAuth? = null
        var lastActivity = SystemClock.elapsedRealtime()

        try {
            while (running) {
                socket.soTimeout = 1500
                val raw: Frame? = try {
                    Proto.readFrame(input)
                } catch (_: SocketTimeoutException) {
                    if (recvKey != null && SystemClock.elapsedRealtime() - lastActivity > HEARTBEAT_TIMEOUT_MS) {
                        HostState.log("$channel 控制端心跳超时，结束会话")
                        break
                    }
                    continue
                } catch (_: IOException) {
                    break
                }
                if (raw == null) break
                lastActivity = SystemClock.elapsedRealtime()

                // 鉴权通过后双向全部是 AES-GCM 密文。唯一例外：收到明文 AUTH「打招呼」帧，
                // 说明中继在同一条管道上配对了一位新的控制端（旧控制端已断开）→ 结束旧会话重新握手。
                // 攻击者伪造 hello 最多只能打断会话（原本就能断网），拿不到密码，也解不开、改不了任何密文。
                var frame = raw
                val rk = recvKey
                if (rk != null) {
                    if (raw.type == MsgType.AUTH) {
                        if (!isAuthHello(raw.payload)) break
                        endSession(socket, channel)
                        recvKey = null
                        sendKey = null
                        pending = null
                    } else {
                        val plain = Crypto.open(rk, raw.type, raw.payload)
                        if (plain == null) {
                            HostState.log("$channel 收到无法校验的数据，已断开（可能被篡改）")
                            break
                        }
                        frame = Frame(raw.type, plain)
                    }
                }

                when (frame.type) {
                    MsgType.AUTH -> {
                        val outcome = handleAuth(socket, out, frame.payload, channel, pending)
                        pending = outcome.pending
                        when (outcome.action) {
                            AUTH_OK -> {
                                recvKey = outcome.recvKey
                                sendKey = outcome.sendKey
                            }
                            AUTH_CLOSE -> break
                            else -> {
                                // 被拒绝（已有会话 / 密码错误 / 协议错误），继续等待正确的握手
                            }
                        }
                    }

                    MsgType.PING -> {
                        val sk = sendKey
                        if (sk != null) {
                            try {
                                sendFrameOn(out, MsgType.PONG, Crypto.seal(sk, MsgType.PONG, frame.payload))
                            } catch (_: Throwable) {
                            }
                        }
                    }

                    else -> {
                        val isCurrent = synchronized(sessionLock) { currentSocket === socket }
                        if (recvKey != null && isCurrent) handleInput(frame)
                    }
                }
            }
        } catch (_: Throwable) {
            // 连接异常，统一走清理
        } finally {
            endSession(socket, channel)
            try { socket.close() } catch (_: Throwable) {}
        }
    }

    /** 是否是明文 AUTH 里的 hello（带 nonce、不带 proof） */
    private fun isAuthHello(payload: ByteArray): Boolean {
        return try {
            val json = JSONObject(String(payload, Charsets.UTF_8))
            json.optString("nonce").isNotEmpty() && json.optString("proof").isEmpty()
        } catch (_: Throwable) {
            false
        }
    }

    /**
     * 协议 v2 握手：
     *   控制端 → AUTH{v:2, nonce}            打招呼
     *   被控端 → CHALLENGE{v:2, salt, nonce} 下发随机盐 + 随机数（每次握手都重新随机）
     *   控制端 → AUTH{v:2, proof}            用密码派生密钥算出的暗号，证明知道密码（密码本身不上线）
     *   被控端 → AUTH_RESULT{ok, …, proof}   暗号验证通过后回自己的暗号，让控制端也确认被控端身份
     */
    private fun handleAuth(socket: Socket, out: OutputStream, payload: ByteArray, channel: String, pendingIn: PendingAuth?): AuthOutcome {
        var nonceB64 = ""
        var proofB64 = ""
        try {
            val json = JSONObject(String(payload, Charsets.UTF_8))
            nonceB64 = json.optString("nonce")
            proofB64 = json.optString("proof")
        } catch (_: Throwable) {
        }

        // ---- 第 1 步：hello → 下发 CHALLENGE ----
        if (proofB64.isEmpty() && nonceB64.isNotEmpty()) {
            val viewerNonce = Crypto.fromB64(nonceB64)
            if (viewerNonce.size < 8 || viewerNonce.size > 64) {
                replyAuthResult(out, false, "协议错误")
                return AuthOutcome(AUTH_CLOSE, null, null, null)
            }
            val pending = PendingAuth(viewerNonce, Crypto.randomBytes(Crypto.SALT_SIZE), Crypto.randomBytes(16))
            try {
                sendFrameOn(out, MsgType.CHALLENGE, Proto.challenge(Crypto.b64(pending.salt), Crypto.b64(pending.hostNonce)))
            } catch (_: Throwable) {
                return AuthOutcome(AUTH_CLOSE, null, null, null)
            }
            return AuthOutcome(AUTH_REJECT, pending, null, null)
        }

        // ---- 第 3 步：验证暗号 ----
        if (proofB64.isEmpty()) {
            replyAuthResult(out, false, "协议错误")
            return AuthOutcome(AUTH_CLOSE, null, null, null)
        }

        if (SystemClock.elapsedRealtime() < authLockUntil) {
            replyAuthResult(out, false, "尝试过于频繁，请稍后再试")
            HostState.log("$channel 鉴权锁定中，拒绝本次尝试")
            return AuthOutcome(AUTH_CLOSE, null, null, null)
        }

        val p = pendingIn
        if (p == null) {
            replyAuthResult(out, false, "协议错误")
            return AuthOutcome(AUTH_CLOSE, null, null, null)
        }

        val expectedPwd = synchronized(passwordLock) { password }
        val master = Crypto.deriveMasterKey(expectedPwd, p.salt)
        val expectedProof = Crypto.proof(master, "viewer", p.viewerNonce, p.hostNonce)
        if (!Crypto.sameBytes(expectedProof, Crypto.fromB64(proofB64))) {
            val fails = failCount.incrementAndGet()
            val locked = fails >= MAX_AUTH_FAILURES
            if (locked) {
                authLockUntil = SystemClock.elapsedRealtime() + AUTH_LOCKOUT_MS
                failCount.set(0)
                HostState.log("密码连续错误 $fails 次，${AUTH_LOCKOUT_MS / 1000} 秒内暂停鉴权")
            }
            replyAuthResult(out, false, "密码错误")
            HostState.log("$channel 控制端密码错误（第 $fails 次）")
            try { Thread.sleep(min(1000L, 200L * fails)) } catch (_: InterruptedException) {}
            return AuthOutcome(if (locked) AUTH_CLOSE else AUTH_REJECT, null, null, null)
        }

        // 密码正确：同一时刻只允许一个控制端
        synchronized(sessionLock) {
            val cur = currentSocket
            if (cur != null && cur !== socket) {
                try {
                    sendFrameOn(out, MsgType.AUTH_RESULT, Proto.authResult(false, "该设备已有控制端正在连接", 0, 0, ""))
                } catch (_: Throwable) {
                }
                HostState.log("$channel 控制端被拒绝：已有控制端连接")
                return AuthOutcome(AUTH_REJECT, null, null, null)
            }
            // 首次接入，或同一连接上来了新控制端（原控制端已离开）
            currentSocket = socket
            currentOut = out
            // 先保持 viewerReady=false，确保明文 AUTH_RESULT(true) 是控制端收到的最后一帧、之后全是密文
            viewerReady = false
        }

        val kC2H = Crypto.deriveC2H(master)
        val kH2C = Crypto.deriveH2C(master)
        val hostProof = Crypto.proof(master, "host", p.viewerNonce, p.hostNonce)
        failCount.set(0)
        authLockUntil = 0L
        lastFrameSent = 0
        synchronized(sessionLock) {
            if (currentSocket === socket) sessionSendKey = kH2C
        }
        resetGestureState()

        val w = screenW
        val h = screenH
        try {
            sendFrameOn(out, MsgType.AUTH_RESULT, Proto.authResult(true, "", w, h, HostState.deviceName(), Crypto.b64(hostProof)))
        } catch (_: Throwable) {
        }
        synchronized(sessionLock) {
            if (currentSocket === socket) viewerReady = true
        }
        HostState.sessionStatus = "控制端已连接（$channel）"
        HostState.log("控制端已接入（$channel，端到端加密已启用）")
        return AuthOutcome(AUTH_OK, null, kC2H, kH2C)
    }

    private fun replyAuthResult(out: OutputStream, ok: Boolean, reason: String) {
        try {
            sendFrameOn(out, MsgType.AUTH_RESULT, Proto.authResult(ok, reason, 0, 0, ""))
        } catch (_: Throwable) {
        }
    }

    private fun endSession(socket: Socket, channel: String) {
        var ended = false
        synchronized(sessionLock) {
            if (currentSocket === socket) {
                currentSocket = null
                currentOut = null
                sessionSendKey = null
                ended = viewerReady
                viewerReady = false
            }
        }
        // 注意：失败计数不在这里清零（服务级全局状态，重连不能绕过锁定）
        resetGestureState()
        if (ended) {
            HostState.log("控制端已断开（$channel）")
            HostState.sessionStatus = if (HostState.running) "等待控制端连接" else "未启动"
        }
    }

    private fun sendFrame(type: Int, payload: ByteArray) {
        val key = sessionSendKey ?: return
        val out = currentOut ?: return
        try {
            sendFrameOn(out, type, Crypto.seal(key, type, payload))
        } catch (_: Throwable) {
        }
    }

    private fun sendFrameOn(out: OutputStream, type: Int, payload: ByteArray) {
        synchronized(sendLock) { Proto.writeFrame(out, type, payload) }
    }

    // ================= 输入事件 =================
    /**
     * 无障碍服务不可用时的日志（5 秒内只记一次，避免每次点按刷屏）。
     * 区分“没开”与“开关开着但服务已掉线”：后者在 ColorOS 无障碍列表里常见“此服务出现故障”，
     * 需要用户到系统设置把 RemoteFlow 的开关关掉再打开，服务才会重新绑定。
     */
    private fun logAccessibilityUnavailable(what: String) {
        val now = SystemClock.elapsedRealtime()
        if (now - lastAccessibilityLogAt < 5000L) return
        lastAccessibilityLogAt = now
        if (RemoteAccessibilityService.isEnabled(this)) {
            HostState.log("无障碍服务已掉线（系统无障碍列表可能显示“出现故障”），无法$what：请到系统无障碍设置把 RemoteFlow 远程控制 的开关关掉再打开")
        } else {
            HostState.log("无障碍服务未开启，无法$what")
        }
    }

    private fun handleInput(frame: Frame) {
        val p = frame.payload
        when (frame.type) {
            MsgType.TOUCH -> {
                if (p.size >= 5) {
                    handleTouch(p[0].toInt() and 0xFF, Proto.readU16(p, 1), Proto.readU16(p, 3))
                }
            }

            MsgType.MOUSE_BUTTON -> {
                if (p.size >= 6) {
                    val button = p[0].toInt() and 0xFF
                    val down = p[1].toInt() != 0
                    if (button == 0) {
                        handleMouseButton(down, Proto.readU16(p, 2), Proto.readU16(p, 4))
                    }
                }
            }

            MsgType.MOUSE_MOVE -> {
                if (p.size >= 4) {
                    handleMouseMove(Proto.readU16(p, 0), Proto.readU16(p, 2))
                }
            }

            MsgType.MOUSE_WHEEL -> {
                if (p.size >= 6) handleWheel(Proto.readI16(p, 0))
            }

            MsgType.TEXT_INPUT -> {
                val text = String(p, Charsets.UTF_8)
                if (text.isNotEmpty()) {
                    val svc = RemoteAccessibilityService.instance
                    if (svc == null) logAccessibilityUnavailable("输入文字")
                    else mainHandler.post { svc.inputText(text) }
                }
            }

            MsgType.KEY_EVENT -> {
                if (p.size >= 5) {
                    val vk = Proto.readU16(p, 0)
                    val down = (p[4].toInt() and 1) != 0
                    if (vk == 0x08 && down) {
                        val svc = RemoteAccessibilityService.instance
                        if (svc == null) logAccessibilityUnavailable("删除文字")
                        else mainHandler.post { svc.deleteBack() }
                    }
                }
            }

            MsgType.NAV_ACTION -> {
                if (p.isNotEmpty()) {
                    val action = when (p[0].toInt() and 0xFF) {
                        0 -> AccessibilityService.GLOBAL_ACTION_BACK
                        1 -> AccessibilityService.GLOBAL_ACTION_HOME
                        2 -> AccessibilityService.GLOBAL_ACTION_RECENTS
                        else -> -1
                    }
                    if (action >= 0) {
                        val svc = RemoteAccessibilityService.instance
                        if (svc == null) logAccessibilityUnavailable("执行导航键")
                        else mainHandler.post { svc.globalAction(action) }
                    }
                }
            }
        }
    }

    private fun normToX(nx: Int): Float = nx.coerceIn(0, 65535) * screenW / 65535f

    private fun normToY(ny: Int): Float = ny.coerceIn(0, 65535) * screenH / 65535f

    private fun handleTouch(action: Int, nx: Int, ny: Int) {
        if (screenW <= 0 || screenH <= 0) return
        val x = normToX(nx)
        val y = normToY(ny)
        synchronized(inputLock) {
            when (action) {
                0 -> beginGesture(x, y)
                1 -> moveGesture(x, y)
                2 -> endGesture(x, y)
            }
        }
    }

    private fun handleMouseButton(down: Boolean, nx: Int, ny: Int) {
        if (screenW <= 0 || screenH <= 0) return
        val x = normToX(nx)
        val y = normToY(ny)
        synchronized(inputLock) {
            if (down) {
                beginGesture(x, y)
                mouseDown = true
            } else {
                val had = mouseDown
                mouseDown = false
                if (had) endGesture(x, y)
            }
        }
    }

    private fun handleMouseMove(nx: Int, ny: Int) {
        if (screenW <= 0 || screenH <= 0) return
        val x = normToX(nx)
        val y = normToY(ny)
        synchronized(inputLock) {
            if (mouseDown) moveGesture(x, y)
        }
    }

    private fun beginGesture(x: Float, y: Float) {
        gesturePath = Path().apply { moveTo(x, y) }
        gestureStart = SystemClock.elapsedRealtime()
        gestureStartX = x
        gestureStartY = y
        gestureMoved = false
    }

    private fun moveGesture(x: Float, y: Float) {
        val path = gesturePath ?: return
        path.lineTo(x, y)
        if (!gestureMoved) {
            val slop = 14f * resources.displayMetrics.density
            if (hypot((x - gestureStartX).toDouble(), (y - gestureStartY).toDouble()) > slop) {
                gestureMoved = true
            }
        }
    }

    private fun endGesture(x: Float, y: Float) {
        val path = gesturePath ?: return
        path.lineTo(x, y)
        gesturePath = null
        gestureMoved = false
        mouseDown = false

        val svc = RemoteAccessibilityService.instance
        if (svc == null) {
            logAccessibilityUnavailable("注入手势")
            return
        }
        val elapsed = SystemClock.elapsedRealtime() - gestureStart
        if (!gestureMoved && elapsed < 450) {
            mainHandler.post { svc.tap(x, y) }
        } else {
            val duration = elapsed.coerceIn(60L, 2500L)
            val copy = Path(path)
            mainHandler.post { svc.stroke(copy, duration) }
        }
    }

    private fun handleWheel(delta: Int) {
        if (delta == 0 || screenW <= 0 || screenH <= 0) return
        val svc = RemoteAccessibilityService.instance
        if (svc == null) {
            logAccessibilityUnavailable("注入滚轮")
            return
        }
        val cx = screenW / 2f
        val steps = min(abs(delta), 3)
        val path = Path()
        if (delta > 0) {
            // 滚轮向上 = 页面向下滚动 = 手指从上往下滑
            path.moveTo(cx, screenH * 0.40f)
            path.lineTo(cx, screenH * 0.60f)
        } else {
            path.moveTo(cx, screenH * 0.60f)
            path.lineTo(cx, screenH * 0.40f)
        }
        mainHandler.post { svc.stroke(path, 200L * steps) }
    }

    private fun resetGestureState() {
        synchronized(inputLock) {
            gesturePath = null
            gestureMoved = false
            mouseDown = false
        }
    }
}