package com.screenlink.android.record

import android.app.Activity
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Rect
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.Log
import android.view.PixelCopy
import android.view.SurfaceView
import android.view.View
import android.view.ViewGroup
import android.view.Window

/**
 * **应用内录屏**：录本 App 自己的窗口，不申请系统录屏权限。
 *
 * 为什么不做系统录屏（MediaProjection）：
 *   1. 需要 `createScreenCaptureIntent()` 弹系统授权框 —— MIUI/HyperOS 的授权框
 *      还会多一层"共享一个应用 / 共享整个屏幕"的选择，用户点错了就只录到一个 App；
 *   2. Android 14 起还要单独的 `mediaProjection` 前台服务类型；
 *   3. 隐私提示常驻通知栏，用户会以为我们在偷偷录屏。
 *   而这里的用途本来就是"录 ScreenLink 的自己屏幕 + 操作日志"，
 *   录自己窗口完全够，还**零权限**。
 *
 * ## ⚠️ 为什么不能"先抓窗口，再把视频叠上去"
 *
 * `SurfaceView` 的画面在**窗口图层之下**：窗口在自己上面打了个洞，画面从那透出来。
 * 所以顶栏、设置浮层能正确盖住画面，靠的就是"它们在窗口图层里、在洞之上"。
 *
 * `PixelCopy.request(window)` 抓到的是窗口图层：洞的位置是容器的黑背景，
 * 浮层是正常内容。先拿它当底、再把视频画上去 → **视频压到了浮层上面**。
 * 实测复现过：录制中打开设置面板，面板的标题和「关闭」按钮被画面整个吃掉。
 *
 * 正确做法是**按 View 树的真实顺序合成**（本类的 [renderHierarchy]）：
 *   * 遍历整棵 View 树，顺序 = 子 View 的 z 序；
 *   * 遇到 `SurfaceView` → 把它的 Surface 内容画到它自己的矩形上（`PixelCopy(surface)`）；
 *   * 遇到不含 SurfaceView 的子树 → 直接 `view.draw(canvas)`（整棵子树一次画完）；
 *   * 所以"视频"永远先于"浮层"落到画布上，**和屏幕上看到的完全一致**。
 *
 * 代价：整棵树的软件绘制必须在 UI 线程跑（每帧 10~25ms，15fps 够用）。
 */
class WindowRecorder(
    private val activity: Activity,
    private val width: Int,
    private val height: Int,
    private val onError: (String) -> Unit,
) {
    private companion object {
        const val TAG = "WindowRecorder"
    }

    /** 最终合成位图（复用，避免每帧分配 ~4MB）。 */
    private var frameBitmap: Bitmap? = null

    /** 每个 SurfaceView 自己的小位图（按它自己的像素尺寸分配）。 */
    private val layerBitmaps = HashMap<SurfaceView, Bitmap>()

    /** 画 Surface 内容时用（要开过滤：小位图会被缩放到抓图尺寸）。 */
    private val layerPaint = Paint(Paint.FILTER_BITMAP_FLAG)

    /**
     * 已释放标志。
     *
     * ⚠️ 必须有：PixelCopy 是**异步**的，`stop()` 释放位图后回调可能才回来。
     *    不判这个就会在已 recycle 的 Bitmap 上调 `getPixels` →
     *    `IllegalStateException: Can't call getPixels() on a recycled bitmap`。
     *    这在"录了一半就点停止"时必现。
     */
    @Volatile
    private var released = false

    /**
     * 抓一帧，交给 [onFrame]。
     *
     * ⚠️ **必须在 UI 线程调用**（`view.draw` 和 PixelCopy 都要求）。
     *    [onFrame] 也在这个线程上回调，所以它只该做"交出去"这种轻活 ——
     *    真正的 CPU 转换在编码器的转换线程上（见 [VideoEncoder.submitFrame]）。
     *
     * @param buffer 像素缓冲（由调用方从池子里取；**无论成功与否**都会经 onFrame 交回）
     */
    fun captureOnce(buffer: IntArray, onFrame: (IntArray) -> Unit) {
        if (released) {
            onFrame(buffer)
            return
        }
        val w = width
        val h = height
        if (buffer.size < w * h) {
            onError("像素缓冲太小: ${buffer.size} < ${w * h}")
            onFrame(buffer)
            return
        }

        val win = activity.window ?: run {
            onError("窗口不可用")
            onFrame(buffer)
            return
        }

        val target = frameBitmap ?: Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888).also {
            frameBitmap = it
        }
        // 先铺黑：录屏产物不该带透明像素（转换后透明会变成暗黄）
        target.eraseColor(0xFF000000.toInt())

        val root = win.decorView
        val svs = collectSurfaceViews(root)

        // ① 先把所有 Surface 内容抓下来（PixelCopy 是异步的，所以先抓齐再画）
        captureSurfaces(root, svs, 0) {
            if (released) {
                onFrame(buffer)
                return@captureSurfaces
            }
            // ② 按 View 树的顺序合成：Surface 当"图像"、其余正常绘制
            val t0 = android.os.SystemClock.elapsedRealtime()
            val canvas = Canvas(target)
            renderHierarchy(root, canvas, win)
            val tDraw = android.os.SystemClock.elapsedRealtime() - t0
            target.getPixels(buffer, 0, w, 0, 0, w, h)
            if (android.util.Log.isLoggable(TAG, android.util.Log.DEBUG)) {
                Log.d(TAG, "合成耗时: viewDraw=${tDraw}ms 总计=${android.os.SystemClock.elapsedRealtime() - t0}ms")
            }
            onFrame(buffer)
        }
    }

    /** 释放位图（录制结束时调）。幂等。 */
    fun release() {
        if (released) return
        released = true
        frameBitmap?.recycle()
        frameBitmap = null
        for (b in layerBitmaps.values) b.recycle()
        layerBitmaps.clear()
    }

    // ------------------------------------------------------------------
    // ① 抓 Surface 内容

    /** 依次抓每个 SurfaceView 的画面（**抓完才画**，避免"画早了还是旧内容"）。 */
    private fun captureSurfaces(
        root: View,
        views: List<SurfaceView>,
        index: Int,
        onDone: () -> Unit,
    ) {
        if (index >= views.size) {
            onDone()
            return
        }
        if (released) {
            onDone()
            return
        }
        val sv = views[index]
        val surface = sv.holder?.surface
        if (surface == null || !surface.isValid || Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            // 没有 Surface（还没建好 / 刚销毁）或系统太老 → 这一格留空，继续
            captureSurfaces(root, views, index + 1, onDone)
            return
        }

        val rect = viewRectInCapture(sv, root, width, height)
        if (rect.width() <= 0 || rect.height() <= 0) {
            captureSurfaces(root, views, index + 1, onDone)
            return
        }

        val lb = layerBitmaps[sv]?.takeIf { it.width == rect.width() && it.height == rect.height() }
            ?: run {
                layerBitmaps.remove(sv)?.recycle()
                Bitmap.createBitmap(rect.width(), rect.height(), Bitmap.Config.ARGB_8888)
                    .also { layerBitmaps[sv] = it }
            }

        try {
            PixelCopy.request(
                surface, lb,
                { result ->
                    if (result != PixelCopy.SUCCESS) {
                        Log.w(TAG, "抓视频层失败 result=$result (${sv.width}x${sv.height})")
                    }
                    captureSurfaces(root, views, index + 1, onDone)
                },
                uiHandler()
            )
        } catch (e: Exception) {
            Log.w(TAG, "PixelCopy(surface) 异常: ${e.javaClass.simpleName}: ${e.message}")
            captureSurfaces(root, views, index + 1, onDone)
        }
    }

    // ------------------------------------------------------------------
    // ② 合成

    /**
     * 按 View 树的顺序画到 [canvas]（坐标 = 窗口坐标，由 [worldScale] 换算成抓图坐标）。
     *
     * 规则：
     *   * `SurfaceView` → 画它抓好的 Surface 画面（画进它自己的矩形）；
     *   * 子树里**有** SurfaceView 的容器 → 只递归子 View（容器自己的背景可有可无，
     *     反正那块在屏幕上是被 Surface 透出来的）；
     *   * 子树里**没有** SurfaceView → 整棵子树 `view.draw(canvas)` 一次画完
     *     （这样浮层的圆角、透明背景、阴影都由系统自己处理，不用我们模拟）。
     */
    private fun renderHierarchy(root: View, canvas: Canvas, window: Window) {
        val decor = window.decorView
        val dw = if (decor.width > 0) decor.width else width
        val dh = if (decor.height > 0) decor.height else height
        val sx = width.toFloat() / dw.toFloat()
        val sy = height.toFloat() / dh.toFloat()

        canvas.save()
        canvas.scale(sx, sy)
        drawNode(root, canvas)
        canvas.restore()
    }

    /**
     * 画一个节点。[canvas] 的坐标系是**窗口坐标**（已按抓图比例缩放）。
     *
     * ⚠️ 容器递归时**不要 translate**：`getLocationInWindow` 给的是绝对坐标，
     *    父容器已平移过的话子 View 会偏移两次（画面整体错位）。
     */
    private fun drawNode(v: View, canvas: Canvas) {
        if (!v.isShown || v.width <= 0 || v.height <= 0) return

        if (v is SurfaceView) {
            val lb = layerBitmaps[v] ?: return
            // ⚠️ 这里是**窗口坐标**（canvas 已经被 renderHierarchy 缩放成抓图坐标系），
            //    不能再套 viewRectInCapture（那个返回抓图坐标）→ 会二次缩放。
            val loc = IntArray(2)
            v.getLocationInWindow(loc)
            val r = Rect(loc[0], loc[1], loc[0] + v.width, loc[1] + v.height)
            // 铺黑底：Surface 没抓成功 / 内容为空时至少是黑的，不会露出下层
            canvas.drawRect(r, blackPaint)
            canvas.drawBitmap(lb, null, r, layerPaint)
            return
        }

        if (v is ViewGroup && subtreeHasSurface(v)) {
            // 只递归子 View：这块容器自己会盖住视频的话，本就不该盖 ——
            // surfaceContainer / gridContainer / fullscreenContainer 的背景
            // 在屏幕上是"洞"，不是可见内容（画上去会把视频涂黑）。
            for (i in 0 until v.childCount) {
                drawNode(v.getChildAt(i), canvas)
            }
            return
        }

        // 不含 SurfaceView 的子树：整棵交给系统画（顺序、圆角、透明、阴影都由它负责）
        val loc = IntArray(2)
        v.getLocationInWindow(loc)
        canvas.save()
        canvas.translate(loc[0].toFloat(), loc[1].toFloat())
        try {
            v.draw(canvas)
        } catch (e: Exception) {
            Log.w(TAG, "绘制子树失败: ${e.javaClass.simpleName}: ${e.message}")
        }
        canvas.restore()
    }

    /** [v] 的子树里有没有正在显示的 SurfaceView（含自己）。 */
    private fun subtreeHasSurface(v: View): Boolean {
        if (v is SurfaceView) return v.isShown && v.width > 1 && v.height > 1
        if (v is ViewGroup) {
            for (i in 0 until v.childCount) {
                if (subtreeHasSurface(v.getChildAt(i))) return true
            }
        }
        return false
    }

    // ------------------------------------------------------------------

    /**
     * SurfaceView 的画面在**抓图坐标系**里的矩形。
     *
     * 两个缩放要一起算：
     *   ① View 坐标 → 窗口坐标（`getLocationInWindow`）；
     *   ② 窗口坐标 → 抓图坐标（抓图尺寸 / 窗口尺寸）。
     *      抓图尺寸是按录制分辨率（可能缩小过）来的，不是窗口原始像素。
     */
    private fun viewRectInCapture(sv: View, root: View, capW: Int, capH: Int): Rect {
        val loc = IntArray(2)
        sv.getLocationInWindow(loc)

        val winW = if (root.width > 0) root.width else capW
        val winH = if (root.height > 0) root.height else capH
        val sx = capW.toFloat() / winW.toFloat()
        val sy = capH.toFloat() / winH.toFloat()

        val left = (loc[0] * sx).toInt()
        val top = (loc[1] * sy).toInt()
        val right = ((loc[0] + sv.width) * sx).toInt()
        val bottom = ((loc[1] + sv.height) * sy).toInt()
        return Rect(left, top, right, bottom)
    }

    /** 找出窗口里所有"真正显示着"的 SurfaceView（四宫格的 4 格 + 单画面的大图）。 */
    private fun collectSurfaceViews(root: View): List<SurfaceView> {
        val out = ArrayList<SurfaceView>(5)
        collect(root, out)
        return out
    }

    private fun collect(v: View, out: MutableList<SurfaceView>) {
        if (v is SurfaceView) {
            // ⚠️ 用 isShown 而不是 visibility：父容器 INVISIBLE 时子 View 的
            //    visibility 仍是 VISIBLE，但它在屏幕上根本不可见 ——
            //    单画面模式下四宫格的格子就属于这种，不该拿去叠。
            if (v.isShown && v.width > 1 && v.height > 1) out.add(v)
            return
        }
        if (v is ViewGroup) {
            for (i in 0 until v.childCount) collect(v.getChildAt(i), out)
        }
    }

    private val blackPaint = Paint().apply { color = 0xFF000000.toInt() }

    /** Surface 抓取和 `view.draw` 的回调 Handler：都必须是主线程。 */
    private fun uiHandler(): Handler = Handler(Looper.getMainLooper())
}
