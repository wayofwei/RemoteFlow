package com.remoteflow.android

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.text.Editable
import android.text.TextWatcher
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.TextView
import android.widget.Toast
import java.security.SecureRandom

/**
 * 首页：中继设置、本机被控（申请录屏授权 + 启动前台服务）、控制其他设备。
 */
class MainActivity : Activity() {

    companion object {
        private const val REQ_PROJECTION = 1001
        private const val REQ_NOTIFICATION = 1002
        private const val PREFS = "remote_flow"
        private const val KEY_RELAY = "relay"
        private const val KEY_PASSWORD = "password"
        private const val KEY_DIRECT_PORT = "direct_port"
        private const val DEFAULT_DIRECT_PORT = 9900
    }

    private lateinit var prefs: SharedPreferences
    private lateinit var etRelay: EditText
    private lateinit var etHostPwd: EditText
    private lateinit var etTarget: EditText
    private lateinit var etPwd: EditText
    private lateinit var tvHostStatus: TextView
    private lateinit var tvCode: TextView
    private lateinit var tvAccess: TextView
    private lateinit var tvLog: TextView
    private lateinit var btnStartShare: Button
    private lateinit var btnStopShare: Button

    private val uiHandler = Handler(Looper.getMainLooper())
    private val logBuffer = StringBuilder()
    private var lastRunning = false
    private var lastCode = ""

    private val refreshRunnable = object : Runnable {
        override fun run() {
            refreshUi()
            uiHandler.postDelayed(this, 500)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        prefs = getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        setContentView(R.layout.activity_main)

        etRelay = findViewById(R.id.etRelay)
        etHostPwd = findViewById(R.id.etHostPwd)
        etTarget = findViewById(R.id.etTarget)
        etPwd = findViewById(R.id.etPwd)
        tvHostStatus = findViewById(R.id.tvHostStatus)
        tvCode = findViewById(R.id.tvCode)
        tvAccess = findViewById(R.id.tvAccess)
        tvLog = findViewById(R.id.tvLog)
        btnStartShare = findViewById(R.id.btnStartShare)
        btnStopShare = findViewById(R.id.btnStopShare)

        etRelay.setText(prefs.getString(KEY_RELAY, "") ?: "")
        var pwd = prefs.getString(KEY_PASSWORD, null) ?: ""
        if (pwd.length < 6) {
            pwd = randomPassword()
            prefs.edit().putString(KEY_PASSWORD, pwd).apply()
        }
        etHostPwd.setText(pwd)
        etHostPwd.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {}
            override fun afterTextChanged(s: Editable?) {
                val text = s?.toString()?.trim() ?: return
                if (isValidPassword(text)) {
                    prefs.edit().putString(KEY_PASSWORD, text).apply()
                }
            }
        })

        findViewById<Button>(R.id.btnSaveRelay).setOnClickListener { saveRelay() }
        findViewById<Button>(R.id.btnNewPwd).setOnClickListener {
            val np = randomPassword()
            etHostPwd.setText(np)
            prefs.edit().putString(KEY_PASSWORD, np).apply()
        }
        btnStartShare.setOnClickListener { startShareFlow() }
        btnStopShare.setOnClickListener { stopShare() }
        findViewById<Button>(R.id.btnAccess).setOnClickListener {
            try {
                startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
            } catch (t: Throwable) {
                toast("无法打开无障碍设置：${t.message}")
            }
        }
        findViewById<Button>(R.id.btnConnect).setOnClickListener { connectRemote() }

        if (Build.VERSION.SDK_INT >= 33 &&
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), REQ_NOTIFICATION)
        }
    }

    override fun onResume() {
        super.onResume()
        lastRunning = !HostState.running // 强制刷新按钮状态
        uiHandler.removeCallbacks(refreshRunnable)
        uiHandler.post(refreshRunnable)
    }

    override fun onPause() {
        uiHandler.removeCallbacks(refreshRunnable)
        super.onPause()
    }

    private fun randomPassword(): String {
        // 8 位数字，使用安全随机数（协议 v2 下密码不上线，8 位以上可抵御离线穷举）
        return (10000000 + SecureRandom().nextInt(90000000)).toString()
    }

    /** 密码只允许 6~12 位 ASCII 字母或数字（PBKDF2 跨平台编码一致，且避免中文输入法全角字符） */
    private fun isValidPassword(s: String): Boolean =
        s.length in 6..12 && s.all { it in 'A'..'Z' || it in 'a'..'z' || it in '0'..'9' }

    private fun toast(msg: String) {
        Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
    }

    private fun saveRelay(): Boolean {
        return try {
            val (host, port) = Net.parseHostPort(etRelay.text.toString(), 9800)
            val text = "$host:$port"
            prefs.edit().putString(KEY_RELAY, text).apply()
            etRelay.setText(text)
            toast("中继服务器已保存：$text")
            true
        } catch (t: Throwable) {
            toast("中继服务器格式错误，例如 192.168.1.5:9800")
            false
        }
    }

    private fun startShareFlow() {
        if (HostState.running) return

        val (relayHost, relayPort) = try {
            Net.parseHostPort(etRelay.text.toString(), 9800)
        } catch (t: Throwable) {
            toast("请先填写中继服务器地址，例如 192.168.1.5:9800")
            return
        }
        val pwd = etHostPwd.text.toString().trim()
        if (!isValidPassword(pwd)) {
            toast("连接密码需为 6~12 位字母或数字")
            return
        }
        prefs.edit().putString(KEY_RELAY, "$relayHost:$relayPort").apply()
        prefs.edit().putString(KEY_PASSWORD, pwd).apply()

        if (!RemoteAccessibilityService.isEnabled(this)) {
            AlertDialog.Builder(this)
                .setTitle("需要开启无障碍服务")
                .setMessage("被控端需要通过「RemoteFlow 无障碍服务」注入远程点击、滑动和文字输入。\n\n请点击「去开启」，在系统设置的无障碍列表中找到 RemoteFlow 并打开，然后返回本页面再点击开始共享。")
                .setPositiveButton("去开启") { _, _ ->
                    try {
                        startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
                    } catch (t: Throwable) {
                        toast("无法打开无障碍设置：${t.message}")
                    }
                }
                .setNegativeButton("取消", null)
                .show()
            return
        }

        val mpm = getSystemService(MediaProjectionManager::class.java)
        try {
            startActivityForResult(mpm.createScreenCaptureIntent(), REQ_PROJECTION)
        } catch (t: Throwable) {
            toast("无法发起录屏授权：${t.message}")
        }
    }

    @Deprecated("Activity 原生结果回调")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != REQ_PROJECTION) return
        if (resultCode != RESULT_OK || data == null) {
            toast("已取消屏幕共享授权")
            return
        }

        val (relayHost, relayPort) = try {
            Net.parseHostPort(etRelay.text.toString(), 9800)
        } catch (t: Throwable) {
            toast("中继服务器地址无效")
            return
        }
        val intent = Intent(this, HostService::class.java).apply {
            action = HostService.ACTION_START
            putExtra(HostService.EXTRA_RESULT_CODE, resultCode)
            putExtra(HostService.EXTRA_RESULT_DATA, data)
            putExtra(HostService.EXTRA_RELAY_HOST, relayHost)
            putExtra(HostService.EXTRA_RELAY_PORT, relayPort)
            putExtra(HostService.EXTRA_PASSWORD, etHostPwd.text.toString().trim())
            putExtra(HostService.EXTRA_DIRECT_PORT, prefs.getInt(KEY_DIRECT_PORT, DEFAULT_DIRECT_PORT))
        }
        try {
            startForegroundService(intent)
            toast("已开始共享，连接码生成中…")
        } catch (t: Throwable) {
            toast("启动共享失败：${t.message}")
        }
    }

    private fun stopShare() {
        try {
            startService(Intent(this, HostService::class.java).setAction(HostService.ACTION_STOP))
        } catch (t: Throwable) {
            toast("停止共享失败：${t.message}")
        }
    }

    private fun connectRemote() {
        val target = etTarget.text.toString().trim()
        val pwd = etPwd.text.toString().trim()
        if (target.isEmpty()) {
            toast("请输入 6 位连接码或 IP:端口")
            return
        }
        if (pwd.isEmpty()) {
            toast("请输入连接密码")
            return
        }
        val relay: Pair<String, Int>? = try {
            Net.parseHostPort(etRelay.text.toString(), 9800)
        } catch (_: Throwable) {
            null
        }
        if (Net.isSixDigitCode(target) && relay == null) {
            toast("使用连接码连接前，请先填写中继服务器地址")
            return
        }

        val intent = Intent(this, ControlActivity::class.java).apply {
            putExtra("target", target)
            putExtra("password", pwd)
            if (relay != null) {
                putExtra("relayHost", relay.first)
                putExtra("relayPort", relay.second)
            }
        }
        startActivity(intent)
    }

    private fun refreshUi() {
        val running = HostState.running
        if (running != lastRunning) {
            lastRunning = running
            btnStartShare.visibility = if (running) View.GONE else View.VISIBLE
            btnStopShare.visibility = if (running) View.VISIBLE else View.GONE
        }

        val code = if (running && HostState.code.isNotEmpty()) HostState.code else ""
        if (code != lastCode) {
            lastCode = code
            tvCode.text = if (code.isNotEmpty()) code else "------"
        }

        tvHostStatus.text = when {
            !running -> "状态：未启动"
            HostState.sessionStatus.startsWith("控制端已连接") -> "状态：${HostState.sessionStatus}"
            else -> {
                val direct = if (HostState.directStatus.isNotEmpty()) " · 局域网直连 ${HostState.directStatus}" else ""
                "状态：${HostState.relayStatus}$direct"
            }
        }

        val enabled = RemoteAccessibilityService.isEnabled(this)
        tvAccess.text = if (enabled) "无障碍服务：已开启 ✓" else "无障碍服务：未开启（无法远程点击/输入）"
        tvAccess.setTextColor(if (enabled) 0xFF16A34A.toInt() else 0xFFD97706.toInt())

        val lines = HostState.pollLogs()
        if (lines.isNotEmpty()) {
            for (l in lines) logBuffer.append(l).append('\n')
            if (logBuffer.length > 8000) {
                logBuffer.delete(0, logBuffer.length - 4000)
            }
            tvLog.text = logBuffer.toString()
        }
    }
}