package com.remoteflow.android

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import android.util.AttributeSet
import android.view.MotionEvent
import android.view.View
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * 控制端画面显示控件：等比缩放居中显示最新一帧；把触摸位置换算为 0..65535 归一化坐标回调。
 */
class RemoteCanvasView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : View(context, attrs) {

    private var bitmap: Bitmap? = null
    private var hint: String = "正在连接…"
    private val drawRect = RectF()
    private val bitmapPaint = Paint(Paint.FILTER_BITMAP_FLAG or Paint.ANTI_ALIAS_FLAG)
    private val bgPaint = Paint().apply { color = Color.rgb(11, 18, 32) }
    private val textPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.rgb(148, 163, 184)
        textSize = 16f * resources.displayMetrics.scaledDensity
        textAlign = Paint.Align.CENTER
    }

    /** 是否已连接（未连接时不响应触摸） */
    @Volatile
    var connected: Boolean = false

    /** 触摸回调：action 0=按下 1=移动 2=抬起；nx/ny 为 0..65535 归一化坐标 */
    var onTouchAction: ((action: Int, nx: Int, ny: Int) -> Unit)? = null

    /** 在 UI 线程调用：替换当前帧并回收旧帧 */
    fun setFrameNow(frame: Bitmap) {
        val old = bitmap
        bitmap = frame
        hint = ""
        old?.recycle()
        invalidate()
    }

    /** 在 UI 线程调用：清空画面并显示提示 */
    fun clearFrame(hintText: String) {
        val old = bitmap
        bitmap = null
        hint = hintText
        old?.recycle()
        invalidate()
    }

    override fun onDraw(canvas: Canvas) {
        canvas.drawRect(0f, 0f, width.toFloat(), height.toFloat(), bgPaint)
        val bmp = bitmap
        if (bmp == null || bmp.isRecycled) {
            if (hint.isNotEmpty() && width > 0 && height > 0) {
                canvas.drawText(hint, width / 2f, height / 2f, textPaint)
            }
            return
        }
        computeDrawRect(bmp)
        if (!drawRect.isEmpty) {
            canvas.drawBitmap(bmp, null, drawRect, bitmapPaint)
        }
    }

    private fun computeDrawRect(bmp: Bitmap) {
        if (width <= 0 || height <= 0 || bmp.width <= 0 || bmp.height <= 0) {
            drawRect.setEmpty()
            return
        }
        val scale = min(width.toFloat() / bmp.width, height.toFloat() / bmp.height)
        val w = bmp.width * scale
        val h = bmp.height * scale
        val left = (width - w) / 2f
        val top = (height - h) / 2f
        drawRect.set(left, top, left + w, top + h)
    }

    private fun mapTouch(x: Float, y: Float): Pair<Int, Int> {
        if (drawRect.width() <= 0f || drawRect.height() <= 0f) return Pair(0, 0)
        val fx = ((x - drawRect.left) / drawRect.width()).coerceIn(0f, 1f)
        val fy = ((y - drawRect.top) / drawRect.height()).coerceIn(0f, 1f)
        return Pair((fx * 65535f).roundToInt(), (fy * 65535f).roundToInt())
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        val bmp = bitmap
        if (!connected || bmp == null || bmp.isRecycled) return false
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                parent?.requestDisallowInterceptTouchEvent(true)
                val (nx, ny) = mapTouch(event.x, event.y)
                onTouchAction?.invoke(0, nx, ny)
            }

            MotionEvent.ACTION_MOVE -> {
                val (nx, ny) = mapTouch(event.x, event.y)
                onTouchAction?.invoke(1, nx, ny)
            }

            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                val (nx, ny) = mapTouch(event.x, event.y)
                onTouchAction?.invoke(2, nx, ny)
                parent?.requestDisallowInterceptTouchEvent(false)
            }
        }
        return true
    }
}