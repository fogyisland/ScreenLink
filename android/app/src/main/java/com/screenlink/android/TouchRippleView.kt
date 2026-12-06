package com.screenlink.android

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.view.View

/**
 * 触摸反馈涟漪。
 *
 * 远程控制时最不放心的一点是"我点了，到底有没有生效"。
 * Windows 上有鼠标指针做反馈，平板这边什么都没有 → 只能靠**画面本身的变化**
 * 来判断，延迟一长就很难受。
 *
 * 所以在触摸点画一个短暂的扩散圆环：
 *   * 蓝色 = 普通点击
 *   * 橙色 = 右键（长按）
 *
 * 它是一个盖在 SurfaceView 上面的透明 View（SurfaceView 是独立图层，
 * 画在它上面才能看见）。自身**不吃触摸事件**，事件照旧传给视频区域。
 */
class TouchRippleView(context: Context) : View(context) {

    private class Ripple(val x: Float, val y: Float, val start: Long, val rightClick: Boolean)

    private val ripples = ArrayList<Ripple>()
    private val paint = Paint(Paint.ANTI_ALIAS_FLAG)

    init {
        // 不吃触摸、不参与无障碍 —— 只是画个圈
        isClickable = false
        isFocusable = false
        importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_NO
        setWillNotDraw(false)
    }

    /** 在 (x, y) 处显示一个涟漪。 */
    fun showRipple(x: Float, y: Float, rightClick: Boolean = false) {
        if (ripples.size > 16) ripples.removeAt(0)
        ripples.add(Ripple(x, y, System.currentTimeMillis(), rightClick))
        postInvalidateOnAnimation()
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val now = System.currentTimeMillis()
        var alive = false

        val it = ripples.iterator()
        while (it.hasNext()) {
            val r = it.next()
            val age = now - r.start
            if (age >= RIPPLE_MS) {
                it.remove()
                continue
            }
            alive = true

            val t = age.toFloat() / RIPPLE_MS
            val radius = 8f + 44f * t
            val alpha = ((1f - t) * 190f).toInt().coerceIn(0, 255)

            paint.style = Paint.Style.STROKE
            paint.strokeWidth = 3f
            paint.color = if (r.rightClick) Color.argb(alpha, 255, 170, 80)
                          else Color.argb(alpha, 120, 200, 255)
            canvas.drawCircle(r.x, r.y, radius, paint)

            // 中心的小实心点
            paint.style = Paint.Style.FILL
            paint.color = if (r.rightClick) Color.argb(alpha, 255, 190, 120)
                          else Color.argb(alpha, 160, 220, 255)
            canvas.drawCircle(r.x, r.y, 6f * (1f - t) + 2f, paint)
        }

        if (alive) postInvalidateOnAnimation()
    }

    private companion object {
        /** 涟漪存活时间（毫秒）。 */
        const val RIPPLE_MS = 450L
    }
}
