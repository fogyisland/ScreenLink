package com.screenlink.android

import android.Manifest
import android.app.Activity
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.util.Log
import android.view.GestureDetector
import android.view.KeyEvent
import android.view.inputmethod.InputMethodManager
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import com.screenlink.android.codec.ColorMode
import android.view.ViewGroup
import android.view.WindowInsets
import android.view.WindowInsetsController
import android.view.WindowManager
import android.widget.AdapterView
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.ImageButton
import android.widget.LinearLayout
import android.widget.RadioButton
import android.widget.RadioGroup
import android.widget.ScrollView
import android.widget.Spinner
import android.widget.Switch
import android.widget.TextView
import android.widget.Toast
import android.text.TextWatcher
import com.screenlink.android.protocol.DisplayEntry
import com.screenlink.android.protocol.InputKind
import com.screenlink.android.protocol.MsgType

import com.screenlink.android.protocol.KeyMap
import com.screenlink.android.protocol.SessionEntry
import com.screenlink.android.record.RecordingController
import com.screenlink.android.ui.ContentRect
import com.screenlink.android.ui.LinkState
import com.screenlink.android.ui.VideoGeometry

/**
 * 主界面：全屏显示解码后的画面，并在上下显示状态信息。
 *
 * - 使用 SurfaceView 作为 MediaCodec 的输出目标；
 * - 画面按视频宽高比等比缩放并居中（letterbox），触摸坐标会反算回视频内容矩形再归一化；
 * - 触摸事件通过 Input 消息回传给 Windows 端。
 */
class MainActivity : Activity(), ScreenLinkService.Listener {

    /**
     * 这个构建**允不允许**调试触发（adb 注入文本 / Ctrl+Alt+Del）。
     *
     * ⚠️ 为什么要在构建层面区分：
     *    MainActivity 是 exported=true（LAUNCHER 必需），而调试触发器
     *    **不校验调用方** —— 平板上任意 App 都能
     *    `am start -n com.screenlink.android/.MainActivity --es text "..."`
     *    把文本注入到 Windows 会话，或 `--ez cad true` 触发安全注意序列。
     *    生产构建里这等于一条从平板侧跨到 PC 侧的输入注入通道。
     *
     *    自动化脚本确实需要它，但那只在开发机上有意义 → 由 buildType 决定。
     */
    private val isDebugBuild: Boolean =
        try { com.screenlink.android.BuildConfig.ALLOW_DEBUG_TRIGGERS }
        catch (e: Throwable) { false }

    /**
     * 按保存的语言偏好覆盖 Configuration（中文 / English / 跟随系统）。
     *
     * MainActivity 是 `android.app.Activity`、项目**没有 androidx**，所以用不了
     * `AppCompatDelegate.setApplicationLocales`，只能自己在 attachBaseContext 里
     * `createConfigurationContext`。
     *
     * ⚠️ 布局里的 `@string/...`、`getString()` 都走这个包装后的 Context，
     *    所以它必须在 `setContentView` 之前生效 —— attachBaseContext 正好满足。
     */
    override fun attachBaseContext(newBase: Context) {
        super.attachBaseContext(LocaleHelper.wrap(newBase))
    }

    private lateinit var rootView: FrameLayout
    private lateinit var container: FrameLayout
    private lateinit var videoView: android.view.SurfaceView
    private lateinit var txtStatus: TextView
    private lateinit var txtInfo: TextView
    private lateinit var txtDetail: TextView

    // 设置浮层
    private lateinit var settingsPanel: ScrollView
    private lateinit var swTouchReturn: Switch
    private lateinit var swKeepScreenOn: Switch
    private lateinit var swShowDetail: Switch
    private lateinit var swNativeScale: Switch

    // 文件传递面板
    private lateinit var filesPanel: android.view.View
    private lateinit var filesList: LinearLayout
    private lateinit var tvFilesDir: TextView
    private lateinit var filesDirRow: android.view.View
    private lateinit var btnTabReceived: Button
    private lateinit var btnTabLocal: Button
    private lateinit var btnTabPc: Button

    /** 当前页签：0 = 从电脑收到的，1 = 手机上的文件浏览器，2 = 电脑上的。 */
    private var filesTab = 0

    /** SAF 浏览栈：进入子目录时压栈，返回上一级时出栈。 */
    private val filesSafStack = ArrayList<String>()
    private val filesSafStackNames = ArrayList<String>()

    /** 「电脑上的」页签的浏览栈（相对路径、显示名）。空栈 = 根（共享目录列表）。 */
    private val filesPcStack = ArrayList<String>()
    private val filesPcStackNames = ArrayList<String>()

    /** 「电脑上的」页签最近一次请求的 id（用来丢掉过期的回包）。 */
    private var filesPcReqId = ""

    /** 设置面板最下面的「连接方式」说明（IP + 端口 + 发现状态）。 */
    private lateinit var tvNetworkMode: TextView

    /** 网络模式开关（默认关 = USB）。 */
    private lateinit var swNetworkMode: Switch

    /** 网络模式开关下面的那行说明。 */
    private lateinit var tvNetworkModeDesc: TextView

    /**
     * 「中文由 Windows 组合」开关。
     *
     * 开 = 平板只把拼音字母推给 Windows，由 **Windows 自己的输入法**组合候选；
     * 关 = 平板输入法组合好再送整段中文（默认，Windows 不用装输入法）。
     *
     * 与 [ConsoleInputView.composeLocally] 取值**相反**。
     */
    private lateinit var swWindowsIme: Switch

    /** 手动连接：Windows 的 IP 输入框。 */
    private lateinit var etWindowsIp: EditText

    /** 隐藏输入框（IME 桥），用来实时改 composeLocally。 */
    private var consoleInput: ConsoleInputView? = null

    /** 手动连接状态提示。 */
    private lateinit var tvManualStatus: TextView

    /** 断开 / 恢复等待 按钮（文字随状态变化）。 */
    private lateinit var btnDisconnect: Button

    /** 「手动连接 Windows」整块（只在网络模式下显示）。 */
    private lateinit var manualConnectBox: android.view.ViewGroup

    /** 顶栏的 1:1 快捷按钮（与 swNativeScale 联动）。 */
    private lateinit var btnNativeScale: Button

    /** 顶栏的「副屏」快捷按钮（Windows 有第二块屏幕时才可用）。 */
    private lateinit var btnSecondary: Button

    private lateinit var txtHint: TextView

    // 全屏模式
    private lateinit var topBarWrap: android.view.ViewGroup
    private lateinit var detailPanel: android.view.ViewGroup
    private lateinit var btnFullscreen: Button
    private lateinit var btnExitFullscreen: Button
    private var fullscreen = false

    /** 全屏模式下顶栏/详情栏是否临时显示（手指滑到边缘时）。 */
    private var topBarVisible = false
    private var bottomBarVisible = false
    private var chromeHideRunnable: Runnable? = null

    /** 手指离屏幕上下边缘多近算「滑到边缘」（dp）。 */
    private val edgeZonePx: Int
        get() = (72 * resources.displayMetrics.density).toInt()

    /**
     * 「画面被放大」提示的首次出现时刻。
     *
     * 0 = 当前没有这条提示。用来做「只显示 10 秒就自动消失」。
     */
    private var upscaleHintSince = 0L

    /** 上一次处理过的「已发送 Ctrl+Alt+Del」时间戳（用于只提示一次）。 */
    private var lastCadEvent: Long = 0L

    /**
     * 语言切换引起的 `recreate()`。
     *
     * ⚠️ 不能只靠 `isChangingConfigurations` —— `recreate()` 是否算"配置变化"在不同
     * ROM/Android 版本上不一致，而 `onDestroy` 里一旦走了 `stopService()`，
     * 正在投屏的连接会被掐断。所以这里**显式**记一个标志，重建期间绝不停服务。
     */
    private var recreatingForLanguage = false

    /**
     * 1:1 显示模式：[VideoGeometry.SCALE_AUTO] / 强制 1:1 / 强制铺满。
     *
     * ⚠️ 默认是**自动**：源分辨率比平板屏幕小的时候自动用 1:1（不放大 → 文字锐利）。
     *    以前默认是"铺满"，于是 1920×1080 的控制台投到 3048×2032 的平板上
     *    被放大 1.59 倍 —— 用户看到的"字发虚"就是这么来的（跟码率无关）。
     */
    private var nativeScaleMode = VideoGeometry.SCALE_AUTO

    /**
     * 当前**实际生效**的是不是 1:1 原始像素显示。
     *
     * 自动模式下它会随视频分辨率变化（源比屏幕小 → 1:1），
     * 所以不能当成一个固定开关读 —— 用这个计算属性。
     */
    private val nativeScale: Boolean
        get() {
            val panelW = if (::container.isInitialized) container.width else 0
            val panelH = if (::container.isInitialized) container.height else 0
            return VideoGeometry.shouldUseNativeScale(
                nativeScaleMode, videoWidth, videoHeight, panelW, panelH
            )
        }

    /**
     * 程序化改开关时抑制回调（否则会被当成"用户手动选的"而写进偏好）。
     */
    private var suppressNativeScaleCallback = false

    /** 记住显示模式的偏好。 */
    private lateinit var prefs: android.content.SharedPreferences
    private lateinit var btnSettings: ImageButton

    /** 顶栏的 Ctrl+Alt+Del 按钮（测量窗口显示缩放系数时用作参考点）。 */
    private lateinit var btnCad: Button

    /** 顶栏的录屏按钮（空闲显示「录」，录制中变红显示「● 录」）。 */
    private lateinit var btnRecord: Button

    /** 等待连接时的引导提示 */
    private lateinit var waitingHint: android.view.View

    /** 详情区是否展开（点顶部栏切换） */
    private var detailVisible = true

    /** 当前是否已连上（决定引导页显隐） */
    private var connected = false

    private var service: ScreenLinkService? = null
    private var bound = false

    /** 当前视频尺寸（以解码器实际输出为准） */
    private var videoWidth = 0
    private var videoHeight = 0

    /** 视频内容矩形（容器坐标系） */
    private var contentRect = ContentRect(0f, 0f, 0f, 0f)

    // ------------------------------------------------------------------
    // 四宫格（多路同时显示）
    // ------------------------------------------------------------------

    /** 四宫格容器（2×2，位置由 [applyGridLayout] 算）。 */
    private lateinit var gridContainer: android.widget.FrameLayout

    /** 单画面（放大）那一路的容器。 */
    private lateinit var fullscreenContainer: android.view.ViewGroup

    /** 顶栏的 ▦ 按钮（单画面 / 四宫格 切换）。 */
    private lateinit var btnGridToggle: Button

    /**
     * 四宫格当前是否显示。
     *
     * 1 路时自动是单画面；2 路以上自动是四宫格。
     * 用户点顶栏 ▦ 之后 [gridModeUserSet] 变 true，就听用户的了。
     */
    private var gridMode = false

    /** 用户手动切过模式（切过之后不再按路数自动切）。 */
    private var gridModeUserSet = false

    /**
     * 大图（[videoView]）的 Surface **现在是否真的可用**。
     *
     * ⚠️ 为什么不能只看 `holder.surface.isValid`：
     *    `fullscreenContainer` 从 INVISIBLE 变 VISIBLE 时，`surfaceCreated`
     *    是**异步**回调的。在那之前的几毫秒里，`holder.surface` 仍返回
     *    **上一次已经释放的那个对象**，而 `isValid` 还没来得及变 false
     *    → 交给 `MediaCodec.setOutputSurface` 会抛
     *    `IllegalArgumentException: nativeWindowConnect ... -22`，解码器白白重建一次。
     *    实测（2026-12-11）：点 ⛶ / 抽屉里点一行放大时必现一次。
     *
     * 所以由 SurfaceHolder 回调自己维护这个标志，`applyDisplayMode` 只认它。
     */
    private var bigSurfaceReady = false

    /**
     * 单画面模式下**锁定**显示哪一路（0 = 跟随焦点）。
     *
     * 点格子上的 ⛶ 时会设成那一路 —— 这样即使焦点随后变了，
     * 大画面也还是那一路（用户明确要求看它）。
     */
    private var focusSessionId = 0

    /**
     * 单画面模式下，**大图那块 Surface 现在画的是哪一路**（0 = 没人）。
     *
     * ⚠️ 大画面的触摸必须发给它，不能发给"焦点那一路" ——
     *    用户 ⛶ 放大的是 B，之后焦点万一跳到 A（比如 A 重连），
     *    在大画面上点一下却操作了 A，看的是 B 却操控了 A，这种错位最难察觉。
     */
    private var singleModeSessionId = 0

    /**
     * 四宫格的**固定 4 个格子**（不是"有几个连接就建几个"）。
     *
     * ⚠️ 为什么固定 4 个、位置不动：
     *    SurfaceView 在 View 树里移动会**重建 Surface**
     *    （surfaceDestroyed → surfaceCreated），画面会黑一下。
     *    所以格子一直待在原地，连了几台就显示几格，其余设成 GONE。
     */
    private val gridCells = ArrayList<GridCell>(4)

    /**
     * 一个格子 = 一块 SurfaceView + 画面区 + 标题条 + 焦点框。
     */
    private class GridCell(
        val root: android.view.View,
        val surface: android.view.SurfaceView,
        val videoArea: android.view.View,
        val label: TextView,
        val expand: TextView,
        val focusBorder: android.view.View,
    )

    /**
     * 四宫格当前显示的是**哪一路**（-1 = 不在四宫格里）。
     *
     * ⚠️ 这不是"会话序号"（那个会复用），而是**界面上第几格**。
     *    界面第 N 格 ↔ 会话 summaries[N-1]。
     */
    private var gridSlotOfSession = 0

    // ------------------------------------------------------------------
    // 左侧滑出的「连接」抽屉
    // ------------------------------------------------------------------

    private lateinit var drawerPanel: android.view.View
    private lateinit var drawerScrim: android.view.View
    private lateinit var drawerCurrentList: LinearLayout
    private lateinit var drawerHistoryList: LinearLayout
    private lateinit var drawerPairedList: LinearLayout
    private lateinit var drawerCurrentEmpty: TextView
    private lateinit var drawerHistoryEmpty: TextView
    private lateinit var drawerPairedEmpty: TextView
    private lateinit var etDrawerAddress: EditText
    private lateinit var tvDrawerStatus: TextView
    private lateinit var btnDrawerGrid: Button
    private lateinit var btnDrawerSingle: Button

    /** 抽屉是否已滑出。 */
    private var drawerOpen = false

    /**
     * 手势检测器。
     *
     * 必须用 lazy 延迟初始化：Activity 的属性初始化器在构造函数中执行，
     * 此时 super.onCreate() 还没跑、Context 尚未绑定，
     * GestureDetector 构造函数会访问 context.resources 导致 NPE（应用一启动就崩溃）。
     * lazy 保证它在首次实际使用时（onCreate 之后）才创建。
     */
    private val gestureDetector: GestureDetector by lazy {
        GestureDetector(this, object : GestureDetector.SimpleOnGestureListener() {
            override fun onDown(e: MotionEvent): Boolean = true

            /**
             * 长按 -> 右键。
             *
             * 之前平板上**完全没法右键**：桌面右键菜单、属性、
             * "显示设置"这类操作一个都做不了，只能靠键盘模拟。
             * 500ms 是 Android 的长按标准时长。
             */
            override fun onLongPress(e: MotionEvent) {
                val norm = normalizeToContent(e.x, e.y) ?: return
                Log.i(TAG, "长按 -> 右键 (${norm[0]}, ${norm[1]})")
                service?.sendInput(InputKind.RIGHT_CLICK, norm[0], norm[1], 1f)
                showTouchRipple(e.x + videoView.left, e.y + videoView.top, rightClick = true)
            }

            /**
             * 双击 -> 连发两次"按下+抬起"（Windows 侧就是标准双击）。
             *
             * 注意：GestureDetector 的 onDoubleTap 在 ACTION_DOWN 之后才回调，
             * 而我们的 handleTouchEvent 已经把这次按下发出去了 ——
             * 所以这里**再补一次**按下+抬起，最终是"点 + 双击"三段，
             * Windows 上仍然表现为双击（两次 down/up 落在 500ms 内）。
             */
            override fun onDoubleTap(e: MotionEvent): Boolean {
                val norm = normalizeToContent(e.x, e.y) ?: return false
                Log.i(TAG, "双击")
                service?.sendInput(InputKind.DOWN, norm[0], norm[1], 1f)
                service?.sendInput(InputKind.UP, norm[0], norm[1], 1f)
                showTouchRipple(e.x + videoView.left, e.y + videoView.top)
                return true
            }

            /**
             * 快速滑动 -> **平滑滚动**（kind=4）。
             *
             * 以前只发**一条** Scroll，滚动量是"每秒多少屏"，Windows 侧再截断成整数：
             *   * 慢一点的滑动 → 被截断成 0 → **滚不动**（用户以为是坏的）；
             *   * 快的滑动 → 一下子跳好几屏，停不下来。
             *
             * 现在改成：
             *   * 滚动量直接换算成**滚轮格数**（1 格 = Windows 上的 1 格），
             *     小数零头由 Windows 侧累积（不会丢）；
             *   * 一次甩动拆成 5 步、每步隔 40ms 发出去 → Windows 上是
             *     **平滑滚动**，不是瞬移；
             *   * 甩动速度决定总格数（惯性 0.25 秒）。
             */
            override fun onFling(
                e1: MotionEvent?,
                e2: MotionEvent,
                velocityX: Float,
                velocityY: Float
            ): Boolean {
                val h = videoView.height.toFloat()
                if (h <= 0f) return false
                val norm = normalizeToContent(e2.x, e2.y) ?: return false

                // 1 屏高 ≈ 15 格滚轮（Windows 上滚一屏大约就是这个量）
                val pixelsPerNotch = (h / 15f).coerceAtLeast(1f)
                // 惯性距离 = 速度 × 0.25 秒；正数 = 向上滚
                val totalNotches = (-velocityY * 0.25f) / pixelsPerNotch
                if (totalNotches == 0f) return false

                scrollSmoothly(norm[0], totalNotches)
                return true
            }
        })
    }

    /**
     * 把一次滚动拆成几步发出去（Windows 上看起来就是平滑滚动）。
     *
     * @param normX 触点所在的归一化横坐标（滚轮事件也要带位置，
     *              这样 Windows 才知道滚的是哪个窗口）
     * @param totalNotches 总格数（可正可负，正数 = 向上滚）
     */
    private fun scrollSmoothly(normX: Float, totalNotches: Float) {
        val steps = 5
        var remain = totalNotches
        for (i in 0 until steps) {
            val part = remain / (steps - i).toFloat()
            remain -= part
            android.os.Handler(android.os.Looper.getMainLooper()).postDelayed({
                service?.sendInput(InputKind.SCROLL, normX, part, 0f)
            }, 40L * (i + 1))
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleCadIntent(intent)
        handleTextIntent(intent)
    }

    /**
     * 处理 "--ez cad true" 的 adb 触发。
     *
     * ⚠️ **只在 debug 构建里生效**。
     *
     * MainActivity 是 exported=true（LAUNCHER 必须），而这里**不校验调用方** ——
     * 平板上任意 App 都能：
     *   am start -n com.screenlink.android/.MainActivity --ez cad true
     * 把 Ctrl+Alt+Del 注入到 Windows 会话；--es text 更是能注入任意文本。
     * 这是**调试后门被留在了生产构建里**（Windows 那边本来已登录且是高权限，
     * 所以这是一条从平板侧跨到 PC 侧的输入注入通道）。
     *
     * 自动化/远程脚本确实需要这个能力，但那只在开发机上有意义。
     */
    private fun handleCadIntent(intent: Intent?) {
        if (!isDebugBuild) return
        if (intent?.getBooleanExtra("cad", false) != true) return
        // 延迟一点：等 service 连上 Windows 端
        android.os.Handler(android.os.Looper.getMainLooper()).postDelayed({
            service?.sendCtrlAltDel()
        }, 1500)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        // Activity 被创建 = 用户（或通知）打开了 App = 又想看投屏了 →
        // 清掉「用户手动退出」标记，让 Windows 端恢复自动拉起。
        QuitMarker.clear(this)

        // Android 13+ 的预测式返回（系统可能不调 onBackPressed）
        registerBackInvoked()

        rootView = findViewById(R.id.rootView)
        container = findViewById(R.id.surfaceContainer)
        videoView = findViewById(R.id.videoView)

        // ⚠️ 偏好必须在 setupCalibration() 之前就绪（顺序不能挪）：
        //   1) 校准滑块一上来就调 apply() → prefs.edit()，
        //      prefs 没初始化会直接抛 UninitializedPropertyAccessException（App 启动即崩）；
        //   2) apply() 会把当前偏移写回 prefs，所以 calibX/calibY 必须
        //      **先**从 prefs 读回来，否则用户调好的偏移会被 0 覆盖掉。
        prefs = getSharedPreferences("screenlink", Context.MODE_PRIVATE)
        calibX = prefs.getFloat(KEY_CALIB_X, 0f)
        calibY = prefs.getFloat(KEY_CALIB_Y, 0f)

        // 触摸校准滑块
        setupCalibration()

        // 功能键行：Tab / Esc / 方向键 / F 键 / 修饰键
        // （系统输入法里没有这些键，但 Windows 上很常用）
        setupFunctionKeyBar()

        // 四宫格：固定建 4 个格子（位置不动，避免 Surface 重建）
        setupGrid()

        // 顶栏的 ▦ 按钮（单画面 / 四宫格 切换）
        btnGridToggle = findViewById(R.id.btnGridToggle)
        btnGridToggle.setOnClickListener { toggleGridMode() }

        // 左侧滑出的「连接」抽屉
        setupDrawer()

        // 触摸反馈涟漪：盖在视频上面（SurfaceView 是独立图层，必须叠在上面才看得见）
        touchOverlay = TouchRippleView(this).also { ov ->
            (container as? android.widget.FrameLayout)?.addView(
                ov,
                android.widget.FrameLayout.LayoutParams(
                    android.widget.FrameLayout.LayoutParams.MATCH_PARENT,
                    android.widget.FrameLayout.LayoutParams.MATCH_PARENT
                )
            )
        }
        txtStatus = findViewById(R.id.txtStatus)
        txtInfo = findViewById(R.id.txtInfo)
        txtDetail = findViewById(R.id.txtDetail)
        settingsPanel = findViewById(R.id.settingsPanel)
        filesPanel = findViewById(R.id.filesPanel)
        filesList = findViewById(R.id.filesList)
        tvFilesDir = findViewById(R.id.tvFilesDir)
        filesDirRow = findViewById(R.id.filesDirRow)
        btnTabReceived = findViewById(R.id.btnTabReceived)
        btnTabLocal = findViewById(R.id.btnTabLocal)
        btnTabPc = findViewById(R.id.btnTabPc)
        swTouchReturn = findViewById(R.id.swTouchReturn)
        swKeepScreenOn = findViewById(R.id.swKeepScreenOn)
        swShowDetail = findViewById(R.id.swShowDetail)
        swNativeScale = findViewById(R.id.swNativeScale)
        swWindowsIme = findViewById(R.id.swWindowsIme)
        btnNativeScale = findViewById(R.id.btnNativeScale)
        btnSecondary = findViewById(R.id.btnSecondary)
        tvNetworkMode = findViewById(R.id.tvNetworkMode)
        swNetworkMode = findViewById(R.id.swNetworkMode)
        tvNetworkModeDesc = findViewById(R.id.tvNetworkModeDesc)
        etWindowsIp = findViewById(R.id.etWindowsIp)
        tvManualStatus = findViewById(R.id.tvManualStatus)
        btnDisconnect = findViewById(R.id.btnDisconnect)
        manualConnectBox = findViewById(R.id.manualConnectBox)

        // 恢复上次选的显示模式（1:1 是用户为了"文字清晰"特意选的，
        // 重启应用就丢掉会很烦）
        // （prefs / calibX / calibY 已在 setupCalibration() 之前读好）
        nativeScaleMode = readNativeScaleMode(prefs)
        swNativeScale.isChecked = nativeScale
        applyNativeScaleUi()

        // 连接方式：先按偏好显示，等服务绑定上再以服务为准同步一次。
        // 不先设的话，面板一打开会先显示"USB"再跳成"网络"，像出了 bug。
        val savedNetMode = prefs.getBoolean(ScreenLinkService.KEY_NETWORK_MODE, ScreenLinkService.DEFAULT_NETWORK_MODE)
        swNetworkMode.isChecked = savedNetMode
        updateNetworkModeDesc(savedNetMode)
        txtHint = findViewById(R.id.txtHint)
        btnSettings = findViewById(R.id.btnSettings)
        waitingHint = findViewById(R.id.waitingHint)
        topBarWrap = findViewById(R.id.topBarWrap)
        detailPanel = findViewById(R.id.detailPanel)
        btnFullscreen = findViewById(R.id.btnFullscreen)

        // 保持屏幕常亮
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        rootView.keepScreenOn = true

        enterImmersiveMode()

        // 点击顶部栏展开/折叠连接信息
        findViewById<View>(R.id.topBar).setOnClickListener {
            swShowDetail.isChecked = !swShowDetail.isChecked
            applyDetailVisibility()
        }

        // 齿轮按钮：打开/关闭设置浮层
        btnSettings.setOnClickListener { toggleSettings() }

        // 引导页里的「设置」按钮
        findViewById<View>(R.id.btnWaitingSettings).setOnClickListener { toggleSettings() }

        findViewById<Button>(R.id.btnCloseSettings).setOnClickListener {
            settingsPanel.visibility = View.GONE
        }

        // 完全退出程序
        findViewById<Button>(R.id.btnExit).setOnClickListener {
            confirmExit()
        }

        // 点击浮层外部关闭
        settingsPanel.setOnClickListener { /* 防止点击穿透 */ }
        rootView.setOnClickListener {
            if (settingsPanel.visibility == View.VISIBLE) settingsPanel.visibility = View.GONE
            if (filesPanel.visibility == View.VISIBLE) filesPanel.visibility = View.GONE
        }

        // 文件传递面板（顶栏「文件」按钮）
        filesPanel.setOnClickListener { /* 防止点击穿透 */ }
        findViewById<Button>(R.id.btnFiles).setOnClickListener { toggleFilesPanel() }
        findViewById<Button>(R.id.btnCloseFiles).setOnClickListener {
            filesPanel.visibility = View.GONE
        }

        // 录屏按钮（顶栏「录」）：点一下开始 / 再点一下停止
        btnRecord = findViewById(R.id.btnRecord)
        btnRecord.setOnClickListener { toggleRecording() }
        btnTabReceived.setOnClickListener { showFilesTab(0) }
        btnTabLocal.setOnClickListener { showFilesTab(1) }
        btnTabPc.setOnClickListener { showFilesTab(2) }
        findViewById<Button>(R.id.btnFilesUp).setOnClickListener { filesGoUp() }
        findViewById<Button>(R.id.btnFilesPickOther).setOnClickListener { launchSendFilePicker() }

        // 手动连接：平板主动连 Windows
        findViewById<Button>(R.id.btnConnectWindows).setOnClickListener {
            val host = etWindowsIp.text?.toString()?.trim() ?: ""
            if (host.isEmpty()) {
                tvManualStatus.text = getString(R.string.manual_need_ip)
                return@setOnClickListener
            }

            // 记住上次填的 IP，下次不用重敲
            // （用 commit：进程被杀时 apply 的异步写入可能丢）
            prefs.edit().putString(KEY_WINDOWS_IP, host).commit()

            val svc = service
            if (svc == null) {
                tvManualStatus.text = getString(R.string.svc_not_started_retry)
                return@setOnClickListener
            }

            if (svc.isConnected) {
                tvManualStatus.text = getString(R.string.manual_already_connected)
                return@setOnClickListener
            }

            tvManualStatus.text = if (svc.connectToWindows(host)) {
                getString(R.string.manual_connecting, host)
            } else {
                getString(R.string.manual_busy)
            }
        }

        // 断开 / 恢复等待（断开后会暂停接受新连接，否则 Windows 一两秒就重连回来）
        btnDisconnect.setOnClickListener {
            val svc = service
            if (svc == null) {
                tvManualStatus.text = getString(R.string.svc_not_started)
                return@setOnClickListener
            }

            if (svc.isPaused) {
                svc.resumeListening()
                tvManualStatus.text = getString(R.string.manual_resumed)
            } else {
                val had = svc.disconnectSession()
                tvManualStatus.text = if (had) {
                    getString(R.string.manual_disconnected)
                } else {
                    getString(R.string.manual_paused_no_conn)
                }
            }
            updateDisconnectButton()
        }

        // 恢复上次填的 Windows IP
        etWindowsIp.setText(prefs.getString(KEY_WINDOWS_IP, "") ?: "")

        // 触摸回传开关
        swTouchReturn.setOnCheckedChangeListener { _, checked ->
            service?.setTouchReturn(checked)
        }

        // 投屏源**勾选列表**（整个桌面 / 主屏 / 副屏）。
        //
        // ⚠️ 用 RadioGroup 而不是 Spinner：连接后列出的屏就是"可以选的"，
        //    直接勾选即可投送，不用再点开下拉框。
        // 监听器只装一次；程序自己设选中项时用 expectedDisplayChoice 忽略回调，
        // 免得"刚连上就无谓地切一次显示器"（解码器重建、画面闪一下）。
        findViewById<RadioGroup>(R.id.rgDisplay)?.setOnCheckedChangeListener { group, checkedId ->
            val choice = displayChoices.firstOrNull { it.viewId == checkedId } ?: return@setOnCheckedChangeListener
            if (expectedDisplayChoice == checkedId) {
                expectedDisplayChoice = null
                return@setOnCheckedChangeListener
            }
            findViewById<TextView>(R.id.tvDisplayDesc)?.text =
                getString(R.string.display_source_current, choice.label)
            service?.requestDisplay(choice.index)
            currentDisplayDeviceName = windowsDisplays.firstOrNull { it.index == choice.index }?.deviceName ?: ""
            updateSecondaryButton()
            Log.i(TAG, "切换投屏源: ${choice.label}")
            // RadioButton 的 id 必须稳定（用带索引的 Constants），见 renderDisplayList
            @Suppress("UNUSED_VARIABLE") val unused = group
        }
        findViewById<Button>(R.id.btnDisplayScan)?.setOnClickListener {
            if (service?.requestDisplayScan() != true) {
                Toast.makeText(this, getString(R.string.display_not_connected), Toast.LENGTH_SHORT).show()
            } else {
                findViewById<TextView>(R.id.tvDisplayDesc)?.text = getString(R.string.display_scan_hint)
            }
        }

        // 界面语言下拉（跟随系统 / 中文 / English）。
        // 必须在 prefs 就绪之后（onCreate 开头已经 getSharedPreferences）。
        setupLanguageSpinner()
        setupColorModeSpinner()
        setupColorReferenceStrip()

        // 连接方式开关（USB / 网络）。
        //
        // 真正的状态在**服务**里（它决定 bind 在 127.0.0.1 还是 0.0.0.0），
        // 这里只负责把用户的意图转过去，然后刷新说明文字。
        swNetworkMode.setOnCheckedChangeListener { _, checked ->
            val svc = service
            if (svc == null) {
                // 服务还没绑定上：先记到偏好里，下次服务启动时读
                prefs.edit().putBoolean(ScreenLinkService.KEY_NETWORK_MODE, checked).commit()
            } else {
                svc.setNetworkMode(checked)
            }
            updateNetworkModeDesc(checked)
            refreshNetworkModeText()
        }

        // 屏幕常亮开关
        swKeepScreenOn.setOnCheckedChangeListener { _, checked ->
            if (checked) {
                window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                rootView.keepScreenOn = true
            } else {
                window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                rootView.keepScreenOn = false
            }
        }

        // 显示连接信息开关
        swShowDetail.setOnCheckedChangeListener { _, _ -> applyDetailVisibility() }


        // 1:1 原始像素显示
        swNativeScale.setOnCheckedChangeListener { _, checked ->
            if (suppressNativeScaleCallback) return@setOnCheckedChangeListener

            // 用户明确表态了：勾 = 强制 1:1，不勾 = 强制铺满（不再自动）
            nativeScaleMode =
                if (checked) VideoGeometry.SCALE_FORCE_NATIVE else VideoGeometry.SCALE_FORCE_FIT
            prefs.edit().putInt(KEY_NATIVE_SCALE, nativeScaleMode).apply()
            applyVideoLayout()
            applyNativeScaleUi()
        }

        // 顶栏的「1:1」快捷按钮：和设置面板里的开关联动。
        //
        // 为什么单独做一个按钮：控制台 1920×1080 投到 3048×2032 的平板上，
        // 横屏铺满 = 放大 1.59×，文字必然发虚。
        // **这不是码率问题**（实测 24 Mbps 和 8 Mbps 的清晰度几乎一样），
        // 唯一的办法是按 1:1 像素显示 —— 而那个开关藏在齿轮设置里，
        // 用户看到"发虚"根本想不到去那里找。
        //
        // ⚠️ 三态循环：**自动 → 强制 1:1 → 强制铺满 → 自动**。
        //    顺序很关键：「自动 → 强制 1:1」这一下画面**不变**（自动模式下
        //    本来就是 1:1），所以**手滑点一下不会把清晰度关掉**。
        //    （之前是"直接取反"，在自动模式下第一次点就切到铺满 —— 反而更糊。）
        findViewById<Button>(R.id.btnNativeScale).setOnClickListener {
            val next = when (nativeScaleMode) {
                VideoGeometry.SCALE_AUTO -> VideoGeometry.SCALE_FORCE_NATIVE
                VideoGeometry.SCALE_FORCE_NATIVE -> VideoGeometry.SCALE_FORCE_FIT
                else -> VideoGeometry.SCALE_AUTO
            }
            nativeScaleMode = next
            prefs.edit().putInt(KEY_NATIVE_SCALE, next).apply()
            applyVideoLayout()
            applyNativeScaleUi()
            Log.i(TAG, "1:1 显示模式: $next")
            Toast.makeText(
                this,
                when (next) {
                    VideoGeometry.SCALE_FORCE_NATIVE -> getString(R.string.toast_native_on)
                    VideoGeometry.SCALE_FORCE_FIT -> getString(R.string.toast_native_off)
                    else -> getString(R.string.toast_native_auto)
                },
                Toast.LENGTH_SHORT
            ).show()
        }

        // 顶栏「副屏」按钮：把平板变成 Windows 的第二块屏幕。
        //
        // 点一下切到副显示器；已经在副屏了就切回主屏 / 整个桌面。
        // Windows 只有一块屏幕时按钮是灰的（updateSecondaryButton 负责）。
        btnSecondary.setOnClickListener { toggleSecondaryDisplay() }

        // 点提示条：小窗模式下先尝试退出小窗；否则切 1:1 原始分辨率
        txtHint.setOnClickListener {
            if (smallWindowMode) {
                exitSmallWindow()
            } else {
                swNativeScale.isChecked = !swNativeScale.isChecked
            }
        }



        // 键盘按钮：弹软键盘，输入转发到 Windows
        findViewById<Button>(R.id.btnKeyboard).setOnClickListener { showSoftKeyboard() }

        // 全屏按钮：隐藏顶栏 + 底部详情栏，让画面占满整屏
        btnFullscreen.setOnClickListener { setFullscreen(true) }

        // Ctrl+Alt+Del 按钮：发安全注意序列
        // （锁屏/安全桌面时特别有用 —— 那是唯一能唤出登录界面的方式）
        btnCad = findViewById(R.id.btnCad)
        btnCad.setOnClickListener {
            service?.sendCtrlAltDel()
            Toast.makeText(this, getString(R.string.toast_cad_sent), Toast.LENGTH_SHORT).show()
        }

        // 设置浮层里的同一个按钮（小窗模式下悬浮按钮可能点不到）
        findViewById<Button>(R.id.btnCadPanel).setOnClickListener {
            service?.sendCtrlAltDel()
            Toast.makeText(this, getString(R.string.toast_cad_sent), Toast.LENGTH_SHORT).show()
        }

        // 远程登录：在 Windows 登录界面上用平板输入用户名/密码
        findViewById<Button>(R.id.btnRemoteLogon).setOnClickListener {
            showRemoteLogonDialog()
        }

        // 发送文件到电脑（平板 -> PC）：SAF 挑文件 -> 走文件传输协议
        findViewById<Button>(R.id.btnSendFile).setOnClickListener { launchSendFilePicker() }

        // 允许用 adb 触发（自动化/远程脚本）：
        //   adb shell am start -n com.screenlink.android/.MainActivity --ez cad true
        //   adb shell am start -n com.screenlink.android/.MainActivity --es text "中文"
        handleCadIntent(intent)
        handleTextIntent(intent)

        // 软键盘输入 -> Windows（含退格：IME 的删除不走按键事件，
        // 必须由 ConsoleInputView 的 InputConnection 转成 VK_BACK）
        val hidden = findViewById<ConsoleInputView>(R.id.hiddenInput)
        consoleInput = hidden
        hidden.onTextToWindows = { text -> service?.sendText(text) }
        hidden.onBackspaceToWindows = { count ->
            repeat(count) {
                service?.sendKey(0x08, 0, true)   // VK_BACK
                service?.sendKey(0x08, 0, false)
            }
        }
        hidden.onVirtualKeyToWindows = { vk ->
            service?.sendKey(vk, 0, true)
            service?.sendKey(vk, 0, false)
        }
        // 「中文由 Windows 组合」模式：原始按键（拼音）直推 Windows
        hidden.onRawKeyToWindows = { event -> forwardKeyToWindows(event.keyCode, event) }

        // 「中文由 Windows 组合」开关（必须在 consoleInput 就绪之后才能挂）
        //
        // 取值和 composeLocally 相反：
        //   开 → composeLocally = false → 只把拼音字母推给 Windows，由 Windows 输入法组合
        //   关 → composeLocally = true  → 平板输入法组合好再送整段中文（默认）
        //
        // 注意顺序：先按偏好设初值，**再**挂监听器 —— 否则设初值那一下就会触发回写。
        swWindowsIme.isChecked = prefs.getBoolean(KEY_WINDOWS_IME, false)
        hidden.composeLocally = !swWindowsIme.isChecked
        swWindowsIme.setOnCheckedChangeListener { _, checked ->
            consoleInput?.composeLocally = !checked
            prefs.edit().putBoolean(KEY_WINDOWS_IME, checked).apply()
        }

        // SurfaceView 默认独占最上层，会盖住同级的普通 View（如"等待连接"引导页）。
        // 等待连接期间把它设为 INVISIBLE：Surface 会被销毁，引导页因此可见；
        // 一旦开始接收画面，applyWaitingHint 会恢复可见，系统重建 Surface，
        // surfaceCreated 里会再次 attachSurface 给解码器。

        // 视频区域尺寸变化（旋转 / 分屏）后重新计算 letterbox
        container.addOnLayoutChangeListener { _, _, _, _, _, _, _, _, _ ->
            applyVideoLayout()
            // 格子位置是按容器宽高算的，容器变了要重排（只改 layoutParams，不动 Surface）
            val summaries = service?.sessionSummaries() ?: emptyList()
            applyGridLayout(shouldShowGrid(summaries.size), summaries.size)
            applyGridCellLayout()
            checkSmallWindow()
        }

        // 首次布局发生在监听器注册之前 → 主动检查一次小窗状态
        android.os.Handler(android.os.Looper.getMainLooper()).postDelayed({
            applyVideoLayout()
            checkSmallWindow()
        }, 800)

        videoView.holder.addCallback(object : android.view.SurfaceHolder.Callback {
            override fun surfaceCreated(holder: android.view.SurfaceHolder) {
                Log.i(TAG, "Surface 已创建")
                bigSurfaceReady = true
                applyDisplayMode()
            }

            override fun surfaceChanged(
                holder: android.view.SurfaceHolder,
                format: Int,
                width: Int,
                height: Int
            ) {
                // 尺寸变化时 Surface 可能被重建，需要重新绑定给解码器
                applyDisplayMode()
            }

            override fun surfaceDestroyed(holder: android.view.SurfaceHolder) {
                Log.i(TAG, "Surface 已销毁")
                bigSurfaceReady = false
                // 先把这块 Surface 从服务里摘掉（别让解码器往死掉的 Surface 上画）
                service?.detachSurface(holder.surface)
                // 再重新分配一次（大 Surface 没了 → 要放大的那一路回格子里 / 摘掉）
                applyDisplayMode()
            }
        })

        // 触摸事件 -> 归一化 -> 回传 Windows
        videoView.setOnTouchListener { v, event ->
            gestureDetector.onTouchEvent(event)
            handleTouchEvent(event)
            // 全屏模式：手指滑到上/下边缘时把对应的栏拉出来
            handleFullscreenEdge(event)
            if (event.actionMasked == MotionEvent.ACTION_UP) {
                // 这里的"点击"实际由 Windows 端处理，这里只做无障碍语义上的补充
                v.performClick()
            }
            true
        }

        requestNotificationPermissionIfNeeded()
        startAndBindService()
    }

    override fun onResume() {
        super.onResume()
        enterImmersiveMode()
        // 重新挂上监听（MIUI 小窗重建 Activity 时旧实例会清空 listener）
        service?.setListener(this@MainActivity)
        startStateRefresh()
        // 录制状态挂在服务上 → Activity 重建后按钮要跟着恢复（别显示成"没在录"）
        updateRecordButton()

        // 从「所有文件访问」设置页回来时，权限可能刚被打开 ——
        // 文件面板开着的话重刷一遍，不然用户看到还是那句"去授权"。
        if (filesPanel.visibility == View.VISIBLE) refreshFilesList()

        // 抢占全屏：如果还是小窗（用户之前把它缩到小窗了，或者别的应用
        // 占了全屏导致我们被塞进小窗），回到前台时再请求一次全屏。
        android.os.Handler(android.os.Looper.getMainLooper()).postDelayed({
            if (isInSmallWindow()) exitSmallWindow()
        }, 500)
    }

    /** Android 10 及以下：普通存储权限申请结果。 */
    override fun onRequestPermissionsResult(
        requestCode: Int, permissions: Array<String>, grantResults: IntArray
    ) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == REQUEST_READ_STORAGE) refreshFilesList()
    }

    /**
     * 定期从服务拉一次当前状态。
     *
     * 兜底机制：万一 listener 因为 Activity 重建而丢失，
     * 界面也能自己恢复，不至于一直停在"等待连接"。
     */
    private fun startStateRefresh() {
        refreshHandler.removeCallbacks(stateRefreshRunnable)
        refreshHandler.post(stateRefreshRunnable)
    }

    private val refreshHandler = Handler(Looper.getMainLooper())

    /**
     * 上一次刷新时的**链路状态指纹**。
     *
     * 用来判断"要不要重新分配 Surface"（单画面 ↔ 四宫格）。
     *
     * ⚠️ 不能每 500ms 都调 [applyDisplayMode]：那会反复重绑 Surface，
     *    导致解码器反复 `setOutputSurface`（画面会闪）。
     *    只有**路数变了**才重绑。
     *
     * 指纹 = 路数 + 焦点会话序号 + 各路 Surface 是否已就绪。
     * 少了任何一项都会漏掉一种变化（比如"掉了一路又同时接上一路"，
     * 路数没变但焦点变了）。
     */
    private var lastLinkSignature = ""

    private val stateRefreshRunnable = object : Runnable {
        override fun run() {
            try {
                service?.currentState()?.let { onLinkState(it) }
                val summaries = service?.sessionSummaries() ?: emptyList()
                // 焦点那一路变了，或者路数变了 → 重新分配 Surface
                val focusId = summaries.firstOrNull { it.focused }?.id ?: 0
                val signature = summaries.size.toString() + ":" + focusId + ":" +
                        summaries.joinToString(",") { "${it.id}:${it.width}x${it.height}" }
                if (signature != lastLinkSignature) {
                    lastLinkSignature = signature
                    applyDisplayMode()
                } else {
                    refreshGridCells()
                    applyGridCellLayout()
                }
                if (drawerOpen) refreshDrawerCurrent()

                // 录制可能被系统停掉（用户在系统 UI 里点了「停止共享」，
                // 或者 App 被切到后台太久被回收授权）→ 按钮要跟着变回「录」。
                updateRecordButton()
            } catch (e: Exception) {
                Log.w(TAG, "刷新状态失败", e)
            }
            refreshHandler.postDelayed(this, 500)
        }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) enterImmersiveMode()
    }

    override fun onDestroy() {
        refreshHandler.removeCallbacks(stateRefreshRunnable)
        unregisterBackInvoked()
        service?.setListener(null)
        service = null
        if (bound) {
            try {
                unbindService(connection)
            } catch (e: Exception) {
                Log.w(TAG, "unbindService 失败", e)
            }
            bound = false
        }

        // ⚠️ 录制挂在 Activity 上（要抓它的窗口），Activity 一销毁就**必须收尾**：
        //    1. 不收尾的话 mp4 缺 moov box（文件打不开，等于白录）；
        //    2. `RecordSink.log` 会一直指着一个已失效的日志句柄，
        //       而服务（活得比 Activity 久）还在往里写 → 日志线程报错 / 丢记录。
        //    所以无论是不是"配置变化导致的重建"，这里都要停 ——
        //    重建后的新 Activity 不会自动接着录（那是另一个窗口了）。
        val rec = recording
        if (rec != null) {
            rec.stop(if (isChangingConfigurations) "界面重建" else "关闭界面")
            com.screenlink.android.record.RecordSink.log = null
            recording = null
        }

        // 旋转屏幕 / 切换语言导致 Activity 重建时不要停止服务（服务负责持续监听端口）
        //
        // ⚠️⚠️ **返回键收起界面时也不能停服务**（2026-12-30 改）：
        //    服务停了 → 平板不再监听 50000 → Windows 端连不上，
        //    而且代理看到「已手动退出」标记就**不再自动拉起 App**
        //    → 用户只看到"连不上"，完全不知道原因。
        //    （返回键最容易被误触：外面一个 KEYCODE_BACK 就把整个会话干掉了。）
        if (!isChangingConfigurations && !recreatingForLanguage && !closingByBack) {
            stopService(Intent(this, ScreenLinkService::class.java))
        }
        super.onDestroy()
    }

    // ------------------------------------------------------------------
    // 服务绑定
    // ------------------------------------------------------------------

    private val connection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName?, binder: IBinder?) {
            val local = binder as? ScreenLinkService.LocalBinder ?: return
            service = local.service
            service?.setListener(this@MainActivity)
            // 服务连上了 → 现在才能把"格子 → Surface"的查询方式告诉它
            registerGridSurfaceProvider()
            // 服务可能晚于 Surface 创建，这里补一次绑定
            applyDisplayMode()

            // 连接方式以**服务**为准（它决定 bind 在哪），
            // 把开关同步成服务的真实状态 —— 否则界面会和实际不一致。
            val netMode = service?.networkMode ?: false
            if (swNetworkMode.isChecked != netMode) {
                swNetworkMode.isChecked = netMode
            }
            updateNetworkModeDesc(netMode)
        }

        override fun onServiceDisconnected(name: ComponentName?) {
            service?.setListener(null)
            service = null
        }
    }

    private fun startAndBindService() {
        val intent = Intent(this, ScreenLinkService::class.java)
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                startForegroundService(intent)
            } else {
                startService(intent)
            }
        } catch (e: Exception) {
            Log.e(TAG, "启动前台服务失败", e)
        }
        bound = try {
            bindService(intent, connection, Context.BIND_AUTO_CREATE)
        } catch (e: Exception) {
            Log.e(TAG, "绑定服务失败", e)
            false
        }
    }

    private fun requestNotificationPermissionIfNeeded() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            if (checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) !=
                PackageManager.PERMISSION_GRANTED
            ) {
                try {
                    requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1001)
                } catch (e: Exception) {
                    Log.w(TAG, "申请通知权限失败", e)
                }
            }
        }
    }

    /**
     * 把平板上的按键转成 Windows 键盘事件。
     *
     * 两条来源：
     *   1. 外接/蓝牙键盘 —— 走 onKeyDown/onKeyUp；
     *   2. 软键盘输入的文本 —— 走 sendText（逐字符注入，不依赖键盘布局）。
     */
    /**
     * 拦截所有按键并转发到 Windows。
     *
     * 用 dispatchKeyEvent 而不是 onKeyDown/onKeyUp：
     * dispatchKeyEvent 发生在 View 分发**之前**，
     * 所以不管焦点在哪个控件上都能拿到按键，不依赖焦点管理。
     */
    override fun dispatchKeyEvent(event: KeyEvent): Boolean {
        // 设置面板开着 / 焦点在输入框上时，按键必须留给界面自己处理。
        // 否则退格键（KEYCODE_DEL）会被转发给 Windows 并被"消费掉"，
        // IP 输入框收不到 → 打错的 IP 删不掉（2026-12-04 实测）。
        if (shouldLetUiHandleKeys()) return super.dispatchKeyEvent(event)

        if (forwardKeyToWindows(event.keyCode, event)) return true
        return super.dispatchKeyEvent(event)
    }

    /**
     * 按键该不该留给界面自己处理（而不是转发给 Windows）。
     *
     * true 的两种情况：
     *   * 设置面板开着 —— 用户正在填 IP、点按钮，不是在操作远程桌面；
     *   * 焦点在某个输入框上 —— 比如「远程登录 Windows」对话框的账号/密码框。
     *
     * `hiddenInput` 是例外：它存在的意义就是"把按键发给 Windows"。
     */
    private fun shouldLetUiHandleKeys(): Boolean {
        if (::settingsPanel.isInitialized && settingsPanel.visibility == View.VISIBLE) return true
        // 文件面板打开时也一样：用户是在选文件，不是在操作远程桌面
        if (::filesPanel.isInitialized && filesPanel.visibility == View.VISIBLE) return true

        val focused = currentFocus ?: return false
        return focused is EditText && focused.id != R.id.hiddenInput
    }

    /** 转发一个按键到 Windows；返回 false 表示这个键不转发。 */
    private fun forwardKeyToWindows(keyCode: Int, event: KeyEvent): Boolean {
        if (keyCode == KeyEvent.KEYCODE_UNKNOWN) return false
        // 系统按键（音量/电源等）不转发
        if (keyCode == KeyEvent.KEYCODE_VOLUME_UP || keyCode == KeyEvent.KEYCODE_VOLUME_DOWN ||
            keyCode == KeyEvent.KEYCODE_POWER || keyCode == KeyEvent.KEYCODE_SLEEP ||
            keyCode == KeyEvent.KEYCODE_WAKEUP || keyCode == KeyEvent.KEYCODE_CAMERA
        ) return false

        val vk = KeyMap.toVk(keyCode)
        val unicode = event.unicodeChar
        if (vk == 0 && (unicode == 0 || unicode == 0xFFFF)) return false

        service?.sendKey(vk, unicode, true)
        service?.sendKey(vk, unicode, false)
        return true
    }

    /**
     * 弹出软键盘，把输入的文本转发到 Windows。
     *
     * 用的方案：给一个隐藏的 EditText 强制打开输入法，
     * 用 TextWatcher 拿到用户输入的字符。
     */
    /**
     * 触摸校准偏移（归一化坐标，0.01 = 视频宽度的 1%）。
     *
     * 为什么需要：不同手机的系统缩放、导航栏宽度、挖孔屏都可能让
     * "手指点的位置"和"Windows 上落点"差一点点（用户反馈"点输入框总是差一点"）。
     * 与其猜是哪一层错了，不如让用户能手动微调 —— 远程控制类软件基本都有这个。
     */
    private var calibX = 0f
    private var calibY = 0f

    /**
     * 绑定触摸校准滑块（横向 / 纵向）。
     *
     * 范围 ±5%（步进 0.1%）：归一化坐标里 0.01 = 视频宽度的 1%，
     * 在 1920 宽的 Windows 屏上就是 19 px —— 正好覆盖用户反馈的"差 50px"这个量级。
     */
    private fun setupCalibration() {
        val seekX = findViewById<android.widget.SeekBar>(R.id.seekCalibX) ?: return
        val seekY = findViewById<android.widget.SeekBar>(R.id.seekCalibY) ?: return
        val desc = findViewById<android.widget.TextView>(R.id.tvCalibDesc) ?: return

        fun apply() {
            calibX = (seekX.progress - CALIB_CENTER) / 1000f
            calibY = (seekY.progress - CALIB_CENTER) / 1000f
            desc.text = getString(R.string.calib_desc, calibX * 100f, calibY * 100f)
            prefs.edit()
                .putFloat(KEY_CALIB_X, calibX)
                .putFloat(KEY_CALIB_Y, calibY)
                .apply()
        }

        // ⚠️ 不能用 SeekBar.setMin()：那是 **API 26** 才有的方法，
        //    而本项目 minSdk = 24，在 Android 7.x 上会 NoSuchMethodError 直接崩。
        //    改成「所有进度都加一个中点偏移」：进度 0..100 对应偏移 -50..+50（即 ±5%）。
        for (s in listOf(seekX, seekY)) {
            s.max = CALIB_CENTER * 2
        }

        // ⚠️ 顺序不能换：**先**恢复两个 progress，**再**调 apply()，**最后**挂监听器。
        //    如果先挂监听器，那么 `seekX.progress = ...` 会立刻触发 apply()，
        //    而此时 seekY.progress 还是 0 → calibY 被算成 -5% 并写回 prefs，
        //    用户上次调好的纵向校准就被静默清掉了。
        seekX.progress = (calibX * 1000f).toInt() + CALIB_CENTER
        seekY.progress = (calibY * 1000f).toInt() + CALIB_CENTER
        apply()

        seekX.setOnSeekBarChangeListener(object : android.widget.SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: android.widget.SeekBar?, p: Int, fromUser: Boolean) { apply() }
            override fun onStartTrackingTouch(sb: android.widget.SeekBar?) {}
            override fun onStopTrackingTouch(sb: android.widget.SeekBar?) {}
        })
        seekY.setOnSeekBarChangeListener(object : android.widget.SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: android.widget.SeekBar?, p: Int, fromUser: Boolean) { apply() }
            override fun onStartTrackingTouch(sb: android.widget.SeekBar?) {}
            override fun onStopTrackingTouch(sb: android.widget.SeekBar?) {}
        })
    }

    /** 功能键行（Tab/Esc/方向键/修饰键）。 */
    private var functionKeyBar: FunctionKeyBar? = null

    /**
     * 建好功能键行，插到视频容器下面。
     *
     * 插在**视频容器之后**：视频容器有 layout_weight=1（占满剩余空间），
     * 功能键行是 wrap_content → 正好落在屏幕最下面。
     */
    private fun setupFunctionKeyBar() {
        val parent = container.parent as? android.widget.LinearLayout ?: return
        val bar = FunctionKeyBar(this)

        // 普通功能键（Windows 虚拟键码）
        bar.addKey("Tab", 0x09)
        bar.addKey("Esc", 0x1B)
        bar.addKey("↑", 0x26)
        bar.addKey("↓", 0x28)
        bar.addKey("←", 0x25)
        bar.addKey("→", 0x27)
        bar.addKey("Home", 0x24)
        bar.addKey("End", 0x23)
        bar.addKey("PgUp", 0x21)
        bar.addKey("PgDn", 0x22)
        bar.addKey("F1", 0x70)
        bar.addKey("F2", 0x71)
        bar.addKey("F12", 0x7B)

        // 修饰键（粘滞：点一下待命，下一个按键带上它，然后自动复位）
        bar.addModifier("Ctrl", MsgType.MOD_CTRL)
        bar.addModifier("Alt", MsgType.MOD_ALT)
        bar.addModifier("Shift", MsgType.MOD_SHIFT)
        bar.addModifier("Win", MsgType.MOD_WIN)

        bar.onKey = { vk ->
            val mods = bar.takeModifiers()
            Log.i(TAG, "功能键 vk=0x${vk.toString(16)} 修饰=$mods")
            service?.sendKey(vk, 0, true, mods)
            service?.sendKey(vk, 0, false, mods)
        }

        // 按键多、屏幕窄 → 放进横向滚动容器，不然右边的键会被截掉
        val scroll = android.widget.HorizontalScrollView(this).apply {
            isHorizontalScrollBarEnabled = false
            addView(bar)
        }
        val idx = parent.indexOfChild(container) + 1
        parent.addView(scroll, idx, android.widget.LinearLayout.LayoutParams(
            android.widget.LinearLayout.LayoutParams.MATCH_PARENT,
            android.widget.LinearLayout.LayoutParams.WRAP_CONTENT
        ))
        functionKeyBar = bar
    }

    // ------------------------------------------------------------------
    // 四宫格（多路同时显示）
    // ------------------------------------------------------------------

    /**
     * 建四宫格的 4 个格子。
     *
     * ⚠️ 格子是**固定 4 个、位置不动**的：
     *    SurfaceView 在 View 树里移动会重建 Surface（surfaceDestroyed → surfaceCreated），
     *    画面会黑一下。所以连了几台就显示几格，其余隐藏 —— 格子本身始终在原地。
     *
     * 格子↔会话的对应由 [applyDisplayMode] 统一算（界面第 N 格 ↔ 第 N 路）。
     */
    private fun setupGrid() {
        gridContainer = findViewById(R.id.gridContainer)
        fullscreenContainer = findViewById(R.id.fullscreenContainer)

        for (slot in 1..4) {
            val cell = layoutInflater.inflate(R.layout.item_grid_cell, gridContainer, false)
            val surface = cell.findViewById<android.view.SurfaceView>(R.id.cellSurface)
            val videoArea = cell.findViewById<android.view.View>(R.id.cellVideoArea)
            val label = cell.findViewById<TextView>(R.id.cellLabel)
            val expand = cell.findViewById<TextView>(R.id.cellExpand)
            val border = cell.findViewById<android.view.View>(R.id.cellFocusBorder)

            // ⚠️ 宽高交给 [applyGridLayout] 算（1/2/3/4 台的排布不一样），
            //    这里只给一个占位的默认尺寸（match_parent = 单台满屏）。
            cell.layoutParams = android.widget.FrameLayout.LayoutParams(
                android.widget.FrameLayout.LayoutParams.MATCH_PARENT,
                android.widget.FrameLayout.LayoutParams.MATCH_PARENT)
            gridContainer.addView(cell)

            val gc = GridCell(cell, surface, videoArea, label, expand, border)
            gridCells.add(gc)

            // Surface 创建/销毁时重新分配一次。
            //
            // ⚠️ 这里**不能**直接 attachSurface(surface, slot) ——
            //    格子序号和会话序号是两回事（会话序号是动态分配的，
            //    断了会复用空闲编号）。真正的对应关系由
            //    [applyDisplayMode] 通过 [bindSurfaces] 统一处理。
            surface.holder.addCallback(object : android.view.SurfaceHolder.Callback {
                override fun surfaceCreated(holder: android.view.SurfaceHolder) {
                    Log.i(TAG, "格子 $slot 的 Surface 已创建")
                    applyDisplayMode()
                }

                override fun surfaceChanged(
                    holder: android.view.SurfaceHolder,
                    format: Int,
                    width: Int,
                    height: Int,
                ) {
                    applyDisplayMode()
                }

                override fun surfaceDestroyed(holder: android.view.SurfaceHolder) {
                    Log.i(TAG, "格子 $slot 的 Surface 已销毁")
                    // 先把这一块 Surface 从服务里摘掉（别让解码器往死掉的 Surface 上画）
                    service?.detachSurface(holder.surface)
                    // 再重新分配一次（单画面模式下，这一路要改用大图）
                    applyDisplayMode()
                }
            })

            // 格子里的触摸 → 回传给**这一路**（四宫格里每台电脑各自独立）
            surface.setOnTouchListener { v, event ->
                val summaries = service?.sessionSummaries() ?: emptyList()
                val s = summaries.getOrNull(slot - 1)
                if (s == null) return@setOnTouchListener true
                // 触摸落在这块画面上 → 焦点切到这一路（键盘/按键跟着走）
                if (event.actionMasked == MotionEvent.ACTION_UP) {
                    focusSession(s.id)
                }
                handleCellTouch(slot - 1, s.id, event)
                true
            }

            // ⛶ = 把这一路放大成单画面（点画面是"操作这台电脑"，⛶ 是"看这台电脑"）
            expand.setOnClickListener {
                val summaries = service?.sessionSummaries() ?: emptyList()
                val s = summaries.getOrNull(slot - 1) ?: return@setOnClickListener
                showSessionExpanded(s.id)
            }
        }
    }

    /** 把焦点切到某一路（键盘/按键发给它），并刷新界面。 */
    private fun focusSession(sessionId: Int) {
        service?.focusSession(sessionId)
        refreshGridCells()
    }

    /**
     * 四宫格某一路的触摸 → 归一化 → 回传给那一台电脑。
     *
     * @param cellIndex 格子序号（0..3）。
     * @param sessionId 这一格对应哪一路。
     *
     * ⚠️ 坐标要按**这一格自己的**视频内容矩形算，不能用主画面的：
     *    每格分辨率不同、格子大小也不同，混用会点错位置。
     */
    private fun handleCellTouch(
        cellIndex: Int,
        sessionId: Int,
        event: MotionEvent,
    ) {
        val kind = when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> InputKind.DOWN
            MotionEvent.ACTION_MOVE -> InputKind.MOVE
            MotionEvent.ACTION_UP -> InputKind.UP
            MotionEvent.ACTION_CANCEL -> InputKind.CANCEL
            else -> -1
        }
        if (kind < 0) return
        val pointer = if (event.actionMasked == MotionEvent.ACTION_MOVE) 0 else event.actionIndex
        if (pointer >= event.pointerCount) return

        val summaries = service?.sessionSummaries() ?: emptyList()
        val s = summaries.getOrNull(cellIndex) ?: return

        // ⚠️ 全部在**格子自己的坐标系**里算（不换算到容器）：
        //    换算到容器再拿格子的 contentRect 去比对 = 两个坐标系混用，
        //    点出来永远是 null（触摸直接被丢掉）。
        val cell = gridCells.getOrNull(cellIndex) ?: return
        val vw = s.width
        val vh = s.height
        if (vw <= 0 || vh <= 0) return

        // 画面区（SurfaceView 的父容器）的尺寸 → letterbox 矩形
        val area = cell.videoArea
        val rect = VideoGeometry.contentRect(area.width, area.height, vw, vh, false)
        // SurfaceView 在画面区里是**居中**的（gravity=CENTER），
        // 它的左上角相对于画面区 = (画面区宽 - 画面宽)/2
        val surf = cell.surface
        val localX = event.getX(pointer) + surf.left
        val localY = event.getY(pointer) + surf.top
        val n = VideoGeometry.normalize(localX, localY, rect) ?: return
        var pressure = event.getPressure(pointer)
        if (pressure <= 0f) pressure = 1f
        // 诊断日志：只在"按下"时记（连续滑动会刷爆日志）。
        // 前 20 条全记，之后每 10 条记一条 —— 与主画面的"触摸链"日志同一套节流。
        if (kind == InputKind.DOWN) {
            _cellTouchCount++
            if (_cellTouchCount <= 20 || _cellTouchCount % 10 == 0) {
                Log.i(TAG, "格子触摸$cellIndex → 会话$sessionId: local=(${localX.toInt()},${localY.toInt()}) " +
                        "rect=(${rect.left.toInt()},${rect.top.toInt()},${rect.width.toInt()},${rect.height.toInt()}) " +
                        "video=${vw}x$vh -> norm=(${n.first},${n.second})")
            }
        }
        service?.sendInputTo(sessionId, kind, n.first, n.second, pressure)
    }

    /** 已记录的格子触摸条数（用来给诊断日志节流）。 */
    private var _cellTouchCount = 0

    /**
     * 告诉服务"第 index 个格子的 Surface 是哪个"。
     *
     * ⚠️ 必须在**服务连上之后**登记 —— `setupGrid()` 跑的时候 `service` 还是 null，
     *    那时候登记等于没登记（服务拿不到格子地址 → 永远绑不上 Surface →
     *    画面全黑）。这是 2026-12-11 实测踩到的坑。
     */
    private fun registerGridSurfaceProvider() {
        service?.setGridSurfacesProvider { index ->
            gridCells.getOrNull(index)?.surface?.holder?.surface
                ?.takeIf { it.isValid }
        }
    }

    /**
     * 按**当前连接数**排布格子。
     *
     * 排布规则（2 列）：
     * - 1 路：满屏（此时正常走单画面，这里只是兜底）
     * - 2 路：左右各一半
     * - 3 路：上排两格，下排一整格
     * - 4 路：标准 2×2
     *
     * 单画面模式（`showGrid = false`）：**所有格子都缩成 1px**，
     * 放在大图底下（被盖住）。它们还在解码，切回四宫格是瞬时的。
     * 放大那一路的格子虽然空着（Surface 给了大图），也一样缩成 1px ——
     * 统一处理，不必区分是哪一路（大图没了它还得回去接着画）。
     *
     * ⚠️ 只改 layoutParams（宽高 + 边距），**绝不 removeView/addView** ——
     *    换父容器 / 出树入树都会销毁 SurfaceView 的 Surface，
     *    画面当场黑掉，还得等下一个 IDR 才恢复。
     *    只改尺寸走的是 surfaceChanged，Surface 活着。
     *
     * ⚠️ 也别用 View.GONE / INVISIBLE 藏格子 —— 同样会销毁 Surface。
     *    缩成 1px 既看不见，又保住了 Surface。
     */
    private fun applyGridLayout(showGrid: Boolean, sessionCount: Int) {
        if (!::gridContainer.isInitialized) return
        val cw = gridContainer.width
        val ch = gridContainer.height
        if (cw <= 0 || ch <= 0) return
        if (sessionCount <= 0) return

        val count = minOf(sessionCount, gridCells.size)

        // 单画面：所有格子缩成 1px（被大图盖住，但 Surface 活着）
        if (!showGrid) {
            for (i in gridCells.indices) {
                val lp = gridCells[i].root.layoutParams
                    as? android.widget.FrameLayout.LayoutParams ?: continue
                if (lp.width != 1 || lp.height != 1 ||
                    lp.leftMargin != 0 || lp.topMargin != 0) {
                    lp.width = 1
                    lp.height = 1
                    lp.leftMargin = 0
                    lp.topMargin = 0
                    lp.gravity = Gravity.TOP or Gravity.LEFT
                    gridCells[i].root.layoutParams = lp
                }
            }
            return
        }

        // 2 列；3 路以上留一点缝，方便看出是几路
        val gap = if (count >= 3) (6 * resources.displayMetrics.density).toInt() else 0
        val halfW = (cw - gap) / 2
        val halfH = (ch - gap) / 2

        // 没连的那几格也缩成 1px（它们本来就没有 Surface，无所谓）
        for (i in count until gridCells.size) {
            val lp = gridCells[i].root.layoutParams
                as? android.widget.FrameLayout.LayoutParams ?: continue
            if (lp.width != 1 || lp.height != 1) {
                lp.width = 1
                lp.height = 1
                lp.gravity = Gravity.TOP or Gravity.LEFT
                gridCells[i].root.layoutParams = lp
            }
        }

        for (i in 0 until count) {
            val lp = gridCells[i].root.layoutParams as? android.widget.FrameLayout.LayoutParams
                ?: continue
            val (w, h, l, t) = when (count) {
                1 -> intArrayOf(cw, ch, 0, 0)
                2 -> if (i == 0) intArrayOf(halfW, ch, 0, 0)
                     else intArrayOf(cw - halfW, ch, halfW, 0)
                3 -> when (i) {
                    0 -> intArrayOf(halfW, halfH, 0, 0)
                    1 -> intArrayOf(cw - halfW, halfH, halfW, 0)
                    else -> intArrayOf(cw, ch - halfH - gap, 0, halfH + gap)
                }
                else -> {
                    val col = i % 2
                    val row = i / 2
                    val left = if (col == 0) 0 else halfW + gap
                    val top = if (row == 0) 0 else halfH + gap
                    val ww = if (col == 0) halfW else cw - halfW - gap
                    val hh = if (row == 0) halfH else ch - halfH - gap
                    intArrayOf(ww, hh, left, top)
                }
            }
            if (lp.width != w || lp.height != h ||
                lp.leftMargin != l || lp.topMargin != t) {
                lp.width = w
                lp.height = h
                lp.leftMargin = l
                lp.topMargin = t
                lp.gravity = Gravity.TOP or Gravity.LEFT
                gridCells[i].root.layoutParams = lp
            }
        }
    }

    /**
     * 把每个格子的 SurfaceView 缩到该路的**视频内容矩形**（letterbox）。
     *
     * ⚠️ 不缩放的话，16:9 的画面会被硬拉到格子的宽高比（变形）。
     *    主画面那边一直是这么做的（[applyVideoLayout]），格子这边要一样。
     *
     * ⚠️ 每路的分辨率可能不同（1920x1080 和 800x600 混着），
     *    所以要**逐格**算，不能共用一个。
     */
    private fun applyGridCellLayout() {
        if (!::gridContainer.isInitialized) return
        val summaries = service?.sessionSummaries() ?: emptyList()
        for (i in gridCells.indices) {
            val cell = gridCells[i]
            val s = summaries.getOrNull(i)
            // letterbox 要按**画面区**的尺寸算（标题条在画面区外面）
            val areaW = cell.videoArea.width
            val areaH = cell.videoArea.height
            if (areaW <= 0 || areaH <= 0) continue
            val vw = s?.width ?: 0
            val vh = s?.height ?: 0
            val lp = cell.surface.layoutParams as? android.widget.FrameLayout.LayoutParams ?: continue
            if (vw <= 0 || vh <= 0) {
                // 还没拿到分辨率 → 先铺满，等有了再 letterbox
                if (lp.width != areaW || lp.height != areaH) {
                    lp.width = areaW
                    lp.height = areaH
                    lp.gravity = Gravity.CENTER
                    cell.surface.layoutParams = lp
                }
                continue
            }
            val rect = VideoGeometry.contentRect(areaW, areaH, vw, vh, false)
            val w = Math.round(rect.width)
            val h = Math.round(rect.height)
            if (lp.width != w || lp.height != h) {
                lp.width = w
                lp.height = h
                lp.gravity = Gravity.CENTER
                cell.surface.layoutParams = lp
            }
        }
    }

    /**
     * 现在到底该显示四宫格吗（和 [applyDisplayMode] 里的判断保持一致）。
     *
     * 1 路时不可能是四宫格；2 路以上按"用户手动切过没有"决定。
     */
    private fun shouldShowGrid(sessionCount: Int): Boolean {
        if (sessionCount < 2) return false
        return if (gridModeUserSet) gridMode else true
    }

    /**
     * 决定用**单画面**还是**四宫格**显示，并重新分配 Surface。
     *
     * - 1 路连接 → 单画面（全屏 + 触摸回传，就是现在的行为）
     * - 2~4 路连接 → 四宫格（每格一路）
     *
     * 用户可以用顶栏的 ▦ 按钮**手动**在两种模式间切换；
     * 也可以点某个格子上的 ⛶ 把那一路**单独放大**（单画面模式，锁定这一路）。
     *
     * ⚠️ 切换时必须**重新绑定 Surface**：单画面模式用大 Surface，
     *    四宫格模式用格子里的 Surface —— 同一个解码器只能输出到一个 Surface。
     */
    private fun applyDisplayMode() {
        val summaries = service?.sessionSummaries() ?: emptyList()

        // 用户手动切过之后，就听用户的（不再按路数自动切）
        val wantGrid = if (gridModeUserSet) gridMode else summaries.size >= 2

        if (wantGrid != gridMode) {
            gridMode = wantGrid
            Log.i(TAG, "显示模式切换为：${if (gridMode) "四宫格（${summaries.size} 路）" else "单画面"}")
        }

        // 真正的"显示方式"：路数不够时格子是空的，那就只能单画面
        val showGrid = shouldShowGrid(summaries.size)

        // ⚠️ **四宫格容器始终 VISIBLE**（即使单画面时也是）。
        //
        //    原因：SurfaceView 一旦不可见（GONE 或 INVISIBLE），
        //    它的 Surface 就被销毁（surfaceDestroyed），
        //    正在解码的那几路当场报 `rendering to non-initialized(obsolete) surface`，
        //    画面全黑；切回来还得等下一个 IDR（最长一个 GOP）。
        //
        //    所以单画面时把格子**缩成 1px**（见 [applyGridLayout]）：
        //    View 还是 VISIBLE，Surface 不销毁，解码器继续跑，
        //    切回四宫格是**瞬时**的（Surface 没重建、解码器没重建）。
        gridContainer.visibility = View.VISIBLE
        // 大图容器：单画面时可见；四宫格时 INVISIBLE（那时没人用它，
        // 它的 Surface 销毁没关系，切回来 surfaceCreated 会重新绑）
        fullscreenContainer.visibility =
            if (showGrid) View.INVISIBLE else View.VISIBLE

        // 用「格子序号 → 会话序号」的对照表交给服务，由它去绑定 Surface。
        //
        // - 四宫格：每一路 → 自己的格子（格子序号 = 在 summaries 里的位置）。
        // - 单画面：要看的那一路 → 大图（videoView），其余人继续在格子里解码。
        //
        // ⚠️ 对照表里**始终包含全部会话**（包括要放大的那一路）：
        //    切到单画面的那一瞬间 `videoView.holder.surface` 可能还没创建好
        //    （surfaceCreated 是异步的）。如果这时把它从格子里摘掉，
        //    它就"既没有大图也没有格子" → 解码器被摘 → 黑屏。
        //    交给服务做"大图优先、无效就退回自己的格子"的兜底。
        //
        // ⚠️ 同一路不能既在格子又在大图（一个解码器只能输出到一个 Surface），
        //    但这是一张**对照表**，真正绑哪块由服务按"大图是否可用"决定。
        val mapping = summaries.map { it.id }
        val bigId = if (!showGrid) {
            when {
                // 锁定的那一路还在 → 用它
                focusSessionId != 0 && summaries.any { it.id == focusSessionId } -> focusSessionId
                // 否则跟焦点；再不行就第一路
                else -> summaries.firstOrNull { it.focused }?.id
                    ?: summaries.firstOrNull()?.id ?: 0
            }
        } else 0
        // ⚠️ 大图 Surface 只在**确实已就绪**时才交出去（见 [bigSurfaceReady]）。
        //    没就绪就先交 null → 服务会把这一路退回它自己的格子继续解码，
        //    等 surfaceCreated 触发的下一次 applyDisplayMode 再切到大图。
        //    这样不会出现"往死 Surface 上画 → 抛异常 → 重建解码器 → 黑一下"。
        val bigSurface = if (bigId != 0 && bigSurfaceReady) {
            videoView.holder.surface?.takeIf { it.isValid }
        } else null
        service?.bindGridSurfaces(mapping, bigId, bigSurface)
        singleModeSessionId = bigId

        applyGridLayout(showGrid, summaries.size)
        refreshGridCells()
        applyGridCellLayout()
        updateGridToggleButton()
        // 单画面的 letterbox 要按"大图那一路"的分辨率算，重新套一次
        if (!showGrid) syncVideoSizeFromFocus(bigId)
        // 抽屉里的模式按钮 / 当前连接列表跟着真实状态走
        updateDrawerModeButtons()
        if (drawerOpen) refreshDrawerCurrent()
    }

    /**
     * 单画面时把 [videoWidth]/[videoHeight] 同步成**大图那一路**的分辨率。
     *
     * ⚠️ 状态是按"焦点"报上来的（[LinkState] 是焦点那一路的快照），
     *    所以放大的是哪一路，letterbox 就得按那一路的宽高比算，
     *    否则 4:3 的画面放进 16:9 的框里会被拉伸。
     */
    private fun syncVideoSizeFromFocus(sessionId: Int) {
        if (sessionId == 0) return
        val summaries = service?.sessionSummaries() ?: return
        val s = summaries.firstOrNull { it.id == sessionId } ?: return
        if (s.width > 0 && s.height > 0 &&
            (s.width != videoWidth || s.height != videoHeight)) {
            videoWidth = s.width
            videoHeight = s.height
            applyVideoLayout()
        }
    }

    /** 顶栏 ▦ 按钮：手动在四宫格 / 单画面之间切换。 */
    private fun updateGridToggleButton() {
        if (!::btnGridToggle.isInitialized) return
        val summaries = service?.sessionSummaries() ?: emptyList()
        // 只有 1 路时切了也看不出区别 → 置灰
        val usable = summaries.size >= 2
        val active = usable && gridMode
        btnGridToggle.isEnabled = usable
        btnGridToggle.background = android.graphics.drawable.ColorDrawable(
            if (active) 0xFF2F6F8F.toInt() else 0x333A3D44.toInt()
        )
        btnGridToggle.alpha = if (usable) 1f else 0.45f
    }

    /**
     * 顶栏 ▦ 按钮被点：手动切模式。
     *
     * ⚠️ 切到单画面时要清掉 [focusSessionId] —— 那个是"⛶ 锁定了某一路"，
     *    用户主动切回单画面时应该跟焦点走，而不是还锁着上一次放大的那一路。
     */
    private fun toggleGridMode() {
        setGridMode(!gridMode)
    }

    /**
     * 切显示模式（顶栏 ▦ 与抽屉里那两个按钮共用）。
     *
     * ⚠️ 切到单画面时要清掉 [focusSessionId] —— 那个是"⛶ 锁定了某一路"，
     *    用户主动切到单画面时应该跟焦点走，而不是还锁着上一次放大的那一路。
     */
    private fun setGridMode(grid: Boolean) {
        val summaries = service?.sessionSummaries() ?: emptyList()
        if (summaries.size < 2) {
            // 1 路时四宫格没有意义，给一句提示而不是静默无反应
            showDrawerStatus(getString(R.string.drawer_mode_need_two))
            updateDrawerModeButtons()
            return
        }
        gridMode = grid
        gridModeUserSet = true
        if (!grid) focusSessionId = 0
        applyDisplayMode()
    }

    /** 刷新四宫格每个格子的标题条 + 焦点框。 */
    private fun refreshGridCells() {
        if (!::gridContainer.isInitialized) return
        val summaries = service?.sessionSummaries() ?: emptyList()
        for (i in gridCells.indices) {
            val cell = gridCells[i]
            val s = summaries.getOrNull(i)
            if (s == null) {
                cell.label.text = getString(R.string.grid_cell_idle, i + 1)
                cell.focusBorder.visibility = View.GONE
                cell.expand.visibility = View.GONE
                continue
            }
            val name = s.title.ifEmpty { s.address.ifEmpty { "#${s.id}" } }
            val res = if (s.width > 0) "${s.width}×${s.height}" else "-"
            cell.label.text = "$name · $res · ${s.fps}fps"
            cell.focusBorder.visibility = if (s.focused) View.VISIBLE else View.GONE
            cell.expand.visibility = View.VISIBLE
        }
    }

    // ------------------------------------------------------------------
    // 左侧滑出的「连接」抽屉
    // ------------------------------------------------------------------

    /** 搭好抽屉：顶栏按钮、遮罩、列表渲染。 */
    private fun setupDrawer() {
        drawerPanel = findViewById(R.id.drawerPanel)
        drawerScrim = findViewById(R.id.drawerScrim)
        drawerCurrentList = findViewById(R.id.drawerCurrentList)
        drawerHistoryList = findViewById(R.id.drawerHistoryList)
        drawerPairedList = findViewById(R.id.drawerPairedList)
        drawerCurrentEmpty = findViewById(R.id.drawerCurrentEmpty)
        drawerHistoryEmpty = findViewById(R.id.drawerHistoryEmpty)
        drawerPairedEmpty = findViewById(R.id.drawerPairedEmpty)
        etDrawerAddress = findViewById(R.id.etDrawerAddress)
        tvDrawerStatus = findViewById(R.id.tvDrawerStatus)

        // 初始状态：抽屉在屏幕外（左移一整个宽度）
        drawerPanel.post {
            drawerPanel.translationX = -drawerPanel.width.toFloat()
        }

        findViewById<Button>(R.id.btnDrawer).setOnClickListener { toggleDrawer() }
        findViewById<Button>(R.id.btnCloseDrawer).setOnClickListener { closeDrawer() }
        drawerScrim.setOnClickListener { closeDrawer() }

        findViewById<Button>(R.id.btnDrawerConnect).setOnClickListener {
            connectFromDrawer()
        }

        // 「显示方式」的两个按钮（和顶栏 ▦ 是同一件事，只是多一个入口）
        btnDrawerGrid = findViewById(R.id.btnDrawerGrid)
        btnDrawerSingle = findViewById(R.id.btnDrawerSingle)
        btnDrawerGrid.setOnClickListener { setGridMode(true) }
        btnDrawerSingle.setOnClickListener { setGridMode(false) }
        findViewById<Button>(R.id.btnDrawerClearHistory).setOnClickListener {
            service?.clearHistory()
            refreshDrawerHistory()
        }
    }

    /** 开/关抽屉。 */
    private fun toggleDrawer() {
        if (drawerOpen) closeDrawer() else openDrawer()
    }

    /** 滑出抽屉。 */
    private fun openDrawer() {
        if (!::drawerPanel.isInitialized) return
        drawerOpen = true
        refreshDrawerCurrent()
        refreshDrawerHistory()
        refreshDrawerPaired()
        updateDrawerModeButtons()

        drawerScrim.visibility = View.VISIBLE
        drawerScrim.alpha = 0f
        drawerScrim.animate().alpha(1f).setDuration(180).start()

        // 从左边滑进来
        drawerPanel.translationX = -drawerPanel.width.toFloat()
        drawerPanel.visibility = View.VISIBLE
        drawerPanel.animate()
            .translationX(0f)
            .setDuration(200)
            .start()
    }

    /** 收回抽屉。 */
    private fun closeDrawer() {
        if (!::drawerPanel.isInitialized || !drawerOpen) return
        drawerOpen = false
        drawerPanel.animate()
            .translationX(-drawerPanel.width.toFloat())
            .setDuration(180)
            .withEndAction { drawerPanel.visibility = View.GONE }
            .start()
        drawerScrim.animate().alpha(0f).setDuration(180)
            .withEndAction { drawerScrim.visibility = View.GONE }
            .start()
    }

    /**
     * 渲染「当前连接」列表。
     *
     * **点一行 = 把这一路放大成单画面**（和格子上的 ⛶ 是同一件事）。
     * 早先点一行只切焦点（键盘/触摸的目标），画面不动 ——
     * 用户点了却"看不出发生了什么"，以为没生效。
     */
    private fun refreshDrawerCurrent() {
        if (!::drawerCurrentList.isInitialized) return
        drawerCurrentList.removeAllViews()
        val summaries = service?.sessionSummaries() ?: emptyList()
        drawerCurrentEmpty.visibility = if (summaries.isEmpty()) View.VISIBLE else View.GONE

        // 现在正被放大显示的是哪一路（只有单画面模式下才有意义）
        val expandedId =
            if (shouldShowGrid(summaries.size)) 0 else singleModeSessionId

        for (s in summaries) {
            val name = s.title.ifEmpty { s.address.ifEmpty { "#${s.id}" } }
            val detail = if (s.width > 0) "${s.width}×${s.height} · ${s.fps}fps" else "-"
            val expanded = s.id == expandedId

            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = android.view.Gravity.CENTER_VERTICAL
                setPadding(10, 12, 10, 12)
                background = android.graphics.drawable.ColorDrawable(
                    if (expanded) 0x5544AA88 else 0x33FFFFFF
                )
                isClickable = true
                isFocusable = true
                contentDescription = getString(R.string.cd_drawer_expand)
            }
            val label = TextView(this).apply {
                text = getString(R.string.drawer_item_current, name, detail)
                setTextColor(0xFFE4E6EB.toInt())
                textSize = 13f
                layoutParams = LinearLayout.LayoutParams(
                    0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f
                )
            }
            row.addView(label)
            if (expanded) {
                row.addView(TextView(this).apply {
                    text = getString(R.string.drawer_badge_expanded)
                    setTextColor(0xFF8FD6C4.toInt())
                    textSize = 11f
                    setPadding(8, 0, 0, 0)
                })
            }
            row.setOnClickListener {
                // 和格子上的 ⛶ 同一套动作：焦点 + 锁定这一路 + 单画面
                showSessionExpanded(s.id)
            }
            val lp = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            )
            lp.bottomMargin = 6
            drawerCurrentList.addView(row, lp)
        }
    }

    /**
     * 把某一路放大成单画面（⛶ 与抽屉里点一行共用）。
     *
     * ⚠️ `gridModeUserSet` 必须置 true：否则 [applyDisplayMode] 会按
     *    「≥2 路自动四宫格」又切回四宫格，用户点了像什么也没发生。
     */
    private fun showSessionExpanded(sessionId: Int) {
        service?.focusSession(sessionId)
        focusSessionId = sessionId
        gridMode = false
        gridModeUserSet = true
        applyDisplayMode()
        if (drawerOpen) closeDrawer()
    }

    /**
     * 抽屉里的「四宫格 / 单画面」两个按钮：按**当前真实模式**高亮。
     *
     * 只有 1 路时「四宫格」置灰（切了也看不出区别）。
     */
    private fun updateDrawerModeButtons() {
        if (!::btnDrawerGrid.isInitialized) return
        val summaries = service?.sessionSummaries() ?: emptyList()
        val canGrid = summaries.size >= 2
        val showingGrid = shouldShowGrid(summaries.size)

        btnDrawerGrid.isEnabled = canGrid
        btnDrawerGrid.alpha = if (canGrid) 1f else 0.4f
        btnDrawerGrid.background = android.graphics.drawable.ColorDrawable(
            if (canGrid && showingGrid) 0xFF2F6F8F.toInt() else 0x333A3D44.toInt()
        )
        btnDrawerSingle.background = android.graphics.drawable.ColorDrawable(
            if (!showingGrid) 0xFF2F6F8F.toInt() else 0x333A3D44.toInt()
        )
    }

    /** 渲染「连过的电脑」历史列表。 */
    private fun refreshDrawerHistory() {
        if (!::drawerHistoryList.isInitialized) return
        drawerHistoryList.removeAllViews()
        val list = service?.historyList() ?: emptyList()
        drawerHistoryEmpty.visibility = if (list.isEmpty()) View.VISIBLE else View.GONE

        for (e in list) {
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = android.view.Gravity.CENTER_VERTICAL
                setPadding(10, 10, 6, 10)
                background = android.graphics.drawable.ColorDrawable(0x26FFFFFF)
                isClickable = true
                isFocusable = true
            }
            val name = TextView(this).apply {
                text = e.display()
                setTextColor(0xFFB8BEC9.toInt())
                textSize = 13f
                layoutParams = LinearLayout.LayoutParams(
                    0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f
                )
            }
            val whenTxt = TextView(this).apply {
                text = formatRelativeTime(e.lastUsedAt)
                setTextColor(0xFF7A7F8C.toInt())
                textSize = 11f
                setPadding(8, 0, 0, 0)
            }
            // 删除按钮
            val del = TextView(this).apply {
                text = "✕"
                setTextColor(0xFF8A909E.toInt())
                textSize = 15f
                setPadding(14, 0, 8, 0)
                isClickable = true
                isFocusable = true
                setOnClickListener {
                    service?.removeHistory(e.host, e.port)
                    refreshDrawerHistory()
                }
            }
            row.addView(name)
            row.addView(whenTxt)
            row.addView(del)
            row.setOnClickListener {
                connectToHistory(e)
            }
            val lp = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            )
            lp.bottomMargin = 6
            drawerHistoryList.addView(row, lp)
        }
    }

    /**
     * 已配对的电脑（网络链路要配对码才能连）。
     *
     * 列表里点一行 = 重连那台电脑（免输码）；「忘掉」= 下次要重新输码。
     */
    private fun refreshDrawerPaired() {
        if (!::drawerPairedList.isInitialized) return
        drawerPairedList.removeAllViews()
        val list = service?.pairedList() ?: emptyList()
        drawerPairedEmpty.visibility = if (list.isEmpty()) View.VISIBLE else View.GONE

        for (p in list) {
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = android.view.Gravity.CENTER_VERTICAL
                setPadding(10, 10, 6, 10)
                background = android.graphics.drawable.ColorDrawable(0x26FFFFFF)
                isClickable = true
                isFocusable = true
            }
            val name = TextView(this).apply {
                text = p.display()
                setTextColor(0xFFB8BEC9.toInt())
                textSize = 13f
                layoutParams = LinearLayout.LayoutParams(
                    0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f
                )
            }
            val meta = TextView(this).apply {
                text = formatRelativeTime(p.pairedAt)
                setTextColor(0xFF7A7F8C.toInt())
                textSize = 11f
                setPadding(8, 0, 0, 0)
            }
            val forget = TextView(this).apply {
                text = getString(R.string.auth_paired_forget)
                setTextColor(0xFF8A909E.toInt())
                textSize = 12f
                setPadding(14, 0, 8, 0)
                isClickable = true
                isFocusable = true
                setOnClickListener {
                    service?.forgetPaired(p.deviceIdHex)
                    refreshDrawerPaired()
                    showDrawerStatus(getString(R.string.auth_paired_forgotten, p.display()))
                }
            }
            row.addView(name)
            row.addView(meta)
            row.addView(forget)
            row.setOnClickListener {
                // 重连：地址可能已经变了，这里只是"再试一次上次那个地址"。
                // 配对本身是按 deviceId 认的，所以连上了就不用再输码。
                val addr = p.address
                if (addr.isNotEmpty() && service?.connectToWindows(addr) == true) {
                    showDrawerStatus(getString(R.string.drawer_connect_ok, addr))
                    closeDrawer()
                } else {
                    showDrawerStatus(getString(R.string.drawer_connect_failed, p.display()))
                }
            }
            val lp = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            )
            lp.bottomMargin = 6
            drawerPairedList.addView(row, lp)
        }
    }

    /**
     * 相对时间（"刚刚 / 5 分钟前 / 2 小时前 / 3 天前"）。
     */
    private fun formatRelativeTime(ts: Long): String {
        val diff = System.currentTimeMillis() - ts
        val min = diff / 60_000L
        val hour = diff / 3_600_000L
        val day = diff / 86_400_000L
        return when {
            min < 1 -> getString(R.string.drawer_history_just_now)
            min < 60 -> getString(R.string.drawer_history_minutes, min.toInt())
            hour < 24 -> getString(R.string.drawer_history_hours, hour.toInt())
            else -> getString(R.string.drawer_history_days, day.toInt())
        }
    }

    /** 点历史条目 → 立刻重连那台电脑。 */
    private fun connectToHistory(e: com.screenlink.android.session.HistoryEntry) {
        val addr = e.display()
        val ok = service?.connectToWindows(addr) ?: false
        if (!ok) {
            showDrawerStatus(getString(R.string.drawer_connect_failed, addr))
            return
        }
        showDrawerStatus(getString(R.string.drawer_connect_ok, addr))
        closeDrawer()
    }

    /** 抽屉里的地址框 → 连接。 */
    private fun connectFromDrawer() {
        val addr = etDrawerAddress.text?.toString()?.trim() ?: ""
        if (addr.isEmpty()) {
            showDrawerStatus(getString(R.string.drawer_connect_failed, addr))
            return
        }
        val ok = service?.connectToWindows(addr) ?: false
        if (!ok) {
            showDrawerStatus(getString(R.string.drawer_connect_failed, addr))
            return
        }
        showDrawerStatus(getString(R.string.drawer_connect_ok, addr))
        etDrawerAddress.setText("")
    }

    /** 在抽屉底部显示一条提示。 */
    private fun showDrawerStatus(msg: String) {
        if (!::tvDrawerStatus.isInitialized) return
        tvDrawerStatus.text = msg
        tvDrawerStatus.visibility = View.VISIBLE
    }

    /**
     * 设置面板里的「界面语言」下拉：跟随系统 / 中文 / English。
     *
     * 选中的值写进 prefs（[LocaleHelper.KEY_LANGUAGE]），然后 `recreate()` 让整个界面
     * 按新语言重建（[attachBaseContext] 会按偏好包装 Configuration）。
     *
     * ⚠️ 回调里先比对"和已保存的一样就返回" —— 设 adapter / setSelection 时
     *    Android 会**异步**回调一次 onItemSelected，不挡住的话一打开面板就无限重建。
     */
    /**
     * 色彩模式（2026-12-25 加）：解码端按哪种 range/matrix 还原 YUV。
     *
     * 用来定位"投到平板上偏灰"发生在哪一层 —— 逐个模式试，看哪种能解对。
     * 取值存在 prefs 里（KEY_COLOR_MODE），解码器建 MediaFormat 时读它。
     */
    private fun setupColorModeSpinner() {
        val spinner = findViewById<Spinner>(R.id.spColorMode) ?: return
        val labels = listOf(
            getString(R.string.color_mode_auto),
            getString(R.string.color_mode_bt601_full),
            getString(R.string.color_mode_bt709_limited),
            getString(R.string.color_mode_bt601_limited),
            getString(R.string.color_mode_unspecified)
        )
        val adapter = ArrayAdapter(this, android.R.layout.simple_spinner_item, labels)
        adapter.setDropDownViewResource(android.R.layout.simple_spinner_dropdown_item)
        spinner.adapter = adapter

        val saved = ColorMode.current(this)
        spinner.setSelection(saved.ordinal, false)

        spinner.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
            override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) {
                val mode = ColorMode.entries.getOrNull(position) ?: return
                if (mode == ColorMode.current(this@MainActivity)) return
                ColorMode.set(this@MainActivity, mode)
                Log.i(TAG, "切换色彩模式: ${mode.name}")

                // 解码器要重建才生效 → 告诉服务重连（它会重建解码器）
                service?.requestDecoderRestart()
            }

            override fun onNothingSelected(parent: AdapterView<*>?) {}
        }
    }

    /**
     * **原样色块对照条**：App 自己画的纯色（**不走视频链路**）。
     *
     * 用途：和视频里的同一颜色同屏对比 ——
     * 色块准、视频偏 ⇒ 问题在视频链路（解码/显示管线）；
     * 两个都偏 ⇒ 问题在屏幕本身 / 系统显示设置（护眼、广色域…）。
     */
    private fun setupColorReferenceStrip() {
        val strip = findViewById<ViewGroup>(R.id.colorRefStrip) ?: return
        strip.removeAllViews()
        // 和我们做对照实验时用的一组纯色一致
        val colors = intArrayOf(
            0xFFFF0000.toInt(),  // 纯红
            0xFF00FF00.toInt(),  // 纯绿
            0xFF0000FF.toInt(),  // 纯蓝
            0xFFFFFFFF.toInt(),  // 白
            0xFF404040.toInt(),  // 25% 灰
            0xFF808080.toInt(),  // 50% 灰
            0xFFC0C0C0.toInt(),  // 75% 灰
            0xFF000000.toInt()   // 黑
        )
        val dp = resources.displayMetrics.density
        colors.forEach { c ->
            val v = View(this)
            v.setBackgroundColor(c)
            val lp = LinearLayout.LayoutParams(0, (36 * dp).toInt())
            lp.weight = 1f
            v.layoutParams = lp
            strip.addView(v)
        }
    }

    private fun setupLanguageSpinner() {
        val spinner = findViewById<Spinner>(R.id.spLanguage) ?: return
        val labels = listOf(
            getString(R.string.lang_system),
            getString(R.string.lang_zh),
            getString(R.string.lang_en)
        )
        val adapter = ArrayAdapter(this, android.R.layout.simple_spinner_item, labels)
        adapter.setDropDownViewResource(android.R.layout.simple_spinner_dropdown_item)
        spinner.adapter = adapter

        val saved = LocaleHelper.savedLanguage(this)
        val pos = LocaleHelper.LANGUAGES.indexOf(saved).let { if (it < 0) 0 else it }
        spinner.setSelection(pos, false)

        spinner.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
            override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) {
                val lang = LocaleHelper.LANGUAGES.getOrNull(position) ?: return
                if (lang == LocaleHelper.savedLanguage(this@MainActivity)) return

                // 用 commit：紧接着就要 recreate()，异步的 apply 可能来不及落盘
                prefs.edit().putString(LocaleHelper.KEY_LANGUAGE, lang).commit()
                Log.i(TAG, "切换界面语言: $lang")

                // 服务**不会**跟着 Activity 重建 → 让它按新语言重发一次前台通知
                service?.refreshNotification()

                // 显式标记：重建期间 onDestroy 不能停服务（见 recreatingForLanguage）
                recreatingForLanguage = true
                recreate()
            }

            override fun onNothingSelected(parent: AdapterView<*>?) {}
        }
    }

    private fun showSoftKeyboard() {
        val input = findViewById<EditText>(R.id.hiddenInput)
        input.text?.clear()
        input.requestFocus()
        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as? InputMethodManager
        imm?.showSoftInput(input, InputMethodManager.SHOW_IMPLICIT)
    }

    // ------------------------------------------------------------------
    // 触摸处理
    // ------------------------------------------------------------------

    private fun handleTouchEvent(event: MotionEvent) {
        val kind = when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> InputKind.DOWN
            MotionEvent.ACTION_MOVE -> InputKind.MOVE
            MotionEvent.ACTION_UP -> InputKind.UP
            MotionEvent.ACTION_CANCEL -> InputKind.CANCEL
            else -> -1
        }
        if (kind < 0) {
            Log.i(TAG, "触摸: 未知 action=${event.actionMasked}")
            return
        }
        val index = if (event.actionMasked == MotionEvent.ACTION_MOVE) 0 else event.actionIndex
        if (index >= event.pointerCount) {
            Log.i(TAG, "触摸: index 越界 index=$index count=${event.pointerCount}")
            return
        }
        val norm = normalizeToContent(event.getX(index), event.getY(index))
        if (norm == null) {
            Log.i(
                TAG,
                "触摸: 落在视频内容之外 raw=(${event.rawX.toInt()},${event.rawY.toInt()}) " +
                    "view=(${event.getX(index).toInt()},${event.getY(index).toInt()}) " +
                    "vv.left=${videoView.left} vv.top=${videoView.top} vv=${videoView.width}x${videoView.height} " +
                    "container=${container.width}x${container.height} " +
                    "rect=${currentContentRect()} video=${videoWidth}x${videoHeight}"
            )
            return
        }
        var pressure = event.getPressure(index)
        if (pressure <= 0f) pressure = 1f
        // ⚠️ 单画面模式下，大画面画的是 singleModeSessionId 那一路 ——
        //    触摸必须发给**它**，不能发给"焦点那一路"（可能已经不是同一台了）。
        if (singleModeSessionId != 0 && gridMode.not()) {
            service?.sendInputTo(singleModeSessionId, kind, norm[0], norm[1], pressure)
        } else {
            service?.sendInput(kind, norm[0], norm[1], pressure)
        }

        // 触摸坐标链诊断（只在按下时记一条，方便核对偏移）
        //
        // ⚠️ 别每次按下都记 —— 用户连续滑动时一分钟能刷几百行，
        //    把真正有用的日志淹掉。前 20 条全记，之后每 10 条记一条。
        if (kind == InputKind.DOWN) {
            _touchChainCount++
            if (_touchChainCount <= 20 || _touchChainCount % 10 == 0) {
                val rect = currentContentRect()
                Log.i(
                    TAG,
                    "触摸链: raw=(${event.rawX.toInt()},${event.rawY.toInt()}) " +
                        "view=(${event.getX(index).toInt()},${event.getY(index).toInt()}) " +
                        "vv.left=${videoView.left} vv.top=${videoView.top} " +
                        "vv=${videoView.width}x${videoView.height} " +
                        "container=${container.width}x${container.height} " +
                        "rect=(${rect.left},${rect.top},${rect.width},${rect.height}) " +
                        "video=${videoWidth}x${videoHeight} -> norm=(${norm[0]},${norm[1]})"
                )
            }
        }

        // 触摸反馈：在按下位置画一个涟漪。
        // 远程控制时"点了到底有没有生效"是最容易不放心的地方，
        // 给一个立刻可见的反馈（对应 Windows 上的鼠标指针）。
        if (kind == InputKind.DOWN) {
            // ⚠️ 涟漪画在**容器**坐标系上（它是 container 的子 View），
            //    而 event.getX 是**视图**坐标 → 必须加上 videoView 的偏移，
            //    否则圆圈会画在手指左边好几十像素的地方。
            showTouchRipple(event.getX(index) + videoView.left,
                            event.getY(index) + videoView.top)
        }
    }

    /**
     * 在触摸点画一个短暂的涟漪（反馈"收到你的点击了"）。
     *
     * 用一个盖在 SurfaceView 上面的透明 View 画 —— SurfaceView 是独立图层，
     * 画在它上面才能看见。
     */
    private fun showTouchRipple(x: Float, y: Float, rightClick: Boolean = false) {
        val overlay = touchOverlay ?: return
        overlay.showRipple(x, y, rightClick)
    }

    /** 已记录的触摸链条数（用来给诊断日志节流）。 */
    private var _touchChainCount = 0

    /** 触摸涟漪层（盖在视频上面）。 */
    private var touchOverlay: TouchRippleView? = null

    /**
     * 把 SurfaceView 内的触摸坐标换算为视频内容内的归一化坐标。
     *
     * 步骤：视图坐标 -> 容器坐标 -> 视频内容矩形（letterbox 后的等比区域）-> [0,1]。
     * 落在黑边（视频内容之外）的点直接丢弃。
     */
    private fun normalizeToContent(viewX: Float, viewY: Float): FloatArray? {
        if (videoWidth <= 0 || videoHeight <= 0) return null
        val containerX = viewX + videoView.left
        val containerY = viewY + videoView.top
        val rect = currentContentRect()
        val n = VideoGeometry.normalize(containerX, containerY, rect) ?: return null
        // 叠加用户校准的偏移（负数 = 往左/往上）
        val x = (n.first + calibX).coerceIn(0f, 1f)
        val y = (n.second + calibY).coerceIn(0f, 1f)
        return floatArrayOf(x, y)
    }



    /** 当前视频内容矩形（等比缩放居中后的区域） */
    private fun currentContentRect(): ContentRect {
        val cw = container.width
        val ch = container.height
        if (cw > 0 && ch > 0) {
            contentRect = VideoGeometry.contentRect(cw, ch, videoWidth, videoHeight, nativeScale)
        }
        return contentRect
    }

    /**
     * 画面实际被放大的倍数 —— **清晰度的直接指标**。
     *
     * 必须按**实际显示在屏幕上的尺寸**算，有两个坑：
     *
     * 1. 画面是等比缩放居中的（letterbox），真实缩放 = 内容矩形宽 / 视频宽，
     *    不能拿整个屏幕的尺寸去除；
     * 2. **MIUI 的小窗是"系统级缩放"的** —— 应用自己的视图仍然是全屏尺寸
     *    （3048 宽），只是系统把整个窗口缩放到 1920 宽显示。
     *    不乘上这个缩放系数，就会误报"放大了 1.6 倍"。
     *
     * > 1 表示画面被放大 → 文字必然发虚（这是**加码率救不回来**的那种模糊）。
     */
    private fun actualUpscale(state: LinkState): Float {
        val vw = if (videoWidth > 0) videoWidth else state.width
        val vh = if (videoHeight > 0) videoHeight else state.height
        if (vw <= 0 || vh <= 0) return state.upscale

        val rect = currentContentRect()
        if (rect.width <= 0f || rect.height <= 0f) return state.upscale

        // 窗口被系统缩放的比例（MIUI 小窗 = 视图尺寸 > 屏幕上的窗口尺寸）
        val windowScale = currentWindowScale()

        val sx = (rect.width * windowScale) / vw
        val sy = (rect.height * windowScale) / vh
        val result = maxOf(sx, sy)
        Log.i(TAG, "upscale: container=${container.width}x${container.height} rect=${rect.width}x${rect.height} " +
                "video=${vw}x${vh} windowScale=$windowScale → $result")
        return result
    }

    /**
     * 当前窗口相对"应用视图尺寸"的显示缩放系数。
     *
     * 全屏时是 1.0。
     *
     * ⚠️ **MIUI 的小窗（freeform）是"系统级缩放"的**：
     * 窗口的**布局尺寸仍然是全屏**（3048 宽），只是显示时被系统缩小到约 1920 宽。
     * 应用内部量到的所有尺寸都是**缩放前**的，所以：
     *   * `currentWindowMetrics.bounds` 报的是布局尺寸（3048），量不出缩放；
     *   * `getLocationOnScreen()` 也是缩放前的位置。
     *
     * 但有个明显的**特征**：这种窗口的 bounds 会**超出屏幕**
     * （比如 left=558、right=3606，而屏幕只有 3048 宽）——
     * 因为它按全屏布局摆位置，再整体缩小显示。
     * 于是真正显示在屏幕上的宽度 = 屏幕宽 - 左边溢出 - 右边溢出，
     * 缩放系数 = 显示宽度 / 布局宽度。
     */
    private fun currentWindowScale(): Float {
        val viewW = container.width
        if (viewW <= 0) return 1f

        return try {
            if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.R) {
                val win = windowManager.currentWindowMetrics.bounds
                val sw = windowManager.maximumWindowMetrics.bounds.width()

                // 窗口超出屏幕右边 = MIUI 的自由小窗（freeform）：
                // 窗口**布局**仍是全屏尺寸（3048 宽，left=558），
                // 但系统把它整体缩小后居中显示在屏幕上（约 1920 宽）。
                // 实测 bounds=Rect(558,318 - 3606,2350)、屏幕=3048 宽。
                //
                // 缩放后的窗口在屏幕上是**居中**的，
                // 所以屏幕上的宽度 = 屏幕宽 - 2×左边距，
                // 而左边距就是布局里的 left（558）。
                if (sw > 0 && win.right > sw && win.left > 0) {
                    val onScreen = sw - 2 * win.left
                    if (onScreen > 0 && win.width() > 0) {
                        return onScreen.toFloat() / win.width().toFloat()
                    }
                }
                1f
            } else {
                1f
            }
        } catch (e: Exception) {
            1f
        }
    }

    /**
     * 检测"小窗 / 分屏"运行状态。
     *
     * MIUI 很容易把应用塞进小窗或分屏里，这时：
     *   * 窗口只占屏幕的一部分（左边露出桌面）；
     *   * 视频又是 1:1 显示（原始分辨率模式），于是画面只占屏幕一半，
     *     看起来"怪怪的"。
     *
     * 这里会尝试用 `setInMultiWindowMode(false)` 退出小窗，
     * 并在退不出去时给出提示。
     */
    private fun checkSmallWindow() {
        if (container.width <= 0) return

        val small = isInSmallWindow()
        smallWindowMode = small

        // ⚠️ **状态没变就别打日志**（2026-12-30 修）：
        //    这个函数每秒都被调一次（布局变化就调），原来每次都打一行
        //    → 日志被刷爆、排查别的问题时根本找不到有用的行。
        if (small != lastSmallWindowState) {
            lastSmallWindowState = small
            Log.i(TAG, "smallWindow check: container=${container.width} 小窗=$small")
        }

        if (small && !smallWindowHintShown) {
            smallWindowHintShown = true
            Log.i(TAG, "检测到小窗/分屏：尝试退出")
            exitSmallWindow()
        } else if (!small) {
            smallWindowHintShown = false
            smallWindowToastShownAt = 0L
        }
    }

    /** 上一次检测到的小窗状态（只为不刷日志）。 */
    private var lastSmallWindowState: Boolean? = null

    /**
     * 当前是不是在小窗/分屏里。
     *
     * ⚠️ **不能只看"视图宽度 / 屏幕宽度"** ——
     *    MIUI 的自由小窗是**系统级缩放**：应用的视图布局仍然是全屏尺寸
     *    （3048 宽），只是整个窗口被系统缩小到约 1920 宽显示。
     *    所以 `container.width / screenWidth` 算出来还是 1.0，**永远判不出小窗**
     *    （这正是以前"自动退出小窗"从来没触发过的原因）。
     *
     * 真正的特征是：**窗口 bounds 超出了屏幕**
     * （left=558、right=3606，而屏幕只有 3048 宽）——
     * 它按全屏布局摆位置，再整体缩小显示。跟 `currentWindowScale()` 用的是同一个信号。
     */
    private fun isInSmallWindow(): Boolean {
        if (container.width <= 0) return false

        // 信号 1：窗口 bounds 超出屏幕（MIUI 自由小窗）
        try {
            if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.R) {
                val win = windowManager.currentWindowMetrics.bounds
                val sw = windowManager.maximumWindowMetrics.bounds.width()
                if (sw > 0 && win.right > sw && win.left > 0) return true
            }
        } catch (e: Throwable) { }

        // 信号 2：视图宽度不到屏幕的 92%（分屏 / 普通小窗）
        val screenW = try {
            if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.S) {
                windowManager.maximumWindowMetrics.bounds.width()
            } else {
                // ⚠️ 不能用 `display` 属性：Activity.getDisplay() 是 **API 30** 才有的，
                //    而 minSdk = 24 —— 之前的写法会让 Android 7~10 上这里直接崩溃。
                //    `windowManager.defaultDisplay` 从 API 1 就有。
                val real = android.util.DisplayMetrics()
                @Suppress("DEPRECATION")
                windowManager.defaultDisplay.getRealMetrics(real)
                real.widthPixels
            }
        } catch (e: Throwable) {
            resources.displayMetrics.widthPixels
        }
        return screenW > 0 && container.width.toFloat() / screenW < 0.92f
    }

    /**
     * 尝试退出小窗 / 分屏，回到全屏。
     *
     * MIUI 的小窗是系统特性，App 只能"请求"退出：
     * `setInMultiWindowMode(false)` + 沉浸式全屏。
     *
     * ⚠️ **一次不一定成功** —— MIUI 有时第一次请求被忽略，
     *    要等窗口重建之后再来一次。所以这里**连着重试几次**，
     *    每次间隔 600 ms（实测第二次就生效了）。
     */
    private fun exitSmallWindow() {
        requestFullscreen()
        smallWindowRetries = 0
        scheduleSmallWindowRetry()
        logFullscreenApis()
    }

    /** 真正去请求全屏（这些全是 @hide API，用反射调）。 */
    private fun requestFullscreen() {
        // ⭐ MIUI 专有：Activity.requestFullscreenMode(int, OutcomeReceiver)
        //   FULLSCREEN_MODE_REQUEST_ENTER = 1  ← 进全屏
        //   FULLSCREEN_MODE_REQUEST_EXIT  = 0  ← 退全屏
        //
        //   这台机器上 setInMultiWindowMode / setInFreeFormMode **根本不存在**
        //   （NoSuchMethodException），只有它能把 MIUI 的「自由小窗」拉回全屏。
        //
        //   参数类型用反射现取（OutcomeReceiver 是内部接口，写死类名容易对不上）。
        var ok = false
        try {
            val m = javaClass.methods.firstOrNull {
                it.name == "requestFullscreenMode" && it.parameterCount == 2
            }
            val enter = javaClass.getField("FULLSCREEN_MODE_REQUEST_ENTER").getInt(null)
            if (m != null) {
                m.invoke(this, enter, null)
                Log.i(TAG, "已请求 MIUI 全屏模式 (requestFullscreenMode($enter))")
                ok = true
            }
        } catch (e: Throwable) {
            Log.w(TAG, "MIUI requestFullscreenMode 失败: ${e.cause?.message ?: e.message}")
        }

        // 分屏 / 自由小窗（别的 ROM 上有这两个）
        for (name in listOf("setInMultiWindowMode", "setInFreeFormMode")) {
            try {
                val m = javaClass.getMethod(name, Boolean::class.javaPrimitiveType)
                m.invoke(this, false)
                Log.i(TAG, "已调用 $name(false)")
            } catch (e: Throwable) {
                // 这个 ROM 上没有，忽略
            }
        }

        enterImmersiveMode()
        if (!ok) Log.w(TAG, "没有可用的全屏 API，只能靠用户手动切")
    }

    /**
     * 打印 Activity 上**实际存在**的全屏相关 API（名字 + 签名）。
     *
     * 留着是为了以后换 ROM 时能快速定位"退出小窗"该调哪个 ——
     * 不同 ROM 上 @hide 方法的名字/签名不一样
     * （这台机器上 `setInMultiWindowMode` / `setInFreeFormMode` 都没有，
     * 只有 MIUI 的 `requestFullscreenMode(int, OutcomeReceiver)`）。
     */
    private fun logFullscreenApis() {
        try {
            val ms = javaClass.methods
                .filter {
                    it.name.contains("Multi", true) || it.name.contains("FreeForm", true) ||
                            it.name.contains("FullScreen", true) || it.name.contains("WindowMode", true)
                }
                .distinctBy { it.name }
                .sortedBy { it.name }
            for (m in ms) {
                Log.i(TAG, "API ${m.name}(${m.parameterTypes.joinToString(", ") { it.simpleName }})")
            }
        } catch (e: Throwable) {
            Log.w(TAG, "枚举全屏 API 失败", e)
        }
    }

    /**
     * 递归地重试退出小窗。
     *
     * 写成函数而不是 `val x = Runnable { ... x ... }` —— 后者会让 Kotlin
     * 在推断类型时碰到自我引用（"recursive problem" / "must be initialized"）。
     */
    private fun scheduleSmallWindowRetry() {
        android.os.Handler(android.os.Looper.getMainLooper()).postDelayed({
            if (smallWindowRetries >= 3) {
                // 还是小窗 → 只能提示用户手动切（见 showSmallWindowFailToast 的说明）
                if (isInSmallWindow()) {
                    showSmallWindowFailToast()
                }
                return@postDelayed
            }
            smallWindowRetries++
            requestFullscreen()
            scheduleSmallWindowRetry()
        }, 600)
    }

    /**
     * 「退不出小窗」的提示 —— **只弹一次**（2026-12-30 修）。
     *
     * ## 为什么只能靠用户手动切
     *
     * ⚠️⚠️ **MIUI 的「自由小窗」没有可用的编程退出接口**（实测这台 ROM）：
     *   * `Activity.setInFreeFormMode(boolean)` —— **不存在**（HyperOS 去掉了）；
     *   * `Activity.setInMultiWindowMode(boolean)` —— **不存在**；
     *   * `Activity.requestFullscreenMode(int, OutcomeReceiver)` —— **调用成功**
     *     （日志「已请求 MIUI 全屏模式」），但**窗口纹丝不动**。
     *   ⇒ 唯一的办法是用户在 MIUI 的**最近任务**里点「全屏」按钮。
     *
     * ## 为什么以前会「反复提示」
     *
     * 以前每次退出小窗失败都弹一次 Toast，而 App 被反复拉起（每次重连都 `am start`）
     * 就变成"连接时不停弹提示"—— 用户体验极差。
     * ⇒ 现在**5 分钟内只弹一次**；并且 App 一旦退出小窗成功，计数立刻清零。
     */
    private fun showSmallWindowFailToast() {
        val now = System.currentTimeMillis()
        if (smallWindowToastShownAt != 0L && now - smallWindowToastShownAt < 5 * 60 * 1000L) return
        smallWindowToastShownAt = now
        Toast.makeText(
            this,
            getString(R.string.toast_small_window_fail),
            Toast.LENGTH_LONG
        ).show()
    }

    /** 上次弹「退不出小窗」提示的时刻（限流用）。 */
    private var smallWindowToastShownAt = 0L

    /** 是否已经提示过小窗（避免反复弹）。 */
    private var smallWindowHintShown = false

    /** 退出小窗的重试次数。 */
    private var smallWindowRetries = 0

    /**
     * 处理 "--es text ..." 的 adb 触发（模拟输入法提交一段文本）。
     *
     * ⚠️ **只在 debug 构建里生效** —— 理由同 [handleCadIntent]：
     * 导出的 Activity 不校验调用方 = 平板上任意 App 都能往 Windows 注入文本。
     */
    private fun handleTextIntent(intent: Intent?) {
        if (!isDebugBuild) return
        val text = intent?.getStringExtra("text") ?: return
        android.os.Handler(android.os.Looper.getMainLooper()).postDelayed({
            service?.sendText(text)
        }, 800)
    }

    // ------------------------------------------------------------------
    // 文件传输：平板 -> PC（SAF 挑文件 -> 走文件传输协议）
    // ------------------------------------------------------------------

    /**
     * 点「发送文件到电脑」：调起系统文件选择器（SAF / ACTION_GET_CONTENT）。
     *
     * 选完回调 [onActivityResult] 里拿到 [android.net.Uri]，再交给
     * [ScreenLinkService.sendFileToWindows] 走 FileBegin/Chunk/End -> FileAck 流程。
     */
    private fun launchSendFilePicker() {
        if (service?.fileTransferActive == true) {
            Toast.makeText(this, getString(R.string.toast_file_transfer_busy), Toast.LENGTH_SHORT).show()
            return
        }
        val intent = Intent(Intent.ACTION_GET_CONTENT).apply { type = "*/*" }
        startActivityForResult(intent, REQUEST_SEND_FILE)
    }

    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)

        // 选了文件夹：记住授权（takePersistableUriPermission），下次直接列
        if (requestCode == REQUEST_PICK_FOLDER) {
            val uri = data?.data
            if (resultCode != RESULT_OK || uri == null) return
            try {
                contentResolver.takePersistableUriPermission(
                    uri,
                    Intent.FLAG_GRANT_READ_URI_PERMISSION
                )
            } catch (e: Exception) {
                Log.w(TAG, "文件夹授权没能持久化: ${e.message}")
            }
            prefs.edit().putString(KEY_SAF_TREE, uri.toString()).apply()
            filesSafStack.clear()
            filesSafStackNames.clear()
            refreshFilesList()
            return
        }

        if (requestCode != REQUEST_SEND_FILE) return
        val uri = data?.data
        if (uri == null) {
            Toast.makeText(this, getString(R.string.toast_file_pick_failed), Toast.LENGTH_SHORT).show()
            return
        }
        val fileName = uri.lastPathSegment?.substringAfterLast('/') ?: "ScreenLink_File"
        sendUriInBackground(uri, fileName)
    }

    /**
     * 后台发送一个 SAF URI（`ACTION_GET_CONTENT` 选中的）。
     *
     * ⚠️ 不能在主线程调 `sendFileToWindows` —— 它是边读边发的阻塞式调用，
     *    选个大视频就会 ANR。
     */
    private fun sendUriInBackground(uri: android.net.Uri, fileName: String) {
        Toast.makeText(this, getString(R.string.files_sending), Toast.LENGTH_SHORT).show()
        val resolver = applicationContext.contentResolver
        Thread {
            val ok = try {
                service?.sendFileToWindows(resolver, uri, fileName) ?: false
            } catch (e: Exception) {
                Log.w(TAG, "发送文件失败: ${e.message}")
                false
            }
            runOnUiThread {
                if (isFinishing || isDestroyed) return@runOnUiThread
                Toast.makeText(
                    this,
                    getString(if (ok) R.string.toast_file_sent else R.string.toast_file_send_failed),
                    Toast.LENGTH_SHORT
                ).show()
            }
        }.apply { isDaemon = true }.start()
    }

    // ------------------------------------------------------------------
    // 录屏（应用内录屏：录本 App 自己的窗口，不需要系统权限）
    // ------------------------------------------------------------------

    /** 当前录制控制器（null = 没在录）。 */
    private var recording: RecordingController? = null

    /**
     * 点顶栏「录」按钮：没在录就开始，正在录就停止。
     *
     * 为什么**不需要**申请系统录屏权限：
     *   这里录的是 ScreenLink 自己的窗口（PixelCopy 抓 View + SurfaceView 的画面），
     *   不是整块屏幕。所以既不用 `createScreenCaptureIntent()`（那个 MIUI 还会多问
     *   一层"共享一个应用 / 整个屏幕"），也不用 Android 14 的 mediaProjection
     *   前台服务类型 —— 零权限、零系统提示。
     *
     * 为什么录的是平板画面而不是 Windows 画面：
     *   要"了解别人在平板上干了什么"，平板屏幕上恰好就是全部线索 ——
     *   投过来的画面 + 四宫格 + 设置面板 + 提示条全在里面。
     */
    private fun toggleRecording() {
        val rec = recording
        if (rec != null && rec.isActive) {
            val videoName = rec.videoPath().substringAfterLast('/')
            rec.stop("用户停止")
            com.screenlink.android.record.RecordSink.log = null
            recording = null
            updateRecordButton()
            Toast.makeText(
                this,
                getString(R.string.toast_record_stopped, videoName.ifEmpty { "-" }),
                Toast.LENGTH_LONG
            ).show()
            return
        }
        val dir = getExternalFilesDir(null)
        if (dir == null) {
            Toast.makeText(this, getString(R.string.toast_record_failed, "存储不可用"), Toast.LENGTH_LONG)
                .show()
            return
        }

        val cal = java.util.Calendar.getInstance()
        val hint = com.screenlink.android.record.RecorderSizing.baseName(
            cal.get(java.util.Calendar.YEAR),
            cal.get(java.util.Calendar.MONTH) + 1,
            cal.get(java.util.Calendar.DAY_OF_MONTH),
            cal.get(java.util.Calendar.HOUR_OF_DAY),
            cal.get(java.util.Calendar.MINUTE),
            cal.get(java.util.Calendar.SECOND),
        )

        val ctl = RecordingController(
            activity = this,
            outputDir = dir,
            onError = { msg ->
                Log.w(TAG, "录制出错: $msg")
                runOnUiThread {
                    Toast.makeText(
                        this,
                        getString(R.string.toast_record_failed, msg),
                        Toast.LENGTH_LONG
                    ).show()
                }
            },
        )

        val err = ctl.start(hint)
        if (err != null) {
            Toast.makeText(this, getString(R.string.toast_record_failed, err), Toast.LENGTH_LONG).show()
            return
        }

        recording = ctl
        // 操作日志的写入点全在服务里 → 把句柄挂到全局槽位
        com.screenlink.android.record.RecordSink.log = ctl.operationLog
        updateRecordButton()
        Toast.makeText(this, getString(R.string.toast_record_started), Toast.LENGTH_SHORT).show()
        Log.i(TAG, "开始录制: ${ctl.videoPath()}")
    }

    /**
     * 按实际录制状态刷按钮样式。
     *
     * 必须在三处调：onResume（Activity 重建后要跟上）、点按钮之后、状态轮询。
     */
    private fun updateRecordButton() {
        if (!::btnRecord.isInitialized) return
        val isRec = recording?.isActive == true
        btnRecord.text = getString(if (isRec) R.string.btn_record_stop else R.string.btn_record)
        btnRecord.setBackgroundColor(if (isRec) 0xCCAA2222.toInt() else 0x33AA3333)
        btnRecord.setTextColor(0xFFE4E6EB.toInt())
    }

    // ------------------------------------------------------------------
    // 文件传递面板（顶栏「文件」按钮）
    //
    // 三个页签：
    //   * 电脑发来的  —— 直接列 App 的接收目录（getExternalFilesDir），点一条发回电脑
    //   * 手机上的    —— 用 SAF 选一个文件夹（记住选择），在里面点文件发到电脑
    //   * 电脑上的    —— 反向浏览：PC 端配置了「共享目录」的话，在这里翻电脑的文件夹，
    //                    点文件就下到平板（落进接收目录，走既有的 FileBegin 链路）
    //
    // ⚠️ 为什么「手机上的」用 SAF、而「电脑上的」只能看共享目录：
    //    SAF 是平板自己给出去的授权，用户选哪个文件夹都行（不受分区存储限制）；
    //    反过来平板**没有**办法列电脑的盘符 —— 那需要 computer 端配合，
    //    见 README 的「反向浏览」一节。
    //    所以只能由用户在 PC 设置里显式列出共享目录（SharedFolders）。
    //    这样语义清晰，也不需要给平板任何"读整台电脑"的能力。
    // ------------------------------------------------------------------

    /** 文件面板里的一行：要么是「电脑发来的」里的一个文件，要么是 SAF 里的一个条目。 */
    private inner class FileRow(
        val name: String,
        val size: Long,
        val isDir: Boolean,
        /** 点「发送到电脑」时执行；返回 false = 发送失败。 */
        val send: (() -> Boolean)? = null,
        /** 目录：点整行进目录。 */
        val enter: (() -> Unit)? = null,
        /**
         * 按钮上的字（默认「发送到电脑」）。
         *
         * 「电脑上的」页签是反向的（点一条 = **下载到平板**），
         * 继续写「发送到电脑」会让用户以为按了会把文件推回电脑。
         */
        val actionLabel: String? = null
    )

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()

    private fun toggleFilesPanel() {
        val showing = filesPanel.visibility != View.VISIBLE
        if (showing) {
            // 两个浮层互斥，同时开着会叠在一起
            settingsPanel.visibility = View.GONE
            filesPanel.visibility = View.VISIBLE
            showFilesTab(filesTab)
        } else {
            filesPanel.visibility = View.GONE
        }
    }

    /**
     * 切文件面板的页签。
     *
     * @param tab 0 = 电脑发来的（接收目录），1 = 手机上的（SAF），2 = 电脑上的（共享目录）。
     */
    private fun showFilesTab(tab: Int) {
        filesTab = tab
        val activeBg = 0x332288FF
        val idleBg = 0x333A3D44
        val activeText = 0xFFE4E6EB.toInt()
        val idleText = 0xFFB8BEC9.toInt()

        btnTabReceived.setBackgroundColor(if (tab == 0) activeBg else idleBg)
        btnTabLocal.setBackgroundColor(if (tab == 1) activeBg else idleBg)
        btnTabPc.setBackgroundColor(if (tab == 2) activeBg else idleBg)
        btnTabReceived.setTextColor(if (tab == 0) activeText else idleText)
        btnTabLocal.setTextColor(if (tab == 1) activeText else idleText)
        btnTabPc.setTextColor(if (tab == 2) activeText else idleText)

        filesDirRow.visibility = if (tab == 0) View.GONE else View.VISIBLE

        // 「选其他文件…」只在两个"本地发送"页签有意义（电脑上的只能下载）
        findViewById<Button>(R.id.btnFilesPickOther).visibility =
            if (tab == 2) View.GONE else View.VISIBLE

        refreshFilesList()
    }

    /** 重新填一遍当前页签的列表。 */
    private fun refreshFilesList() {
        filesList.removeAllViews()
        when (filesTab) {
            0 -> listReceivedFiles()
            2 -> listPcFiles()
            else -> listLocalFiles()
        }
    }

    /**
     * 「手机上的」页签：SAF 目录浏览。
     *
     * 抽出来是因为 [refreshFilesList] 现在要分三路，原来那个 if/else 太长了。
     */
    private fun listLocalFiles() {
        // SAF 的 query 可能很慢（几千个文件的目录要 1~2 秒），
        // 放主线程会 ANR —— 后台查完再回主线程画。
        filesList.removeAllViews()

        // ⚠️ 先提示「所有文件访问」：没有它 PC 端只看得到接收目录
        //    （= 只有电脑自己发过去的文件），整个存储一个都看不到。
        //    这是最容易被忽略的一步 —— 用户装了新版还是"读不到东西"。
        if (!FileBrowser(this).hasAllFilesAccess()) {
            addFilesHint(getString(R.string.files_all_hint))
            addFilesAction(getString(R.string.files_all_grant)) { openAllFilesSettings() }
        }

        val tree = prefs.getString(KEY_SAF_TREE, null)
        if (tree == null) {
            tvFilesDir.text = "—"
            // 授权被撤销过（清数据 / 卸载重装）—— 栈里的旧 docId 已经没意义了
            filesSafStack.clear()
            filesSafStackNames.clear()
            addFilesHint(getString(R.string.files_saf_hint))
            addFilesAction(getString(R.string.files_pick_folder)) { pickSafFolder() }
            return
        }

        val treeUri = android.net.Uri.parse(tree)
        val currentDocId = filesSafStack.lastOrNull()
            ?: runCatching { android.provider.DocumentsContract.getTreeDocumentId(treeUri) }
                .getOrNull()
        if (currentDocId == null) {
            // 授权失效（用户清了应用数据 / 卸载重装 / 撤销授权）
            prefs.edit().remove(KEY_SAF_TREE).apply()
            filesSafStack.clear()
            filesSafStackNames.clear()
            refreshFilesList()
            return
        }

        tvFilesDir.text = filesSafStackNames.joinToString("/").ifEmpty {
            getString(R.string.files_dir_root)
        }

        Thread {
            val entries = querySafChildren(treeUri, currentDocId)
            runOnUiThread {
                if (isFinishing || isDestroyed) return@runOnUiThread
                // 期间用户可能切了页签 / 换了目录，只画还在这个页签的情况
                if (filesTab != 1 || filesPanel.visibility != View.VISIBLE) return@runOnUiThread
                // 也确认目录没变（连点「上一级」两次会同时跑两个查询）
                val nowDocId = filesSafStack.lastOrNull()
                    ?: runCatching { android.provider.DocumentsContract.getTreeDocumentId(treeUri) }
                        .getOrNull()
                if (nowDocId != currentDocId) return@runOnUiThread
                renderSafEntries(treeUri, entries)
            }
        }.apply { isDaemon = true }.start()
    }

    /**
     * 「电脑上的」页签：向电脑发 FileListReq，回包在 [onPcList] 里画。
     *
     * ⚠️ 必须**记下 reqId**：用户连点两次「上一级」会同时发出两个请求，
     *    回包按 reqId 只认最新的那个，否则列表会来回闪。
     */
    private fun listPcFiles() {
        filesList.removeAllViews()

        val relPath = filesPcStack.joinToString("/")
        tvFilesDir.text = filesPcStackNames.joinToString("/").ifEmpty {
            getString(R.string.files_pc_root)
        }

        val svc = service
        if (svc == null) {
            addFilesHint(getString(R.string.files_pc_no_link))
            return
        }

        val reqId = svc.requestPcList(relPath)
        if (reqId == null) {
            addFilesHint(getString(R.string.files_pc_no_link))
            return
        }
        filesPcReqId = reqId
        addFilesHint(getString(R.string.files_pc_loading))
    }

    /**
     * 电脑回了目录列表（服务后台线程 → 这里已经切到主线程）。
     *
     * 过期的回包直接丢掉（reqId 对不上 = 用户已经切走了）。
     */
    private fun renderPcList(
        reqId: String,
        relPath: String,
        roots: List<com.screenlink.android.protocol.BrowseRoot>,
        entries: List<com.screenlink.android.protocol.BrowseEntry>
    ) {
        if (reqId != filesPcReqId) return
        if (filesTab != 2 || filesPanel.visibility != View.VISIBLE) return

        filesList.removeAllViews()

        // 根这一层：电脑返回的是**共享目录列表**（它不暴露盘符）
        if (relPath.isEmpty()) {
            if (roots.isEmpty()) {
                addFilesHint(getString(R.string.files_pc_no_shares))
                return
            }
            for (r in roots) {
                addFileRow(
                    FileRow(
                        name = r.name,
                        size = -1,
                        isDir = true,
                        enter = {
                            filesPcStack.add(r.id)
                            filesPcStackNames.add(r.name)
                            refreshFilesList()
                        }
                    )
                )
            }
            return
        }

        if (entries.isEmpty()) {
            addFilesHint(getString(R.string.files_pc_empty))
            return
        }
        for (e in entries) {
            if (e.isDir) {
                addFileRow(
                    FileRow(
                        name = e.name,
                        size = -1,
                        isDir = true,
                        enter = {
                            filesPcStack.add(e.name)
                            filesPcStackNames.add(e.name)
                            refreshFilesList()
                        }
                    )
                )
            } else {
                addFileRow(
                    FileRow(
                        name = e.name,
                        size = e.size,
                        isDir = false,
                        send = {
                            val svc = service ?: return@FileRow false
                            val ok = svc.requestPcFile(
                                (filesPcStack + e.name).joinToString("/")
                            )
                            if (ok) {
                                filesList.postDelayed({ refreshFilesList() }, 300)
                            }
                            ok
                        },
                        actionLabel = getString(R.string.files_download_to_tablet)
                    )
                )
            }
        }
    }

    /** 把 SAF 查到的条目画成列表（主线程）。 */
    private fun renderSafEntries(treeUri: android.net.Uri, entries: List<SafEntry>) {
        if (entries.isEmpty()) {
            addFilesHint(getString(R.string.files_local_empty))
            return
        }
        for (e in entries) {
            if (e.isDir) {
                addFileRow(
                    FileRow(
                        name = e.name,
                        size = -1,
                        isDir = true,
                        enter = {
                            filesSafStack.add(e.docId)
                            filesSafStackNames.add(e.name)
                            refreshFilesList()
                        }
                    )
                )
            } else {
                val docUri = android.provider.DocumentsContract
                    .buildDocumentUriUsingTree(treeUri, e.docId)
                addFileRow(
                    FileRow(
                        name = e.name,
                        size = e.size,
                        isDir = false,
                        send = {
                            service?.sendFileToWindows(contentResolver, docUri, e.name) ?: false
                        }
                    )
                )
            }
        }
    }

    /** 「电脑发来的」：App 接收目录里的文件（最新在前）。 */
    private fun listReceivedFiles() {
        val dir = getExternalFilesDir(null)
        val files = dir?.listFiles()
            ?.filter {
                // 排除内部标记文件和正在接收中的 .part 临时文件
                it.isFile && it.name != "quit.flag" && !it.name.startsWith(".recv-") &&
                    !it.name.endsWith(".part")
            }
            ?.sortedByDescending { it.lastModified() }
            ?: emptyList()

        if (files.isEmpty()) {
            addFilesHint(getString(R.string.files_received_empty))
            return
        }
        for (f in files) {
            addFileRow(
                FileRow(
                    name = f.name,
                    size = f.length(),
                    isDir = false,
                    send = { service?.sendLocalFileToWindows(f) ?: false }
                )
            )
        }
    }

    /** SAF 一个目录条目。 */
    private class SafEntry(val docId: String, val name: String, val size: Long, val isDir: Boolean)

    private fun querySafChildren(treeUri: android.net.Uri, parentDocId: String): List<SafEntry> {
        val childrenUri =
            android.provider.DocumentsContract.buildChildDocumentsUriUsingTree(treeUri, parentDocId)
        val out = ArrayList<SafEntry>()
        try {
            contentResolver.query(
                childrenUri,
                arrayOf(
                    android.provider.DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                    android.provider.DocumentsContract.Document.COLUMN_DISPLAY_NAME,
                    android.provider.DocumentsContract.Document.COLUMN_MIME_TYPE,
                    android.provider.DocumentsContract.Document.COLUMN_SIZE
                ),
                null, null, null
            )?.use { c ->
                while (c.moveToNext()) {
                    out.add(
                        SafEntry(
                            docId = c.getString(0) ?: continue,
                            name = c.getString(1) ?: "?",
                            size = if (c.isNull(3)) -1L else c.getLong(3),
                            isDir = (c.getString(2) ?: "") ==
                                android.provider.DocumentsContract.Document.MIME_TYPE_DIR
                        )
                    )
                }
            }
        } catch (e: Exception) {
            Log.w(TAG, "列 SAF 目录失败: ${e.message}")
        }
        // 目录在前，同类按名字排
        return out.sortedWith(compareBy({ !it.isDir }, { it.name.lowercase() }))
    }

    private fun filesGoUp() {
        when (filesTab) {
            2 -> {
                // 「电脑上的」：在根层再往上没意义，直接重列（电脑不给盘符列表）
                if (filesPcStack.isEmpty()) {
                    refreshFilesList()
                    return
                }
                filesPcStack.removeAt(filesPcStack.size - 1)
                filesPcStackNames.removeAt(filesPcStackNames.size - 1)
                refreshFilesList()
                return
            }
            0 -> return   // 「电脑发来的」没有目录层级
        }

        if (filesSafStack.isEmpty()) {
            // 已经在树根 —— 再往上就重新选文件夹
            pickSafFolder()
            return
        }
        filesSafStack.removeAt(filesSafStack.size - 1)
        filesSafStackNames.removeAt(filesSafStackNames.size - 1)
        refreshFilesList()
    }

    private fun pickSafFolder() {
        startActivityForResult(
            Intent(Intent.ACTION_OPEN_DOCUMENT_TREE), REQUEST_PICK_FOLDER
        )
    }

    /**
     * 跳「所有文件访问」授权页（Android 11+）。
     *
     * 这个权限**没法用 requestPermissions 申请** —— 必须让用户自己去系统设置里开。
     * 所以只能跳过去，回来时 onResume 里刷新列表（见 refreshFilesList 的调用点）。
     */
    private fun openAllFilesSettings() {
        if (android.os.Build.VERSION.SDK_INT < android.os.Build.VERSION_CODES.R) {
            // Android 10 及以下用普通存储权限
            requestPermissions(
                arrayOf(android.Manifest.permission.READ_EXTERNAL_STORAGE),
                REQUEST_READ_STORAGE
            )
            return
        }
        try {
            startActivity(
                Intent(
                    android.provider.Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION,
                    android.net.Uri.parse("package:$packageName")
                )
            )
        } catch (e: Exception) {
            // 有些 ROM 没有「按应用」的那个页面 → 退回总列表
            try {
                startActivity(Intent(android.provider.Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION))
            } catch (e2: Exception) {
                Toast.makeText(this, getString(R.string.files_all_manual), Toast.LENGTH_LONG).show()
            }
        }
    }

    /** 加一行「空提示」文字。 */
    private fun addFilesHint(text: String) {
        filesList.addView(
            TextView(this).apply {
                this.text = text
                setTextColor(0xFF8A909E.toInt())
                setTextSize(android.util.TypedValue.COMPLEX_UNIT_SP, 12f)
                setPadding(dp(4), dp(10), dp(4), dp(10))
            }
        )
    }

    /** 加一个整宽的次要按钮（选文件夹 / 选其他文件）。 */
    private fun addFilesAction(text: String, onClick: () -> Unit) {
        filesList.addView(
            Button(this).apply {
                this.text = text
                setTextColor(0xFFE4E6EB.toInt())
                setTextSize(android.util.TypedValue.COMPLEX_UNIT_SP, 13f)
                setBackgroundColor(0x3344AA88)
                setOnClickListener { onClick() }
            },
            LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, dp(42)
            ).apply { topMargin = dp(8) }
        )
    }

    /** 加一行文件 / 目录。 */
    private fun addFileRow(row: FileRow) {
        val layout = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(8), dp(6), dp(6), dp(6))
            if (row.enter != null) setOnClickListener { row.enter.invoke() }
        }

        layout.addView(
            TextView(this).apply {
                text = if (row.isDir) "📁  ${row.name}" else row.name
                setTextColor(0xFFE4E6EB.toInt())
                setTextSize(android.util.TypedValue.COMPLEX_UNIT_SP, 13f)
                setSingleLine(true)
                ellipsize = android.text.TextUtils.TruncateAt.MIDDLE
            },
            LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
        )

        if (!row.isDir) {
            layout.addView(
                TextView(this).apply {
                    text = formatFileSize(row.size)
                    setTextColor(0xFF8A909E.toInt())
                    setTextSize(android.util.TypedValue.COMPLEX_UNIT_SP, 11f)
                },
                LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.WRAP_CONTENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT
                ).apply { marginStart = dp(8); marginEnd = dp(8) }
            )

            layout.addView(
                Button(this).apply {
                    text = row.actionLabel ?: getString(R.string.files_send_to_pc)
                    setTextColor(0xFFE4E6EB.toInt())
                    setTextSize(android.util.TypedValue.COMPLEX_UNIT_SP, 12f)
                    setBackgroundColor(0x332288FF)
                    setPadding(dp(12), 0, dp(12), 0)
                    setOnClickListener { sendFromPanel(row) }
                },
                LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.WRAP_CONTENT, dp(34)
                )
            )
        }

        filesList.addView(
            layout,
            LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            )
        )
    }

    /**
     * 点「发送到电脑」：检查状态 -> 发 -> 提示。
     *
     * ⚠️ 发送**必须在后台线程**：`streamToWindows` 是边读边发的阻塞式调用，
     *    100MB 的文件在主线程上跑就是 ANR（几秒内界面完全没反应）。
     */
    private fun sendFromPanel(row: FileRow) {
        val svc = service
        if (svc == null) {
            Toast.makeText(this, getString(R.string.toast_file_send_failed), Toast.LENGTH_SHORT).show()
            return
        }
        if (svc.fileTransferActive) {
            Toast.makeText(this, getString(R.string.toast_file_transfer_busy), Toast.LENGTH_SHORT).show()
            return
        }
        val send = row.send ?: return

        // 连点两下的窗口期只有几十毫秒（service 里 streamToWindows 一开始就置位），
        // 这里不自己动 fileTransferActive（它的 setter 是 private，状态归 service 管）。
        Toast.makeText(this, getString(R.string.files_sending), Toast.LENGTH_SHORT).show()

        Thread {
            val ok = try {
                send.invoke()
            } catch (e: Exception) {
                android.util.Log.w("ScreenLink", "文件面板发送异常: ${e.message}")
                false
            }
            // 成功时 service 会在收到 FileAck（或 120s 超时）时复位，
            // 界面这里不去碰那个标志位。
            runOnUiThread {
                if (isFinishing || isDestroyed) return@runOnUiThread
                // tab 2 = 「电脑上的」：这是**下载到平板**，不是发到电脑
                val okText = if (filesTab == 2) R.string.files_download_ok
                             else R.string.files_sent_ok
                Toast.makeText(
                    this,
                    getString(if (ok) okText else R.string.toast_file_send_failed),
                    Toast.LENGTH_SHORT
                ).show()
            }
        }.apply { isDaemon = true }.start()
    }

    private fun formatFileSize(bytes: Long): String =
        com.screenlink.android.ui.FileSize.format(bytes) ?: getString(R.string.files_size_unknown)

    /**
     * 远程登录对话框：在 Windows 登录界面上用平板输入用户名/密码。
     *
     * Windows 端收到后会写自动登录配置 + 注销会话，
     * 由 Windows 自己完成登录（安全桌面上没法注入输入）。
     */
    private fun showRemoteLogonDialog() {
        val ctx = this
        val pad = android.util.TypedValue.applyDimension(
            android.util.TypedValue.COMPLEX_UNIT_DIP, 8f, resources.displayMetrics).toInt()

        val layout = android.widget.LinearLayout(this).apply {
            orientation = android.widget.LinearLayout.VERTICAL
            setPadding(pad, pad, pad, pad)
        }
        val userBox = android.widget.EditText(this).apply {
            hint = getString(R.string.logon_user_hint)
            setSingleLine()
            // 让输入框先拿到焦点（否则初始焦点在按钮上）
            isFocusableInTouchMode = true
            requestFocus()
        }
        val pwdBox = android.widget.EditText(this).apply {
            hint = getString(R.string.logon_pwd_hint)
            inputType = android.text.InputType.TYPE_CLASS_TEXT or
                android.text.InputType.TYPE_TEXT_VARIATION_PASSWORD
            setSingleLine()
            // 密码框按回车 = 确定（见下面的注释）
            imeOptions = android.view.inputmethod.EditorInfo.IME_ACTION_DONE
        }
        layout.addView(userBox)
        layout.addView(pwdBox)

        val dialog = android.app.AlertDialog.Builder(this)
            .setTitle(getString(R.string.logon_title))
            .setMessage(getString(R.string.logon_message))
            .setView(layout)
            .setPositiveButton(getString(R.string.logon_ok)) { _, _ ->
                val ok = service?.remoteLogon(userBox.text.toString(), pwdBox.text.toString()) == true
                Toast.makeText(
                    ctx,
                    if (ok) getString(R.string.logon_submitted) else getString(R.string.logon_failed),
                    Toast.LENGTH_SHORT
                ).show()
            }
            .setNegativeButton(getString(R.string.action_cancel), null)
            .show()

        // ⚠️ 输入法的「回车」必须落到**确定**上（同配对码对话框）：
        //    默认焦点可能落在「取消」上 → 回车＝取消。
        val okButton = dialog.getButton(android.app.AlertDialog.BUTTON_POSITIVE)
        okButton.isFocusable = false
        dialog.getButton(android.app.AlertDialog.BUTTON_NEGATIVE).isFocusable = false
        pwdBox.setOnEditorActionListener { _, actionId, _ ->
            if (actionId == android.view.inputmethod.EditorInfo.IME_ACTION_DONE ||
                actionId == android.view.inputmethod.EditorInfo.IME_ACTION_GO ||
                actionId == android.view.inputmethod.EditorInfo.IME_ACTION_UNSPECIFIED
            ) {
                okButton.performClick()
                true
            } else {
                false
            }
        }
        userBox.requestFocus()

        // ⚠️ 必须加 FLAG_SECURE —— 不加的话：
        //   ① 系统截屏/录屏（以及 adb shell screencap）会把**明文密码**拍进去；
        //   ② 最近任务的缩略图会把密码框内容固化下来。
        // 投屏产品本来就不该被截屏外传，所以这里对整个窗口都设。
        dialog.window?.addFlags(android.view.WindowManager.LayoutParams.FLAG_SECURE)
    }

    /** 当前是不是小窗/分屏运行（提示用）。 */
    private var smallWindowMode = false

    // ------------------------------------------------------------------
    // 画面布局（letterbox）
    // ------------------------------------------------------------------

    /**
     * 读回 1:1 显示模式的偏好。
     *
     * ⚠️ 老版本存的是 **Boolean**（true=1:1 / false=铺满），新版本存 **Int**（三态）。
     *    `prefs.getInt` 碰到 Boolean 值会抛 ClassCastException —— 所以先看 `all[]`
     *    里的实际类型再取。
     *
     * 老值 false 归到**自动**：那只是当年的默认值，不是用户特意选的；
     * 归到自动之后，"源比屏幕小 → 自动 1:1"才能生效（正是用户要的"字别糊"）。
     */
    private fun readNativeScaleMode(prefs: android.content.SharedPreferences): Int =
        when (val v = prefs.all[KEY_NATIVE_SCALE]) {
            is Boolean -> if (v) VideoGeometry.SCALE_FORCE_NATIVE else VideoGeometry.SCALE_AUTO
            is Int -> v
            else -> VideoGeometry.SCALE_AUTO
        }

    /**
     * 把「1:1」的实际状态同步到设置开关和顶栏按钮。
     *
     * 自动模式下实际状态会随视频分辨率变（源比屏幕小 → 1:1），
     * 所以每次布局变化都要重新同步一次。
     */
    private fun applyNativeScaleUi() {
        val effective = nativeScale
        if (::swNativeScale.isInitialized && swNativeScale.isChecked != effective) {
            suppressNativeScaleCallback = true
            swNativeScale.isChecked = effective
            suppressNativeScaleCallback = false
        }
        if (::btnNativeScale.isInitialized) {
            btnNativeScale.isSelected = effective
            btnNativeScale.setBackgroundColor(
                if (effective) 0xAA00AA55.toInt() else 0x33AA5500
            )
        }
    }

    /**
     * 把 SurfaceView 缩放到视频内容矩形：
     * 这样视频正好铺满 Surface（不被拉伸变形），黑边由容器背景承担。
     */
    private fun applyVideoLayout() {
        if (videoWidth <= 0 || videoHeight <= 0) return
        val cw = container.width
        val ch = container.height
        if (cw <= 0 || ch <= 0) return

        // 实际生效的是不是 1:1（自动模式会随分辨率变）→ 同步开关和按钮
        applyNativeScaleUi()

        val rect = VideoGeometry.contentRect(cw, ch, videoWidth, videoHeight, nativeScale)
        contentRect = rect
        val w = Math.round(rect.width)
        val h = Math.round(rect.height)
        val lp = videoView.layoutParams as? FrameLayout.LayoutParams ?: return
        if (lp.width != w || lp.height != h) {
            lp.width = w
            lp.height = h
            lp.gravity = Gravity.CENTER
            videoView.layoutParams = lp
        }
    }

    /** 应用"显示连接信息"开关：隐藏详情区时画面占满全屏。 */
    private fun applyDetailVisibility() {
        detailVisible = swShowDetail.isChecked
        applyChrome()
    }

    // ------------------------------------------------------------------
    // 全屏模式（顶栏/底栏自动隐藏，跟看视频全屏一样）
    // ------------------------------------------------------------------

    /**
     * 全屏 = 隐藏顶栏和**右侧信息栏**，画面占满整屏。
     *
     * 全屏后**两边都自动隐藏**；手指滑到屏幕**顶部**时顶栏临时出现，
     * 3 秒后再自动藏回去 —— 跟看视频全屏时一个样，不挡画面。
     *
     * 退出全屏：**返回键**，或者滑出顶栏后点「⛶」。
     */
    private fun setFullscreen(on: Boolean) {
        fullscreen = on
        if (on) {
            enterImmersiveMode()
            topBarVisible = false
            bottomBarVisible = false
        } else {
            topBarVisible = true
            bottomBarVisible = true
        }
        applyChrome()
        scheduleChromeHide()
    }

    /** 按当前状态刷新顶栏/右侧信息栏的可见性。 */
    private fun applyChrome() {
        val showTop = !fullscreen || topBarVisible
        val showSide = !fullscreen || bottomBarVisible

        topBarWrap.visibility = if (showTop) View.VISIBLE else View.GONE
        detailPanel.visibility =
            if (showSide && detailVisible) View.VISIBLE else View.GONE
        // 全屏时把功能键行也收起来（画面优先）
        functionKeyBar?.visibility = if (fullscreen) View.GONE else View.VISIBLE
        functionKeyBar?.parent?.let { p ->
            (p as? android.view.View)?.visibility = if (fullscreen) View.GONE else View.VISIBLE
        }
    }

    /** 3 秒后自动把顶栏/详情栏藏回去。 */
    private fun scheduleChromeHide() {
        chromeHideRunnable?.let { rootView.removeCallbacks(it) }
        if (!fullscreen) return

        val r = Runnable {
            if (!fullscreen) return@Runnable
            topBarVisible = false
            bottomBarVisible = false
            applyChrome()
        }
        chromeHideRunnable = r
        rootView.postDelayed(r, CHROME_AUTO_HIDE_MS)
    }

    /**
     * 全屏模式下：手指滑到屏幕顶部/底部时，把对应的那一条拉出来。
     *
     * 只看手指**当前**在哪儿（rawY 是屏幕绝对坐标），
     * 所以从中间往上滑进顶部区域，顶栏就出来了。
     */
    private fun handleFullscreenEdge(event: MotionEvent) {
        if (!fullscreen) return

        val y = event.rawY
        val h = resources.displayMetrics.heightPixels
        var changed = false

        if (y <= edgeZonePx) {
            if (!topBarVisible) { topBarVisible = true; changed = true }
        } else if (y >= h - edgeZonePx) {
            if (!bottomBarVisible) { bottomBarVisible = true; changed = true }
        }

        if (changed) {
            applyChrome()
            scheduleChromeHide()
        }
    }

    /**
     * 返回键的处理顺序（**由内到外**）：
     *   1. 设置面板开着 → 只关面板（不能一下把程序关了）；
     *   2. 全屏模式 → 退出全屏；
     *   3. 都不是 → 交给系统默认行为（结束 Activity）。
     *
     * ⚠️ 之前没有第 1 步：面板开着按返回键，第一下常常被输入框/输入法吃掉
     *    （看起来"没反应"），第二下直接结束 Activity（看起来"程序被关了"）。
     *    —— 这就是"回退键用不了"的真正原因。
     */
    @Deprecated("用返回键：关面板 → 退全屏 → 才退出")
    override fun onBackPressed() = handleBack()

    /** Android 13+ 的预测式返回：系统可能不再调 onBackPressed，这里补一个回调。 */
    private var backCallback: Any? = null

    /** 用 OnBackInvokedDispatcher 注册返回回调（API 33+）。 */
    @android.annotation.TargetApi(android.os.Build.VERSION_CODES.TIRAMISU)
    private fun registerBackInvoked() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) return
        try {
            val cb = object : android.window.OnBackInvokedCallback {
                override fun onBackInvoked() {
                    handleBack()
                }
            }
            onBackInvokedDispatcher.registerOnBackInvokedCallback(
                android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT, cb)
            backCallback = cb
        } catch (e: Throwable) {
            // 老 ROM / 定制系统上可能不可用 —— onBackPressed 仍然兜底
            Log.w(TAG, "注册预测式返回回调失败: ${e.message}")
        }
    }

    @android.annotation.TargetApi(android.os.Build.VERSION_CODES.TIRAMISU)
    private fun unregisterBackInvoked() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.TIRAMISU) return
        val cb = backCallback as? android.window.OnBackInvokedCallback ?: return
        try {
            onBackInvokedDispatcher.unregisterOnBackInvokedCallback(cb)
        } catch (ignored: Throwable) {
        }
        backCallback = null
    }

    /** 返回键的统一处理（onBackPressed 与预测式返回共用）。 */
    private fun handleBack() {
        when {
            // 抽屉开着 → 先关抽屉（不然会直接退出 App）
            drawerOpen -> {
                closeDrawer()
            }
            ::settingsPanel.isInitialized && settingsPanel.visibility == View.VISIBLE -> {
                settingsPanel.visibility = View.GONE
            }
            // 文件面板也是浮层：返回键先关它，别直接退出 App
            ::filesPanel.isInitialized && filesPanel.visibility == View.VISIBLE -> {
                filesPanel.visibility = View.GONE
            }
            fullscreen -> setFullscreen(false)
            else -> {
                // 已经没有东西可退了 → **收起界面**（不是「完全退出」）。
                //
                // ⚠️⚠️ 这里以前调的是 `doExit()`（2026-12-30 改）——
                //    doExit() 会做三件事：写「用户手动退出」标记 + 停服务 + 关界面。
                //    后果是**整个投屏会话断掉而且再也连不上**：
                //    · 平板不再监听 50000 端口 → Windows 端连不上；
                //    · 代理看到标记就**不再自动拉起 App** → 用户只看到"连不上"，
                //      完全不知道要自己去平板上重新打开 App。
                //
                //    而返回键**最容易被误触**（连按两下就到底了）——
                //    实测 2026-12-30：外面发来一个 `KEYCODE_BACK`，
                //    平板 App 立刻自杀（写标记 + 停服务），投屏会话直接断掉。
                //
                // ⇒ 现在：**只关界面**（`closingByBack` 让 onDestroy 不停服务），
                //    服务继续在后台监听 50000 → Windows 端照旧连着；
                //    用户想看画面时从「最近任务」划回来就行。
                //
                //    真的要"退出程序" → 用设置里的「完全退出」按钮（那才写标记）。
                closingByBack = true
                try {
                    finish()
                } catch (e: Throwable) {
                    Log.w(TAG, "收起界面时出错: ${e.message}")
                    @Suppress("DEPRECATION")
                    super.onBackPressed()
                }
            }
        }
    }

    /**
     * 用户是按返回键收起界面的（不是「完全退出」）。
     *
     * ⚠️ 这种情况下**不能停服务** —— 服务停了平板就不再监听 50000，
     *    Windows 端会立刻连不上（而且代理看到「已手动退出」标记就不再自动拉起）。
     */
    private var closingByBack = false

    /** 打开/关闭设置浮层。 */
    /**
     * 完全退出程序。
     *
     * 光 `finish()` 是不够的 —— 服务是**前台服务**（START_STICKY）：
     *   * 通知栏会一直挂着一条"正在监听 127.0.0.1:5000"的常驻通知；
     *   * 端口 5000 还在监听，Windows 端还能连上来。
     * 用户看到的是"程序还在跑"，只有从最近任务里划掉也不干净。
     *
     * 所以要：停服务（撤通知 + 关端口）→ 关 Activity → 清掉最近任务里的卡片。
     */
    private fun confirmExit() {
        val dialog = android.app.AlertDialog.Builder(this)
            .setTitle(getString(R.string.exit_confirm_title))
            .setMessage(getString(R.string.exit_confirm_message))
            .setNegativeButton(getString(R.string.action_cancel), null)
            .setPositiveButton(getString(R.string.action_exit)) { _, _ -> doExit() }
            .create()
        dialog.show()
    }

    private fun doExit() {
        Log.i(TAG, "用户请求完全退出")
        // 先标记「用户主动退出」—— Windows 端重连时就不会再把本 App 拉起来了
        QuitMarker.markQuit(this)
        try {
            service?.shutdown()
        } catch (e: Exception) {
            Log.w(TAG, "停止服务异常", e)
        }
        // onDestroy 里也会 stopService，这里先停一次，确保前台通知立刻撤掉
        try {
            stopService(Intent(this, ScreenLinkService::class.java))
        } catch (e: Exception) {
            Log.w(TAG, "stopService 异常", e)
        }
        finish()
        // 把任务里所有 Activity 都清掉（不留"最近任务"卡片）
        finishAffinity()
    }

    private fun toggleSettings() {
        val showing = settingsPanel.visibility != View.VISIBLE
        if (showing) refreshNetworkModeText()
        settingsPanel.visibility = if (showing) View.VISIBLE else View.GONE
    }

    /**
     * 刷新设置面板底部的「连接方式」说明。
     *
     * 用户最常问的两个问题都能从这里直接看出来：
     *   * "平板 IP 是多少？"（路由器不开广播时需要在 Windows 端手填）
     *   * "现在能不能被连上？"（Wi-Fi 断了 / 客户端隔离 时 IP 会变成 `—`）
     *
     * 网络信息必须在**后台线程**取（`NetworkInterface` 会走系统调用，
     * 主线程上偶发卡几十毫秒），取完再回主线程刷 UI。
     */
    private fun refreshNetworkModeText() {
        tvNetworkMode.text = getString(R.string.net_info_loading)
        Thread {
            val text = try { buildNetworkModeText() }
            catch (e: Exception) { getString(R.string.net_info_failed, e.message ?: "") }
            runOnUiThread {
                if (!isFinishing && !isDestroyed) tvNetworkMode.text = text
            }
        }.apply { isDaemon = true }.start()
    }

    private fun buildNetworkModeText(): String {
        val addr = com.screenlink.android.net.LanAddress.current(this)
        val port = ScreenLinkService.PORT
        val conn = service?.remoteAddress ?: ""
        val netMode = service?.networkMode
            ?: prefs.getBoolean(ScreenLinkService.KEY_NETWORK_MODE, ScreenLinkService.DEFAULT_NETWORK_MODE)

        // ⚠️ 网络信息是在**后台线程**里取的，但 getString 读的是已包装好的资源，
        //    线程安全没问题（Resources 本身是线程安全的）。
        val lines = mutableListOf<String>()
        if (netMode) {
            lines += getString(R.string.net_line_mode_wifi)
            if (addr != null) {
                lines += getString(R.string.net_line_local_addr, addr.ip, port)
                lines += getString(R.string.net_line_autodiscover)
                lines += getString(R.string.net_line_interface, addr.interfaceName)
            } else {
                lines += getString(R.string.net_line_no_addr)
            }
        } else {
            lines += getString(R.string.net_line_mode_usb)
            lines += getString(R.string.net_line_usb_only)
            if (addr != null) {
                lines += getString(R.string.net_line_wifi_connected, addr.ip)
            }
        }

        if (conn.isNotEmpty()) lines += getString(R.string.net_line_current_conn, conn)

        return lines.joinToString("\n")
    }

    /** 断开按钮的文字随「是否已暂停」变化。 */
    private fun updateDisconnectButton() {
        if (!::btnDisconnect.isInitialized) return
        btnDisconnect.text = if (service?.isPaused == true) {
            getString(R.string.action_resume_waiting)
        } else {
            getString(R.string.action_disconnect)
        }
    }

    /** 更新网络模式开关下面那行说明。 */
    private fun updateNetworkModeDesc(enabled: Boolean) {
        tvNetworkModeDesc.text = if (enabled) {
            getString(R.string.net_mode_desc_on)
        } else {
            getString(R.string.net_mode_desc_off)
        }

        // 「手动连接 Windows」是网络模式专属：
        // USB 模式下平板没法主动拨到 Windows（只能靠 adb forward 反过来连），
        // 显示出来只会让人困惑，所以收起来。
        if (::manualConnectBox.isInitialized) {
            manualConnectBox.visibility = if (enabled) View.VISIBLE else View.GONE
        }
    }

    /**
     * 等待连接时显示引导页（告诉用户下一步做什么）；
     * 一旦连上就隐藏，让画面完整占满屏幕。
     *
     * SurfaceView 是独立图层，默认盖在同级的普通 View 之上，
     * 引导页会被遮住。因此等待期间让 SurfaceView 降级到 media overlay 层，
     * 引导页就能显示在其上方；开始接收画面后再恢复为普通层级。
     */
    private fun applyWaitingHint(state: LinkState) {
        val waiting = state.phase == LinkState.Phase.LISTENING ||
                state.phase == LinkState.Phase.IDLE ||
                state.phase == LinkState.Phase.CONNECTING
        // ⚠️ 已经出过画面（有分辨率）时就不能再隐藏 videoView。
        //
        // 隐藏会让 Surface 被销毁 → 正在解码的那一路当场报
        // `rendering to non-initialized(obsolete) surface` → 画面全黑。
        // 服务端在多路连接时可能短暂上报 LISTENING（监听器重建），
        // 这时把正在显示的画面藏掉是**明显错误的**：宁可留一条引导页被盖住的风险。
        val hasPicture = videoWidth > 0 && videoHeight > 0
        val hideVideo = waiting && !hasPicture
        val target = if (waiting) View.VISIBLE else View.GONE
        if (waitingHint.visibility != target) {
            waitingHint.visibility = target
            // 等待时隐藏 SurfaceView，否则它会盖住引导页（SurfaceView 层级最高）。
            // 隐藏会导致 Surface 销毁，surfaceDestroyed 里会 detachSurface；
            // 恢复可见时系统重建 Surface，surfaceCreated 里会重新 attachSurface。
            val vis = if (hideVideo) View.INVISIBLE else View.VISIBLE
            if (videoView.visibility != vis) videoView.visibility = vis
        }
        connected = !waiting
    }

    // ------------------------------------------------------------------
    // 状态栏
    // ------------------------------------------------------------------

    /**
     * 采集源标题（底部信息行里的「源: …」）。
     *
     * ⚠️ Windows 端 Core 把「整个桌面」**写死成中文**发过来（`CaptureTarget.VirtualScreen().Title`）——
     *    Core 是服务 / 代理 / 界面共用的、没有多语言，英文界面下会直接露出中文，
     *    所以这里按当前语言换成本地化文案。
     *    其它标题（窗口标题、显示器名）是用户 / 系统数据，原样显示。
     */
    private fun localizedSourceTitle(raw: String): String =
        if (raw == "整个桌面") getString(R.string.display_whole_desktop) else raw

    override fun onLinkState(state: LinkState) {
        applyWaitingHint(state)
        updateDisconnectButton()

        val newSize = state.width != videoWidth || state.height != videoHeight
        if (newSize && state.width > 0 && state.height > 0) {
            videoWidth = state.width
            videoHeight = state.height
            applyVideoLayout()
        }

        val phaseText = when (state.phase) {
            LinkState.Phase.IDLE -> getString(R.string.phase_idle)
            LinkState.Phase.LISTENING -> getString(R.string.phase_listening)
            LinkState.Phase.CONNECTING -> getString(R.string.phase_connecting)
            LinkState.Phase.CONNECTED -> getString(R.string.phase_connected)
            LinkState.Phase.STREAMING -> getString(R.string.phase_streaming)
            LinkState.Phase.ERROR -> getString(R.string.phase_error)
        }
        val dot = when (state.phase) {
            LinkState.Phase.STREAMING -> "●"
            LinkState.Phase.ERROR -> "▲"
            else -> "○"
        }
        val resolution = if (state.width > 0 && state.height > 0) "${state.width}x${state.height}" else "-"

        // 状态行里带一个小标记，说明 Windows 现在停在登录界面。
        //
        // 以前是在下面弹一条红字「Windows 停在登录界面：平板上的点击/键盘都不生效」——
        // 那句话已经不成立了：远程登录、C-A-D、虚拟 HID 驱动都做完了，
        // 输入能直接进安全桌面，不需要再拿一条红字提醒用户「你得去工位上登录」。
        // 只在顶栏留一个不起眼的标记，想看细节的看这里。
        val loginMark = if (state.secureDesktop) getString(R.string.status_login_mark) else ""

        txtStatus.text = getString(
            R.string.status_line,
            dot, phaseText, resolution, state.fps, state.latencyMs.toInt(), loginMark
        )

        val bitrateText = if (state.bitrate > 0) {
            "%.1f Mbps".format(state.bitrate / 1000000f)
        } else {
            "-"
        }
        val remote = if (state.remote.isNotEmpty()) state.remote else "-"
        val title = if (state.title.isNotEmpty()) localizedSourceTitle(state.title) else "-"
        txtInfo.text = getString(R.string.info_line, remote, bitrateText, state.gopSeconds, title)

        // 第二行：设备名与提示信息
        val dev = if (state.deviceName.isNotEmpty()) state.deviceName else "Android"
        txtDetail.text = getString(R.string.detail_line, dev, state.message)

        // 触摸回传开关与服务端状态保持一致
        if (swTouchReturn.isChecked != service?.touchReturnEnabled) {
            swTouchReturn.isChecked = service?.touchReturnEnabled ?: false
        }

        // 提示（按严重程度排优先级）：
        //  1. 小窗/分屏运行 → 画面只占屏幕的一部分（很容易被误解成"显示不对"）
        //  2. Windows 端采集不到画面 —— 链路是通的但没有帧，白屏/黑屏就是这个原因
        //  3. Windows 会话已断开 —— 点击不会有反应
        //  4. 画面被放大 —— 文字发虚
        //
        // ⚠️ 「画面被放大」的提示以前排在最后，而「停在登录界面」排在最前 ——
        // 控制台停在登录界面时（正是最常投屏的状态）永远只看得到前一条，
        // 用户完全不知道画面被放大了 1.6 倍。
        // 现在改成**可以叠加**：把"画面被放大"的建议拼到主提示后面。
        //
        // 放大倍数按**实际渲染出来的矩形**算（小窗模式下不能按整个屏幕算）。
        val upscale = actualUpscale(state)
        // 两个版本：拼在别的提示后面（带分隔符）/ 单独显示（不带）
        val upscaleAppended = if (upscale > 1.05f && !nativeScale) {
            getString(R.string.hint_upscale_appended, upscale)
        } else ""
        val upscaleAlone = if (upscale > 1.05f && !nativeScale) {
            getString(R.string.hint_upscale, upscale)
        } else ""

        // 「画面被放大」这条提示**只显示 10 秒**就自动消失 ——
        // 它只是个建议，一直挂着很烦人。
        // 时间戳在提示出现时记下，消失条件满足后就不再显示；
        // 用户切到 1:1（提示没了）会把时间戳清零，下次再放大又会提示 10 秒。
        val now = android.os.SystemClock.elapsedRealtime()
        if (upscaleAppended.isEmpty()) {
            upscaleHintSince = 0L
        } else if (upscaleHintSince == 0L) {
            upscaleHintSince = now
        }
        val upscaleExpired = upscaleHintSince != 0L &&
                now - upscaleHintSince >= UPSCALE_HINT_MS
        val upscaleAdvice = if (upscaleExpired) "" else upscaleAppended

        // ⚠️ 提示条现在放在**顶栏下面**（不在画面上），所以文案要短 ——
        //    一行放不下就会被截断，提示反而没用了。
        when {
            smallWindowMode -> {
                txtHint.text = getString(R.string.hint_small_window) + upscaleAdvice
                txtHint.visibility = View.VISIBLE
            }
            state.noPicture -> {
                txtHint.text = getString(R.string.hint_no_picture) + upscaleAdvice
                txtHint.visibility = View.VISIBLE
            }
            state.inputUnavailable -> {
                txtHint.text = getString(R.string.hint_input_unavailable) + upscaleAdvice
                txtHint.visibility = View.VISIBLE
            }
            upscaleAdvice.isNotEmpty() -> {
                // 走到这个分支说明没过期（过期的会被置成空串 → 落到 else 里隐藏）
                txtHint.text = upscaleAlone
                txtHint.visibility = View.VISIBLE
            }
            else -> {
                txtHint.visibility = View.GONE
            }
        }

        // 刚收到「已发送 Ctrl+Alt+Del」的回执 → 弹个 toast 确认
        val cad = service?.cadEvent ?: 0L
        if (cad != lastCadEvent) {
            lastCadEvent = cad
            if (cad != 0L) {
                val failed = service?.cadFailedState == true
                Toast.makeText(
                    this,
                    if (failed) getString(R.string.toast_cad_failed)
                    else getString(R.string.toast_cad_delivered),
                    Toast.LENGTH_LONG
                ).show()
            }
        }
    }

    // ------------------------------------------------------------------
    // 投屏会话选择
    // ------------------------------------------------------------------

    /**
     * Windows 端上报了可投屏的会话列表。
     * 在设置浮层里列出这些会话，点一下就切换过去。
     */
    override fun onSessionsChanged(sessions: List<SessionEntry>) {
        runOnUiThread { renderSessionList(sessions) }
    }

    /**
     * Windows 端上报了显示器列表（主屏 / 副屏）。
     *
     * 填进设置浮层里的下拉框：整个虚拟桌面 + 每个显示器。
     * 选哪个就告诉 Windows 端切到哪个 —— 分辨率变了 Windows 会重发流参数，
     * 平板这边据此重建解码器。
     */
    override fun onDisplaysChanged(displays: List<DisplayEntry>) {
        runOnUiThread { renderDisplayList(displays) }
    }

    /**
     * Windows 报来"当前投的是哪块屏" —— 把勾选挪过去。
     *
     * 只在**真的不同**时才动：renderDisplayList 里也会主动勾，重复勾会互相打架。
     */
    override fun onDisplaySelectionChanged(index: Int) {
        runOnUiThread {
            updateSecondaryButton()
            val target = displayChoices.firstOrNull { it.index == index } ?: return@runOnUiThread
            val group = findViewById<RadioGroup>(R.id.rgDisplay) ?: return@runOnUiThread
            if (group.checkedRadioButtonId == target.viewId) return@runOnUiThread
            expectedDisplayChoice = target.viewId
            group.check(target.viewId)
            if (expectedDisplayChoice == target.viewId) expectedDisplayChoice = null
            findViewById<TextView>(R.id.tvDisplayDesc)?.text =
                getString(R.string.display_source_current, target.label)
        }
    }

    override fun onFileReceived(fileName: String, fileSize: Long, savedPath: String) {
        runOnUiThread {
            Toast.makeText(this@MainActivity, getString(R.string.toast_file_received, fileName), Toast.LENGTH_LONG).show()
        }
    }

    override fun onFileSent(fileName: String, savedPath: String) {
        runOnUiThread {
            Toast.makeText(this@MainActivity, getString(R.string.toast_file_sent), Toast.LENGTH_SHORT).show()
        }
    }

    /**
     * 接收电脑发来的文件失败（存储不可用 / 写盘失败 / 超限中止）。
     *
     * 以前这条路径完全静默 —— 对端等到 120 秒超时，用户只看到「传输中」消失、
     * 文件没出现。现在至少给一条明确的提示。
     */
    override fun onFileReceiveFailed(fileName: String, reason: String) {
        runOnUiThread {
            Toast.makeText(
                this@MainActivity,
                getString(R.string.toast_file_receive_failed, reason),
                Toast.LENGTH_LONG
            ).show()
            // 只有「电脑发来的」页签开着时才刷新（否则白白重建一遍视图）
            if (::filesPanel.isInitialized && filesPanel.visibility == View.VISIBLE &&
                filesTab == 0
            ) {
                refreshFilesList()
            }
        }
    }

    /** 平板发到电脑的文件没被收下（对端回了空路径的 FileAck）。 */
    override fun onFileSendFailed(fileName: String, reason: String) {
        runOnUiThread {
            Toast.makeText(this@MainActivity, reason, Toast.LENGTH_LONG).show()
        }
    }

    /**
     * 电脑回了目录列表（平板浏览电脑文件）。
     *
     * 服务已经在主线程投递（mainHandler.post），这里只是转给渲染函数。
     */
    override fun onPcList(
        reqId: String,
        relPath: String,
        roots: List<com.screenlink.android.protocol.BrowseRoot>,
        entries: List<com.screenlink.android.protocol.BrowseEntry>
    ) {
        renderPcList(reqId, relPath, roots, entries)
    }

    /**
     * 网络链路配对认证失败。
     *
     * 只有 `NOT_PAIRED` / `KEY_MISMATCH` 需要弹窗让用户输配对码；
     * 其余（版本不匹配、被限速）只提示，输码也没用。
     */
    override fun onAuthFailed(result: Int, message: String) {
        runOnUiThread {
            when (result) {
                com.screenlink.android.protocol.AuthResult.NOT_PAIRED,
                com.screenlink.android.protocol.AuthResult.KEY_MISMATCH -> {
                    showPairingDialog()
                }
                else -> {
                    val text = message.ifEmpty { getString(R.string.auth_err_generic) }
                    Toast.makeText(this@MainActivity, text, Toast.LENGTH_LONG).show()
                }
            }
        }
    }

    private var pairingDialog: android.app.AlertDialog? = null

    /**
     * 弹窗让用户输入配对码（网络链路第一次连某台电脑时）。
     *
     * 提交后**不主动重连**：服务和这台电脑的连接已经被 `failAuth` 关掉了，
     * Windows 发现断开后 1~5 秒会自己重连，那次握手就会带上正确密钥。
     * 主动去连会多造一条链路（Windows 那条的 finally 还在跑，两条争 session）。
     */
    private fun showPairingDialog() {
        if (isFinishing || isDestroyed) return
        // 已经弹着就别叠（Windows 每 1~5 秒重连一次，会把窗口叠成一摞）
        if (pairingDialog?.isShowing == true) return

        val peer = service?.lastAuthFailedPeerLabel().orEmpty()
        val pad = dp(8)
        val layout = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad, pad, pad)
        }
        val codeBox = EditText(this).apply {
            hint = getString(R.string.auth_dialog_hint)
            inputType = android.text.InputType.TYPE_CLASS_NUMBER
            filters = arrayOf(android.text.InputFilter.LengthFilter(6))
            setSingleLine()
            // ⚠️ 输入法的「回车」= IME_ACTION_DONE。
            //    不显式声明的话，按回车会走对话框的**默认按钮**，
            //    而这里默认焦点常常落在「取消」上 → 回车＝取消（用户实测踩到过）。
            imeOptions = android.view.inputmethod.EditorInfo.IME_ACTION_DONE
            textSize = 22f
            gravity = android.view.Gravity.CENTER
            letterSpacing = 0.35f
            // 让输入框**先拿到焦点**（否则初始焦点在按钮上，回车会点「取消」）
            isFocusableInTouchMode = true
            requestFocus()
        }
        layout.addView(codeBox)

        val dialog = android.app.AlertDialog.Builder(this)
            .setTitle(getString(R.string.auth_dialog_title))
            .setMessage(getString(R.string.auth_dialog_message, peer))
            .setView(layout)
            .setPositiveButton(getString(R.string.auth_dialog_ok), null)
            .setNegativeButton(getString(R.string.auth_dialog_cancel), null)
            .create()

        dialog.setOnShowListener {
            // 自己接管"确定"：输错了**不关窗**（关了用户还要重新等重连）
            val okButton = dialog.getButton(android.app.AlertDialog.BUTTON_POSITIVE)
            okButton.setOnClickListener {
                val code = codeBox.text?.toString()?.trim().orEmpty()
                if (!com.screenlink.android.net.LinkAuth.isValidCode(code)) {
                    codeBox.error = getString(R.string.auth_code_invalid)
                    return@setOnClickListener
                }
                // ⚠️ 服务没绑上（界面刚重建 / 服务被系统回收）时**不能**静默关窗：
                //    以前 `service?.submitPairingCode(code)` 是个空调用，用户看到
                //    "正在校验配对码…"，实际上什么都没发生，下一次重连又弹配对框 ——
                //    这就是"输了码还是一直弹"的一种。
                val svc = service
                if (svc == null) {
                    codeBox.error = getString(R.string.auth_service_unavailable)
                    return@setOnClickListener
                }
                if (!svc.submitPairingCode(code)) {
                    codeBox.error = getString(R.string.auth_code_invalid)
                    return@setOnClickListener
                }
                dialog.dismiss()
                Toast.makeText(
                    this@MainActivity,
                    getString(R.string.auth_pairing_progress),
                    Toast.LENGTH_SHORT
                ).show()
            }

            // ⚠️ 输入法的「回车」必须落到**确定**上：
            //    AlertDialog 的默认按钮不一定是 positive（焦点可能在「取消」上），
            //    而这个对话框的 positive 是我们**自己接管**的（输错不关窗），
            //    默认行为（回车 = 直接 dismiss）就等于"输了码什么都没发生"。
            //    ⇒ 显式把 IME 的回车转成"点确定"。
            codeBox.setOnEditorActionListener { _, actionId, _ ->
                if (actionId == android.view.inputmethod.EditorInfo.IME_ACTION_DONE ||
                    actionId == android.view.inputmethod.EditorInfo.IME_ACTION_GO ||
                    actionId == android.view.inputmethod.EditorInfo.IME_ACTION_UNSPECIFIED
                ) {
                    okButton.performClick()
                    true
                } else {
                    false
                }
            }

            // 按钮不吃焦点：回车/方向键不该落到「取消」上
            okButton.isFocusable = false
            dialog.getButton(android.app.AlertDialog.BUTTON_NEGATIVE).isFocusable = false

            // 输入框先拿到焦点 + 弹出键盘
            codeBox.requestFocus()
            dialog.window?.setSoftInputMode(
                android.view.WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_VISIBLE
            )
        }
        // 配对码是凭据 —— 别让系统截图 / 最近任务缩略图拍到
        dialog.window?.addFlags(android.view.WindowManager.LayoutParams.FLAG_SECURE)
        dialog.setOnDismissListener { pairingDialog = null }
        pairingDialog = dialog
        dialog.show()
    }

    /** 勾选列表里的每一项：整个桌面 / 各个显示器。 */
    private data class DisplayChoice(
        val index: Int,          // -1 = 整个虚拟桌面
        val label: String,
        /** 给 RadioButton 用的稳定 id（见 renderDisplayList） */
        val viewId: Int = View.NO_ID,
    )

    private var displayChoices: List<DisplayChoice> = emptyList()

    /**
     * 程序化设置选中项时记下"期望的 viewId"。
     *
     * ⚠️ 不能用"标志位"来抑制回调 —— RadioGroup 的 onCheckedChanged 是
     *    同步的，但列表重建时也会触发；标志位在回调真正执行时可能已经复位。
     *    改成比对 id：这次回调是我们自己设的就忽略。
     */
    private var expectedDisplayChoice: Int? = null

    /** Windows 端上报的显示器（主屏 / 副屏）。 */
    private var windowsDisplays: List<DisplayEntry> = emptyList()

    /**
     * 当前投屏源的**设备名**。
     *
     * 比序号稳：虚拟屏的设备节点每次重启都会改名（\\.\DISPLAY53 → 57 → …），
     * 序号会错位，名字虽然也会变，但配合"重新映射时的副屏优先"就不会悄悄跑到主屏。
     */
    private var currentDisplayDeviceName: String = ""

    private fun renderDisplayList(displays: List<DisplayEntry>) {
        windowsDisplays = displays
        val group = findViewById<RadioGroup>(R.id.rgDisplay) ?: return
        val desc = findViewById<TextView>(R.id.tvDisplayDesc)

        // 第一项永远是「整个桌面」
        val choices = mutableListOf(DisplayChoice(-1, getString(R.string.display_whole_desktop)))
        choices += displays.map { DisplayChoice(it.index, displayLabel(it)) }

        // ⚠️ RadioButton 的 id 必须**稳定且唯一**：
        //    不能用 View.generateViewId()（每次列表刷新都变 → onCheckedChanged 会被
        //    误判成用户点的）。用 1000+序号（序号 = 列表位置，稳定）。
        group.removeAllViews()

        // ⚠️ removeAllViews() **不会**清 RadioGroup 内部的 mCheckedId。
        //    它仍然等于刷新前那一项（如 1001），于是下面的 check(1001) 会命中
        //    `if (id == mCheckedId) return;` 直接返回 —— 新的 RadioButton 一个都没选中。
        //    症状：点「扫描」后列表刷新，选择凭空消失（两个圈都是空的）。
        //    先 clearCheck() 把 mCheckedId 归零。
        //    （它会触发一次 onCheckedChanged(id = -1)，listener 里查不到对应项会忽略。）
        group.clearCheck()

        displayChoices = choices.mapIndexed { pos, c ->
            val rb = RadioButton(this).apply {
                id = 1000 + pos
                text = c.label
                textSize = 13f
                setTextColor(0xFFE4E6EB.toInt())
                buttonTintList = android.content.res.ColorStateList.valueOf(0xFF6AA8E8.toInt())
                setPadding(4, 2, 4, 2)
                isEnabled = displays.isNotEmpty() || pos == 0
            }
            group.addView(rb)
            c.copy(viewId = rb.id)
        }

        // 选中当前正在投的那个 —— 记下 id，好把随之而来的回调忽略掉
        // ⚠️ 重新映射要按**设备名**优先，不能死守序号：
        //    虚拟屏的设备节点每次重启都会改名（\\.\DISPLAY53 → 57 → …），
        //    序号在两次列表之间会错位 → 平板"没动"的选择会被悄悄改成主屏。
        //    名字也匹配不上时，优先选**副屏**（本产品的默认投屏对象），而不是主屏。
        val current = service?.selectedDisplayIndex ?: -1
        val byName = windowsDisplays.firstOrNull { it.deviceName == currentDisplayDeviceName }
        val byIndex = windowsDisplays.firstOrNull { it.index == current }
        val fallback = pickSecondaryDisplay()
        val targetEntry = byName ?: byIndex ?: fallback
        val chosen = displayChoices.firstOrNull { it.index == (targetEntry?.index ?: -1) } ?: displayChoices.first()
        currentDisplayDeviceName = targetEntry?.deviceName ?: ""
        expectedDisplayChoice = chosen.viewId
        group.check(chosen.viewId)
        if (expectedDisplayChoice == chosen.viewId) expectedDisplayChoice = null   // 同步回调已消费

        desc.text = if (displays.isEmpty()) {
            getString(R.string.display_none_reported)
        } else if (displays.none { !it.isPrimary }) {
            getString(R.string.display_only_one, displays[0].width, displays[0].height)
        } else {
            getString(R.string.display_source_current, chosen.label)
        }

        updateSecondaryButton()
    }

    /**
     * 显示器在界面上的名字（主屏 / 副屏 + 分辨率）。
     *
     * ⚠️ 文案来自资源 —— `DisplayEntry.display()` 是**语言无关的日志串**，
     *    不能再拿来当界面文字（否则跟着语言切换不了）。
     */
    private fun displayLabel(d: DisplayEntry): String = getString(
        R.string.display_item,
        getString(if (d.isPrimary) R.string.display_primary else R.string.display_secondary),
        d.width,
        d.height
    )

    /**
     * Windows 会话在界面上的名字（会话号 · 用户名（控制台））。
     *
     * 同 [displayLabel]：不用 `SessionEntry.display()`（那是日志串）。
     */
    private fun sessionLabel(s: SessionEntry): String = getString(
        R.string.session_item,
        s.id,
        s.userName,
        if (s.isConsole) getString(R.string.session_console_suffix) else ""
    )

    /**
     * 顶栏「副屏」按钮的状态。
     *
     * 没有副屏时**不禁用**按钮 —— 禁用的按钮点了毫无反应，
     * 用户只会觉得"这功能坏了"。保持可点，点一下告诉他为什么不行。
     */
    private fun updateSecondaryButton() {
        val btn = findViewById<Button>(R.id.btnSecondary) ?: return
        val secondary = pickSecondaryDisplay()
        val active = secondary != null && service?.selectedDisplayIndex == secondary.index
        btn.text = if (secondary == null) {
            getString(R.string.btn_secondary)
        } else {
            getString(R.string.btn_secondary_size, secondary.width, secondary.height)
        }
        btn.alpha = if (secondary == null) 0.6f else 1f
        btn.isSelected = active
        btn.setBackgroundColor(
            when {
                active -> 0xAA00AA55.toInt()
                secondary != null -> 0x552F7AD6.toInt()
                else -> 0x33444B58.toInt()
            }
        )
    }

    /**
     * 点「副屏」：在"整个桌面"和"副显示器"之间来回切。
     *
     * 第一次点 = 切到副屏（平板变成 Windows 的第二块屏幕）；
     * 已经副屏了再点 = 切回主屏 / 整个桌面。
     */
    /**
     * 挑"副屏"（本产品的投屏对象）。
     *
     * ⚠️ **不能只取"第一个非主显示器"**（2026-12-25 修）：
     * 这台机器上有三块屏 —— 主屏(AMD 2880×1800)、独显屏(NVIDIA 1920×1080)、
     * 虚拟屏(MttVDD 2880×1800)。取"第一个非主屏"会挑到**独显屏** →
     * 平板收到的流变成 1920×1072（又虚、又和电脑主屏分辨率不一致）。
     *
     * 优先级：**虚拟屏** > 面积最大的非主屏。
     */
    private fun pickSecondaryDisplay(): DisplayEntry? {
        val nonPrimary = windowsDisplays.filter { !it.isPrimary }
        if (nonPrimary.isEmpty()) return null
        return nonPrimary.firstOrNull { it.isVirtual }
            ?: nonPrimary.maxByOrNull { it.width.toLong() * it.height }
    }

    private fun toggleSecondaryDisplay() {
        val secondary = pickSecondaryDisplay()
        if (secondary == null) {
            Toast.makeText(
                this,
                getString(R.string.toast_no_secondary),
                Toast.LENGTH_LONG
            ).show()
            return
        }

        val current = service?.selectedDisplayIndex ?: -1
        val target = if (current == secondary.index) -1 else secondary.index
        if (service?.requestDisplay(target) == true) {
            onDisplaySelectionChanged(target)
        }
        Log.i(TAG, "副屏按钮: $current -> $target")
    }

    private fun renderSessionList(sessions: List<SessionEntry>) {
        val container = findViewById<LinearLayout>(R.id.sessionList) ?: return
        val hint = findViewById<TextView>(R.id.tvSessionHint)

        container.removeAllViews()

        if (sessions.isEmpty()) {
            hint.text = getString(R.string.sessions_waiting)
            return
        }

        hint.text = getString(R.string.sessions_hint)

        val current = service?.currentSessionId ?: -1

        for (entry in sessions) {
            val row = TextView(this).apply {
                text = if (entry.id == current) "● ${sessionLabel(entry)}" else "○ ${sessionLabel(entry)}"
                textSize = 13f
                setTextColor(if (entry.id == current) 0xFFE4E6EB.toInt() else 0xFFBFC4CE.toInt())
                setPadding(0, 14, 0, 14)
                isClickable = true
                setOnClickListener {
                    if (entry.id == current) return@setOnClickListener
                    val ok = service?.requestSession(entry.id) ?: false
                    if (ok) {
                        Toast.makeText(
                            this@MainActivity,
                            getString(R.string.toast_switching_session, sessionLabel(entry)),
                            Toast.LENGTH_SHORT
                        ).show()
                    } else {
                        Toast.makeText(
                            this@MainActivity,
                            getString(R.string.toast_not_connected),
                            Toast.LENGTH_SHORT
                        ).show()
                    }
                }
            }
            container.addView(row)
        }
    }

    // ------------------------------------------------------------------
    // 沉浸式全屏
    // ------------------------------------------------------------------

    private fun enterImmersiveMode() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            window.setDecorFitsSystemWindows(false)
            window.insetsController?.let {
                it.hide(WindowInsets.Type.systemBars())
                it.systemBarsBehavior =
                    WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            }
        } else {
            @Suppress("DEPRECATION")
            window.decorView.systemUiVisibility = (
                    View.SYSTEM_UI_FLAG_LAYOUT_STABLE
                            or View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                            or View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN
                            or View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                            or View.SYSTEM_UI_FLAG_FULLSCREEN
                            or View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                    )
        }
    }

    companion object {
        private const val TAG = "MainActivity"

        /**
         * 校准滑块的「中点」。
         *
         * 滑块范围 0..2*CALIB_CENTER（= 0..100），中点 50 对应偏移 0，
         * 所以实际偏移 = (progress - 50) / 1000f，即 -5% .. +5%。
         *
         * 之所以不用 SeekBar.setMin(-50)（更直观）：那是 API 26 才有的方法，
         * 本项目 minSdk = 24，在 Android 7.x 上会 NoSuchMethodError 崩溃。
         */
        private const val CALIB_CENTER = 50

        /** 触摸校准偏移（归一化坐标）。 */
        private const val KEY_CALIB_X = "calib_x"
        private const val KEY_CALIB_Y = "calib_y"

        /** SharedPreferences 里"1:1 原始像素显示"的键。 */
        private const val KEY_NATIVE_SCALE = "nativeScale"

        /** 上次手动填的 Windows IP。 */
        private const val KEY_WINDOWS_IP = "windowsIp"

        /**
         * 「中文由 Windows 组合」开关。
         *
         * true = 平板只推拼音字母，由 Windows 自己的输入法组合候选。
         * 默认 false（平板输入法先组合好，Windows 不用装输入法）。
         */
        private const val KEY_WINDOWS_IME = "windowsIme"

        /** 全屏下顶栏/详情栏自动隐藏的延迟（毫秒）。 */
        private const val CHROME_AUTO_HIDE_MS = 3000L

        /** 「画面被放大」提示显示多久后自动消失（毫秒）。 */
        private const val UPSCALE_HINT_MS = 10_000L

        /** SAF 文件挑选（发送文件到 PC）的请求码。 */
        private const val REQUEST_SEND_FILE = 1001

        /** 「手机上的」页签：选一个文件夹（ACTION_OPEN_DOCUMENT_TREE）。 */
        private const val REQUEST_PICK_FOLDER = 1002

        /** Android 10 及以下申请读外部存储（11+ 走「所有文件访问」设置页）。 */
        private const val REQUEST_READ_STORAGE = 1003

        /** 记住的文件浏览器根目录（SAF 授权过的 tree uri）。 */
        private const val KEY_SAF_TREE = "safTree"
    }
}
