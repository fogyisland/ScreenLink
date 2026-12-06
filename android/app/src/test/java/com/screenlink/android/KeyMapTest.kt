package com.screenlink.android

import android.view.KeyEvent
import com.screenlink.android.protocol.KeyMap
import org.junit.Assert.assertEquals
import org.junit.Test

/**
 * Android 按键 → Windows 虚拟键码 的映射测试。
 *
 * 这块特别容易出错：
 *   - Android 的 **DEL 键就是退格**（不是向前删除！）；
 *   - 向前删除是单独的 KEYCODE_FORWARD_DEL。
 * 之前 mapOf 里两个键码都映射到了 DEL，
 * 导致后写的 VK_DELETE(0x2E) 覆盖了 VK_BACK(0x08) —— 退格在 Windows 上变成"删除"。
 */
class KeyMapTest {

    @Test
    fun `退格映射到 VK_BACK 而不是 VK_DELETE`() {
        assertEquals(0x08, KeyMap.toVk(KeyEvent.KEYCODE_DEL))
    }

    @Test
    fun `向前删除映射到 VK_DELETE`() {
        assertEquals(0x2E, KeyMap.toVk(KeyEvent.KEYCODE_FORWARD_DEL))
    }

    @Test
    fun `回车映射到 VK_RETURN`() {
        assertEquals(0x0D, KeyMap.toVk(KeyEvent.KEYCODE_ENTER))
    }

    @Test
    fun `Tab 映射到 VK_TAB`() {
        assertEquals(0x09, KeyMap.toVk(KeyEvent.KEYCODE_TAB))
    }

    @Test
    fun `Esc 映射到 VK_ESCAPE`() {
        assertEquals(0x1B, KeyMap.toVk(KeyEvent.KEYCODE_ESCAPE))
    }

    @Test
    fun `空格映射到 VK_SPACE`() {
        assertEquals(0x20, KeyMap.toVk(KeyEvent.KEYCODE_SPACE))
    }

    @Test
    fun `方向键映射正确`() {
        assertEquals(0x25, KeyMap.toVk(KeyEvent.KEYCODE_DPAD_LEFT))
        assertEquals(0x26, KeyMap.toVk(KeyEvent.KEYCODE_DPAD_UP))
        assertEquals(0x27, KeyMap.toVk(KeyEvent.KEYCODE_DPAD_RIGHT))
        assertEquals(0x28, KeyMap.toVk(KeyEvent.KEYCODE_DPAD_DOWN))
    }

    @Test
    fun `字母映射到对应 ASCII 虚拟键码`() {
        assertEquals(0x41, KeyMap.toVk(KeyEvent.KEYCODE_A))
        assertEquals(0x5A, KeyMap.toVk(KeyEvent.KEYCODE_Z))
    }

    @Test
    fun `数字映射到对应 ASCII 虚拟键码`() {
        assertEquals(0x30, KeyMap.toVk(KeyEvent.KEYCODE_0))
        assertEquals(0x39, KeyMap.toVk(KeyEvent.KEYCODE_9))
    }

    @Test
    fun `功能键映射正确`() {
        assertEquals(0x70, KeyMap.toVk(KeyEvent.KEYCODE_F1))
        assertEquals(0x7B, KeyMap.toVk(KeyEvent.KEYCODE_F12))
    }

    @Test
    fun `未映射的键返回 0`() {
        assertEquals(0, KeyMap.toVk(KeyEvent.KEYCODE_CAMERA))
        assertEquals(0, KeyMap.toVk(KeyEvent.KEYCODE_VOLUME_UP))
    }
}
