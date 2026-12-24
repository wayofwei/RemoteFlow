package com.remoteflow.android

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.AccessibilityServiceInfo
import android.accessibilityservice.GestureDescription
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.graphics.Path
import android.os.Bundle
import android.provider.Settings
import android.text.TextUtils
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo

/**
 * RemoteFlow 无障碍服务：被控端通过它注入手势、输入文字和执行返回/主页/多任务。
 * 不需要 root。
 */
class RemoteAccessibilityService : AccessibilityService() {

    companion object {
        @Volatile
        var instance: RemoteAccessibilityService? = null

        fun isEnabled(context: Context): Boolean {
            val expected = ComponentName(context, RemoteAccessibilityService::class.java)
            val enabled = try {
                Settings.Secure.getString(
                    context.contentResolver,
                    Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES
                )
            } catch (_: Throwable) {
                null
            } ?: return false
            val splitter = TextUtils.SimpleStringSplitter(':')
            splitter.setString(enabled)
            while (splitter.hasNext()) {
                val name = splitter.next()
                if (name.equals(expected.flattenToString(), ignoreCase = true) ||
                    name.equals(expected.flattenToShortString(), ignoreCase = true)
                ) return true
            }
            return false
        }
    }

    override fun onServiceConnected() {
        super.onServiceConnected()
        instance = this
        try {
            serviceInfo = serviceInfo.apply {
                flags = flags or AccessibilityServiceInfo.FLAG_RETRIEVE_INTERACTIVE_WINDOWS
            }
        } catch (_: Throwable) {
        }
        HostState.log("无障碍服务已连接")
    }

    override fun onUnbind(intent: Intent?): Boolean {
        // 仅当系统在设置里把服务关掉，或服务异常掉线（ColorOS 常显示“此服务出现故障”）时触发。
        // 此时设置里的开关可能仍显示“开启”，但服务已不可用，必须清掉实例避免继续注入失败。
        if (instance === this) instance = null
        HostState.log("无障碍服务已断开（需在系统无障碍设置里关闭再重新打开）")
        return super.onUnbind(intent)
    }

    override fun onDestroy() {
        if (instance === this) instance = null
        super.onDestroy()
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        // 不监听具体事件
    }

    override fun onInterrupt() {
    }

    /** 单点点击 */
    fun tap(x: Float, y: Float) {
        val path = Path().apply { moveTo(x.coerceAtLeast(0f), y.coerceAtLeast(0f)) }
        stroke(path, 60L)
    }

    /** 提交一个完整手势（点击/滑动/拖动） */
    fun stroke(path: Path, durationMs: Long) {
        val duration = durationMs.coerceIn(20L, 3000L)
        try {
            val gesture = GestureDescription.Builder()
                .addStroke(GestureDescription.StrokeDescription(path, 0L, duration))
                .build()
            dispatchGesture(gesture, null, null)
        } catch (t: Throwable) {
            HostState.log("手势注入失败：${t.message}")
        }
    }

    fun swipe(x1: Float, y1: Float, x2: Float, y2: Float, durationMs: Long) {
        val path = Path().apply {
            moveTo(x1, y1)
            lineTo(x2, y2)
        }
        stroke(path, durationMs)
    }

    fun globalAction(action: Int): Boolean {
        return try {
            performGlobalAction(action)
        } catch (_: Throwable) {
            false
        }
    }

    /** 向当前焦点输入框追加文字 */
    fun inputText(text: String): Boolean {
        return try {
            val root = rootInActiveWindow ?: return false
            val node = root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: return false
            if (!node.isEditable) return false
            val existing = node.text?.toString() ?: ""
            val args = Bundle()
            args.putCharSequence(
                AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE,
                existing + text
            )
            node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
        } catch (_: Throwable) {
            false
        }
    }

    /** 删除焦点输入框的最后一个字符 */
    fun deleteBack(): Boolean {
        return try {
            val root = rootInActiveWindow ?: return false
            val node = root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT) ?: return false
            if (!node.isEditable) return false
            val existing = node.text?.toString() ?: ""
            if (existing.isEmpty()) return false
            val args = Bundle()
            args.putCharSequence(
                AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE,
                existing.substring(0, existing.length - 1)
            )
            node.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
        } catch (_: Throwable) {
            false
        }
    }
}