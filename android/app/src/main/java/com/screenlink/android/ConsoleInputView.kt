package com.screenlink.android

import android.content.Context
import android.text.Editable
import android.text.SpannableStringBuilder
import android.text.TextWatcher
import android.util.AttributeSet
import android.view.KeyEvent
import android.view.inputmethod.BaseInputConnection
import android.view.inputmethod.InputConnection
import android.widget.EditText

/**
 * 软键盘输入桥接控件。
 *
 * 问题：软键盘（IME）**不产生按键事件**，它是通过 InputConnection 跟控件通信的：
 *   - 输入字符 → `commitText()`
 *   - 按退格   → `deleteSurroundingText()`（**不会**产生文本变化事件）
 *
 * 所以光靠 TextWatcher 只能拿到"输入的字符"，**退格/删除会丢**。
 *
 * 这里用自定义 InputConnection 把 IME 的所有动作原样转发到 Windows：
 *   - commitText        → 逐字符作为键盘事件发出去
 *   - deleteSurroundingText → 转成 Windows 的 VK_BACK（退格）
 *   - setComposingText  → 忽略（否则会重复发送）
 *
 * 外接/蓝牙键盘走 Activity 的 onKeyDown/onKeyUp，不受这里影响。
 */
class ConsoleInputView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null
) : EditText(context, attrs) {

    /** 字符/按键转发回调（由 Activity 接到服务）。 */
    var onTextToWindows: ((String) -> Unit)? = null
    var onBackspaceToWindows: ((Int) -> Unit)? = null

    /**
     * **中文在哪里组合**：
     *
     * - `true`（默认）= **平板这边组合**：输入法选中的中文通过
     *   `commitText` 送过来，Windows 那边不需要装中文输入法。
     *
     * - `false` = **Windows 那边组合**：只把原始按键（拼音字母）推给 Windows，
     *   由 **Windows 自己的输入法**完成候选和上屏。
     *   好处：Windows 里装什么输入法就用什么（词库、模糊音、自定义短语全在 Windows 那边），
     *   缺点：Windows 必须装了中文输入法。
     */
    var composeLocally: Boolean = true

    /**
     * 原始按键转发（`composeLocally = false` 时用）。
     * 回调收到的是按键事件本身 —— 拼音字母原样推给 Windows。
     */
    var onRawKeyToWindows: ((KeyEvent) -> Unit)? = null

    init {
        // 本地文本没有意义（真正的内容在 Windows 上），不要让它参与输入法逻辑
        isFocusable = true
        isFocusableInTouchMode = true
        // 注意：不要 setShowSoftInputOnFocus(false) —— 那会让软键盘弹不出来
        setSingleLine(true)
        setTextSize(android.util.TypedValue.COMPLEX_UNIT_SP, 1f)
    }

    override fun onCreateInputConnection(outAttrs: android.view.inputmethod.EditorInfo?): InputConnection? {
        super.onCreateInputConnection(outAttrs)
        return BridgeConnection()
    }

    /** 把 IME 的动作转发出去的连接。 */
    private inner class BridgeConnection : BaseInputConnection(this@ConsoleInputView, true) {

        /**
         * ⚠️ **必须写成 `this@ConsoleInputView.placeholderEditable`**！
         *
         * 直接写 `editable` 会解析到**本类继承来的** `getEditable()` ——
         * 而我们正好覆盖了它 → 自己调自己 → 无限递归 →
         * `StackOverflowError` → **点键盘按钮必崩**。
         *
         * （Kotlin 里内部类的成员优先于外部类的同名属性，
         *   而 `BaseInputConnection.getEditable()` 看起来就是个叫 `editable` 的属性。）
         *
         * 所以外部的占位缓冲改名成 `placeholderEditable`，彻底避开这个名字。
         */
        override fun getEditable(): Editable = this@ConsoleInputView.placeholderEditable

        override fun commitText(text: CharSequence?, newCursorPosition: Int): Boolean {
            val s = text?.toString() ?: return true
            return guard("commitText") {
                // 平板组合模式：把输入法选中的中文送出去。
                // Windows 组合模式：**忽略** —— 中文由 Windows 自己的输入法组合。
                if (composeLocally && s.isNotEmpty()) onTextToWindows?.invoke(s)
                // 本地不留内容，避免下次 commitText 把整段再发一遍
                this@ConsoleInputView.placeholderEditable.clear()
                true
            }
        }

        override fun setComposingText(text: CharSequence?, newCursorPosition: Int): Boolean {
            // 预编辑（拼音候选）不发，等 commitText
            return true
        }

        override fun deleteSurroundingText(beforeLength: Int, afterLength: Int): Boolean {
            return guard("deleteSurroundingText") {
                val count = beforeLength + afterLength
                if (count > 0) onBackspaceToWindows?.invoke(count)
                this@ConsoleInputView.placeholderEditable.clear()
                true
            }
        }

        override fun sendKeyEvent(keyEvent: KeyEvent): Boolean {
            // ⚠️ 这里必须**消费掉**（返回 true），不能让视图再收到 ——
            // 否则 Activity 的 dispatchKeyEvent 会把同样的键再转发一遍（重复）。

            if (!composeLocally) {
                // Windows 组合模式：原始按键（拼音）原样推给 Windows，
                // 由 Windows 自己的输入法去组合候选和上屏。
                return guard("sendKeyEvent(raw)") {
                    onRawKeyToWindows?.invoke(keyEvent)
                    true
                }
            }

            // 平板组合模式：字符键一律不转发（中文由 commitText 送出，
            // 否则拼音会先一步发到 Windows，变成 "zhongwen" 而不是 "中文"）；
            // 非字符键（回车/方向键）仅在 ACTION_DOWN 时转发 —— 避免 DOWN+UP 触发两次。
            return guard("sendKeyEvent") {
                if (keyEvent.action != KeyEvent.ACTION_DOWN) return@guard true
                val unicode = keyEvent.unicodeChar
                val isChar = unicode != 0 && unicode != 0xFFFF
                if (!isChar && keyEvent.keyCode != KeyEvent.KEYCODE_DEL) {
                    val vk = com.screenlink.android.protocol.KeyMap.toVk(keyEvent.keyCode)
                    if (vk != 0) onVirtualKeyToWindows?.invoke(vk)
                }
                true
            }
        }

        /**
         * 输入桥接的兜底：**任何异常都不许把 App 打死**。
         *
         * 踩过的坑（2026-12-02）：`getEditable()` 写成了 `editable`，
         * 而 `editable` 解析到了本类继承来的 `getEditable()` ——
         * 自己调自己 → 无限递归 → `StackOverflowError` →
         * **一点键盘按钮 App 就退出**。
         *
         * `StackOverflowError` 是 `Error` 不是 `Exception`，
         * 所以这里 catch `Throwable` 才拦得住。
         */
        private inline fun guard(what: String, block: () -> Boolean): Boolean = try {
            block()
        } catch (t: Throwable) {
            android.util.Log.e("ConsoleInputView", "$what 出错（已忽略）: $t")
            true
        }
    }

    /** 虚拟键码转发回调（回车/方向键等）。 */
    var onVirtualKeyToWindows: ((Int) -> Unit)? = null

    /**
     * 本地占位缓冲（内容实际在 Windows 上，这里只是个空壳）。
     *
     * ⚠️ 名字**不能叫 `editable`** ——
     * `BridgeConnection` 继承了 `BaseInputConnection.getEditable()`，
     * 内部类里写 `editable` 会解析到那个方法（而不是这里），
     * 于是 `getEditable()` 自己调自己 → 无限递归 → StackOverflowError。
     */
    private val placeholderEditable = SpannableStringBuilder()
}
