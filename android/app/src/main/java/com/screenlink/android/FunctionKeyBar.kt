package com.screenlink.android

import android.content.Context
import android.graphics.Color
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.view.HapticFeedbackConstants
import android.view.View
import android.widget.Button
import android.widget.LinearLayout

/**
 * 软键盘的功能键行。
 *
 * 为什么需要它：
 *   手机/平板的**系统输入法**只有字母、数字、符号 —— 没有 Tab、Esc、方向键、
 *   F1~F12、Home/End/PgUp/PgDn。这些键在 Windows 上非常常用：
 *   * Tab —— 在对话框里跳字段、Win+R 里补全路径
 *   * Esc —— 关掉窗口/菜单
 *   * 方向键 —— 表格里移动、文本框里移动光标
 *   * F1 —— Windows 的帮助
 *   * Ctrl/Alt/Win —— 组合键（复制、切换窗口）
 *
 * 所以在画面下面加一排按钮，点了直接以 KEY_EVENT 发给 Windows。
 *
 * 三个交互细节：
 *   1. **粘滞修饰键**：点 Ctrl 只是"待命"，下一个按键会带上 Ctrl，然后自动复位
 *      （按钮会变亮，用户看得见当前状态）；
 *   2. **长按连发**：方向键/退格这类键按住要能连续发（Windows 里就是连续的
 *      KEYDOWN/KEYUP），否则只能一下一下点；
 *   3. **按下即发光**：给一点触觉+视觉反馈，确认点到了。
 */
class FunctionKeyBar(context: Context) : LinearLayout(context) {

    /** 点一个普通键（Tab/Esc/方向键…）。参数：虚拟键码。 */
    var onKey: ((vk: Int) -> Unit)? = null

    /** 点一个修饰键（Ctrl/Alt/Shift/Win）。参数：对应的 MOD_* 位。 */
    var onModifier: ((bit: Int) -> Unit)? = null

    /** 当前待命的修饰键位掩码。 */
    var pendingModifiers: Int = 0
        private set

    /**
     * 连发用的 Handler（**整个栏共用一个**）。
     *
     * 栏被隐藏/移除时用它 `removeCallbacksAndMessages(null)` 一次性停掉所有连发。
     */
    private var repeatHandler: Handler? = null

    private val modifierButtons = HashMap<Int, Button>()

    init {
        orientation = HORIZONTAL
        setBackgroundColor(0xE6121418.toInt())
        // 让这一行能横向滑动（按键多，屏幕窄）
        isHorizontalScrollBarEnabled = false
        val pad = dp(4f)
        setPadding(pad, dp(2f), pad, dp(2f))
    }

    /** 往这一排里加一个普通功能键。 */
    fun addKey(label: String, vk: Int) {
        val b = makeButton(label)
        // ⚠️ **绝对不要再挂 OnClickListener**。
        //    enableRepeat 在 ACTION_DOWN 时已经发了一次键；
        //    如果还挂着 OnClickListener，ACTION_UP → performClick() 会**再发一次** ——
        //    表现就是"点一下 Tab，Windows 上跳两个字段"（实测日志里
        //    「功能键 vk=0x9」7 毫秒内连着出现两次）。
        //    按键统一由 enableRepeat 的触摸监听器负责（按下即发，和真键盘一致）。
        enableRepeat(b) { onKey?.invoke(vk) }
        addView(b)
    }

    /** 往这一排里加一个修饰键（点一下切换待命状态）。 */
    fun addModifier(label: String, bit: Int) {
        val b = makeButton(label)
        b.setOnClickListener {
            pendingModifiers = pendingModifiers xor bit
            refreshModifierButtons()
            onModifier?.invoke(bit)
        }
        modifierButtons[bit] = b
        addView(b)
    }

    /** 当前待命的修饰键（发下一个键时用上，然后清空）。 */
    fun takeModifiers(): Int {
        val m = pendingModifiers
        if (m != 0) {
            pendingModifiers = 0
            refreshModifierButtons()
        }
        return m
    }

    private fun refreshModifierButtons() {
        for ((bit, b) in modifierButtons) {
            b.setBackgroundColor(if (pendingModifiers and bit != 0) 0xFF2F7AD6.toInt() else 0xFF262A31.toInt())
            b.setTextColor(if (pendingModifiers and bit != 0) Color.WHITE else 0xFFDCE0E8.toInt())
        }
    }

    private fun makeButton(label: String): Button {
        val b = Button(context)
        b.text = label
        b.setTextColor(0xFFDCE0E8.toInt())
        b.setBackgroundColor(0xFF262A31.toInt())
        b.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11.5f)
        b.minWidth = 0
        b.minHeight = 0
        b.setPadding(dp(9f), 0, dp(9f), 0)
        b.layoutParams = LayoutParams(LayoutParams.WRAP_CONTENT, dp(30f)).also {
            it.marginEnd = dp(4f)
        }
        b.gravity = Gravity.CENTER
        b.isAllCaps = false
        b.setOnTouchListener { v, ev ->
            if (ev.actionMasked == android.view.MotionEvent.ACTION_DOWN) {
                v.performHapticFeedback(HapticFeedbackConstants.VIRTUAL_KEY)
            }
            false
        }
        return b
    }

    /**
     * 长按连发：按住不放就每隔 [REPEAT_INTERVAL] 毫秒发一次。
     *
     * 第一次**立即发**（ACTION_DOWN，和真键盘一样按下去就有反馈），
     * 之后按固定间隔重复 —— 和 Windows 上按住方向键的行为一致。
     *
     * ⚠️ 这个触摸监听器会**覆盖** makeButton 里挂的那个（触觉反馈），
     *    所以这里要自己补上触觉反馈。
     */
    private fun enableRepeat(button: Button, action: () -> Unit) {
        val handler = repeatHandler ?: Handler(Looper.getMainLooper()).also { repeatHandler = it }
        var last = 0L
        var downAt = 0L
        var repeat: Runnable? = null

        button.setOnTouchListener { v, ev ->
            when (ev.actionMasked) {
                android.view.MotionEvent.ACTION_DOWN -> {
                    downAt = System.currentTimeMillis()
                    last = downAt
                    action()
                    v.performHapticFeedback(HapticFeedbackConstants.VIRTUAL_KEY)
                    val r = object : Runnable {
                        override fun run() {
                            // ⚠️ 视图已经不可见（被设成 GONE）就**必须停** ——
                            //    GONE 的 View 不再接收触摸事件 → 收不到 ACTION_UP →
                            //    连发就永远停不下来（Windows 上会一直重复按同一个键，
                            //    而用户已经看不到功能键行了，完全无法察觉或停止）。
                            //
                            //    触发路径：按住功能键 + 另一根手指点顶栏「全屏」→
                            //    applyChrome() 把功能键行设成 GONE。
                            if (!v.isShown || !v.isEnabled) {
                                repeat = null
                                return
                            }
                            val now = System.currentTimeMillis()
                            // 到了连发时机才发；没到就继续等（**一定要继续 post**，
                            // 否则第一次判断差几毫秒，连发就永远启动不了）
                            if (now - downAt > REPEAT_DELAY && now - last >= REPEAT_INTERVAL) {
                                last = now
                                action()
                            }
                            handler.postDelayed(this, REPEAT_INTERVAL)
                        }
                    }
                    repeat = r
                    handler.postDelayed(r, REPEAT_DELAY)
                }
                android.view.MotionEvent.ACTION_UP, android.view.MotionEvent.ACTION_CANCEL -> {
                    repeat?.let { handler.removeCallbacks(it) }
                    repeat = null
                    // 补一次无障碍点击事件（没有 OnClickListener，不会重复发键）
                    if (ev.actionMasked == android.view.MotionEvent.ACTION_UP) v.performClick()
                }
            }
            false
        }
    }

    /**
     * 视图被隐藏时**停掉所有连发**。
     *
     * 覆写 setVisibility 是必须的：GONE 的 View 收不到 ACTION_UP，
     * 连发的 Runnable 就永远留在 Handler 队列里 —— 既会持续往 Windows 注入按键，
     * 又会持有 Activity 的引用导致它无法回收。
     */
    override fun setVisibility(visibility: Int) {
        super.setVisibility(visibility)
        if (visibility != VISIBLE) stopRepeats()
    }

    override fun onDetachedFromWindow() {
        stopRepeats()
        super.onDetachedFromWindow()
    }

    /** 停掉所有正在进行的连发。 */
    private fun stopRepeats() {
        repeatHandler?.removeCallbacksAndMessages(null)
        repeatHandler = null
    }

    private fun dp(v: Float): Int =
        TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, resources.displayMetrics).toInt()

    private companion object {
        /** 按住多久才开始连发（毫秒）。 */
        const val REPEAT_DELAY = 400L
        /** 连发间隔（毫秒）。 */
        const val REPEAT_INTERVAL = 60L
    }
}
