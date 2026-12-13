package com.screenlink.android.record

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 录制相关的纯函数测试。
 *
 * 这些值一旦算错，后果都是"录出来的东西不能用"：
 *   * 尺寸是奇数 → MediaCodec.configure 直接抛异常，录制根本起不来；
 *   * 时间戳格式不一致 → 回看时没法对着视频拖进度条；
 *   * 日志不转义换行 → 一条操作被劈成两行，甚至能伪造出假记录。
 */
class RecorderSizingTest {

    @Test
    fun evenRoundsDownAndNeverBelowTwo() {
        assertEquals(2, RecorderSizing.even(0))
        assertEquals(2, RecorderSizing.even(1))
        assertEquals(2, RecorderSizing.even(2))
        assertEquals(2, RecorderSizing.even(3))
        assertEquals(3048, RecorderSizing.even(3048))
        assertEquals(2032, RecorderSizing.even(2033))
        // 负数也不该崩
        assertEquals(2, RecorderSizing.even(-5))
    }

    @Test
    fun fitKeepsSmallScreensButMakesThemEven() {
        val r = RecorderSizing.fit(1280, 801)
        assertEquals(1280, r[0])
        assertEquals(800, r[1])
    }

    @Test
    fun fitScalesBigScreensDownToLongSideLimit() {
        // 平板是 3048x2032（横屏，正好 1.5:1），长边压到 1280 → 1280x853.3 → 1280x852
        val r = RecorderSizing.fit(3048, 2032)
        assertEquals(1280, r[0])
        assertEquals(852, r[1])
        // 比例要保持（取偶会有 1px 级误差，不能按像素卡死）
        val ratioIn = 2032f / 3048f
        val ratioOut = r[1].toFloat() / r[0].toFloat()
        assertTrue("比例偏差过大: $ratioIn vs $ratioOut", kotlin.math.abs(ratioIn - ratioOut) < 0.01f)
    }

    @Test
    fun fitIsAlwaysEven() {
        val cases = listOf(
            1920 to 1080, 3048 to 2032, 2560 to 1600, 1080 to 2400,
            999 to 777, 3 to 3, 1921 to 1081
        )
        for ((w, h) in cases) {
            val r = RecorderSizing.fit(w, h)
            assertEquals("width 应为偶数: $w x $h -> ${r[0]}", 0, r[0] % 2)
            assertEquals("height 应为偶数: $w x $h -> ${r[1]}", 0, r[1] % 2)
            assertTrue("尺寸必须为正: ${r[0]} x ${r[1]}", r[0] >= 2 && r[1] >= 2)
        }
    }

    @Test
    fun fitHandlesPortraitScreen() {
        // 竖屏：长边是高度 → 2400 压到 1280，宽 1080*(1280/2400)=576
        val r = RecorderSizing.fit(1080, 2400)
        assertEquals(1280, r[1])
        assertEquals(576, r[0])
    }

    @Test
    fun bitrateIsClampedIntoUsableRange() {
        val small = RecorderSizing.bitrate(320, 240)
        assertTrue("小画面也要有下限，否则文字全糊: $small", small >= 2_000_000)

        val big = RecorderSizing.bitrate(3840, 2160)
        assertTrue("大画面要有上限，否则文件爆炸: $big", big <= 12_000_000)

        val mid = RecorderSizing.bitrate(1920, 1080)
        assertTrue("1080p 应落在合理区间: $mid", mid in 2_000_000..12_000_000)
    }

    @Test
    fun baseNameIsSortableAndHasNoColon() {
        val name = RecorderSizing.baseName(2026, 12, 13, 9, 5, 7)
        assertEquals("ScreenLink_20261213_090507", name)
        // 文件名里不能有冒号（Windows 拷回来会失败）
        assertTrue(!name.contains(':'))
    }
}

class RecorderLogFormatTest {

    @Test
    fun stampUnderOneHourHasNoHourField() {
        assertEquals("00:00.000", RecorderLogFormat.stamp(0))
        assertEquals("00:01.500", RecorderLogFormat.stamp(1500))
        assertEquals("01:00.000", RecorderLogFormat.stamp(60_000))
        assertEquals("59:59.999", RecorderLogFormat.stamp(3_599_999))
    }

    @Test
    fun stampOverOneHourAddsHourField() {
        assertEquals("1:00:00.000", RecorderLogFormat.stamp(3_600_000))
        assertEquals("2:03:04.005", RecorderLogFormat.stamp(7_384_005))
    }

    @Test
    fun stampClampsNegativeToZero() {
        assertEquals("00:00.000", RecorderLogFormat.stamp(-1))
    }

    @Test
    fun escapeKeepsSingleLine() {
        assertEquals("a\\nb", RecorderLogFormat.escape("a\nb"))
        assertEquals("a\\rb", RecorderLogFormat.escape("a\rb"))
        assertEquals("a\\tb", RecorderLogFormat.escape("a\tb"))
        // 关键：转义后绝不能还有真正的换行符
        val out = RecorderLogFormat.escape("第一行\n第二行\r\n第三行")
        assertTrue("不该残留换行: $out", !out.contains('\n') && !out.contains('\r'))
    }

    @Test
    fun escapeHandlesOtherControlChars() {
        assertEquals("a\\x01b", RecorderLogFormat.escape("a\u0001b"))
        assertEquals("a\\x00b", RecorderLogFormat.escape("a\u0000b"))
    }

    @Test
    fun escapeLeavesNormalTextAlone() {
        val s = "hello 世界 !@# 123"
        assertEquals(s, RecorderLogFormat.escape(s))
    }

    @Test
    fun lineJoinsKindAndDetail() {
        assertEquals("[00:01.000] KEY A", RecorderLogFormat.line(1000, "KEY", "A"))
        assertEquals("[00:01.000] REC", RecorderLogFormat.line(1000, "REC", ""))
    }
}

class KeyNamesTest {

    @Test
    fun lettersAndDigitsMapToThemselves() {
        assertEquals("A", KeyNames.name(0x41))
        assertEquals("Z", KeyNames.name(0x5A))
        assertEquals("0", KeyNames.name(0x30))
        assertEquals("9", KeyNames.name(0x39))
    }

    @Test
    fun namedKeysAreReadable() {
        assertEquals("Enter", KeyNames.name(0x0D))
        assertEquals("Esc", KeyNames.name(0x1B))
        assertEquals("Backspace", KeyNames.name(0x08))
        assertEquals("Tab", KeyNames.name(0x09))
        assertEquals("Ctrl", KeyNames.name(0x11))
        assertEquals("F1", KeyNames.name(0x70))
        assertEquals("F12", KeyNames.name(0x7B))
        assertEquals("Num5", KeyNames.name(0x65))
    }

    @Test
    fun unknownKeysFallBackToHex() {
        assertEquals("VK_0x2A", KeyNames.name(0x2A))
    }

    @Test
    fun charPrefersPrintable() {
        assertEquals("a", KeyNames.char('a'.code))
        assertEquals("!", KeyNames.char('!'.code))
        assertEquals("U+4E2D", KeyNames.char(0x4E2D))
        // 换行这种控制字符不能原样进日志
        assertTrue(!KeyNames.char(0x0A).contains('\n'))
    }

    @Test
    fun modifiersPrefixIsOrdered() {
        val ctrl = 1
        val alt = 2
        val shift = 4
        val win = 8
        assertEquals("", KeyNames.modifiers(0, ctrl, alt, shift, win))
        assertEquals("Ctrl+", KeyNames.modifiers(ctrl, ctrl, alt, shift, win))
        assertEquals("Ctrl+Shift+", KeyNames.modifiers(ctrl or shift, ctrl, alt, shift, win))
        assertEquals(
            "Ctrl+Alt+Shift+Win+",
            KeyNames.modifiers(ctrl or alt or shift or win, ctrl, alt, shift, win)
        )
    }
}
