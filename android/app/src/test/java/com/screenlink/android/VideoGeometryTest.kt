package com.screenlink.android

import com.screenlink.android.ui.VideoGeometry
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test

/**
 * letterbox 布局与触摸坐标归一化的单元测试。
 */
class VideoGeometryTest {

    @Test
    fun `wide video keeps black bars top and bottom in a square container`() {
        // 1920x1080 (16:9) 放进 1000x1000
        val rect = VideoGeometry.contentRect(1000, 1000, 1920, 1080)
        assertEquals(1000f, rect.width, 0.5f)
        // 高 = 1000 / (16/9) = 562.5
        assertEquals(562.5f, rect.height, 0.5f)
        assertEquals(0f, rect.left, 0.5f)
        assertEquals(218.75f, rect.top, 0.5f)
    }

    @Test
    fun `tall video keeps black bars left and right in a square container`() {
        // 1080x1920 竖屏 放进 1000x1000
        val rect = VideoGeometry.contentRect(1000, 1000, 1080, 1920)
        assertEquals(562.5f, rect.width, 0.5f)
        assertEquals(1000f, rect.height, 0.5f)
        assertEquals(218.75f, rect.left, 0.5f)
        assertEquals(0f, rect.top, 0.5f)
    }

    @Test
    fun `same aspect fills the container`() {
        val rect = VideoGeometry.contentRect(1920, 1080, 1280, 720)
        assertEquals(1920f, rect.width, 0.5f)
        assertEquals(1080f, rect.height, 0.5f)
        assertEquals(0f, rect.left, 0.5f)
        assertEquals(0f, rect.top, 0.5f)
    }

    @Test
    fun `points inside the content rect normalize to zero and one`() {
        val rect = VideoGeometry.contentRect(1000, 1000, 1920, 1080)
        val topLeft = VideoGeometry.normalize(rect.left, rect.top, rect)!!
        assertEquals(0f, topLeft.first, 1e-5f)
        assertEquals(0f, topLeft.second, 1e-5f)

        val bottomRight = VideoGeometry.normalize(rect.right, rect.bottom, rect)!!
        assertEquals(1f, bottomRight.first, 1e-5f)
        assertEquals(1f, bottomRight.second, 1e-5f)

        val center = VideoGeometry.normalize(rect.centerX, rect.centerY, rect)!!
        assertEquals(0.5f, center.first, 1e-5f)
        assertEquals(0.5f, center.second, 1e-5f)
    }

    @Test
    fun `points on the black bars are dropped`() {
        val rect = VideoGeometry.contentRect(1000, 1000, 1920, 1080)
        // 上方黑边
        assertNull(VideoGeometry.normalize(500f, 100f, rect))
        // 左上角黑边
        assertNull(VideoGeometry.normalize(10f, 10f, rect))
    }

    @Test
    fun `inverse transform maps display coordinates back to content coordinates`() {
        // 模拟一次 2 倍缩放 + 平移的逆矩阵（行优先 3x3）
        val inverse = floatArrayOf(
            0.5f, 0f, -15f,
            0f, 0.5f, -20f,
            0f, 0f, 1f
        )
        // 视频内容坐标 (100, 200) -> 显示坐标 (230, 440)
        val content = VideoGeometry.applyAffine(floatArrayOf(230f, 440f), inverse)
        assertNotNull(content)
        assertEquals(100f, content!![0], 1e-3f)
        assertEquals(200f, content[1], 1e-3f)
    }
}
