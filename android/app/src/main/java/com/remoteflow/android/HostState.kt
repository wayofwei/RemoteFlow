package com.remoteflow.android

import android.os.Build
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/** 被控状态（进程内单例），MainActivity 通过定时轮询刷新界面。 */
object HostState {
    @Volatile var running: Boolean = false
    @Volatile var relayStatus: String = "未启动"
    @Volatile var code: String = ""
    @Volatile var directStatus: String = ""
    @Volatile var sessionStatus: String = "未启动"

    private val logs = ArrayDeque<String>()
    private val timeFmt = SimpleDateFormat("HH:mm:ss", Locale.getDefault())

    fun log(message: String) {
        val line = "[${timeFmt.format(Date())}] $message"
        synchronized(logs) {
            logs.addLast(line)
            while (logs.size > 200) logs.removeFirst()
        }
    }

    fun pollLogs(): List<String> {
        synchronized(logs) {
            if (logs.isEmpty()) return emptyList()
            val list = logs.toList()
            logs.clear()
            return list
        }
    }

    fun resetForStart() {
        running = true
        relayStatus = "正在连接中继…"
        code = ""
        directStatus = ""
        sessionStatus = "等待控制端连接"
    }

    fun resetForStop() {
        running = false
        relayStatus = "未启动"
        code = ""
        directStatus = ""
        sessionStatus = "未启动"
    }

    fun deviceName(): String {
        val name = Build.MODEL
        return if (name.isNullOrBlank()) "Android" else name
    }
}