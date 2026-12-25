# ScreenLink Android 端（副屏投屏接收端）

Windows 端采集屏幕/窗口 → H.264 编码 → 通过 USB (ADB) 隧道以 **TCP 客户端** 连接平板；
平板端是 **TCP 服务端**，在 `127.0.0.1:50000` 监听，收到码流后用 `MediaCodec` 硬解码并全屏显示，
同时把触摸事件回传给 Windows 端做鼠标注入。

* 协议契约：[`../docs/PROTOCOL.md`](../docs/PROTOCOL.md)（唯一权威，本文所有细节都按它实现）
* 交付物：`app/build/outputs/apk/debug/app-debug.apk`

---

## 1. 构建

本机环境（已装好，无需重新安装）：

| 组件 | 路径 / 版本 |
|------|-------------|
| Android SDK | `D:\Screen\tools\android-sdk` |
| JDK | `C:\Program Files\Eclipse Adoptium\jdk-21.0.13.10002-hotspot` |
| Gradle | 8.9（wrapper 自动下载，或本地 `D:\Screen\tools\gradle-8.9`） |
| AGP / Kotlin | 8.5.2 / 1.9.24 |
| compileSdk / minSdk / targetSdk | 35 / 24 / 34 |

命令行构建（验收命令）：

```bat
cd /d D:\Screen\android
gradlew.bat assembleDebug --no-daemon
```

产物：`D:\Screen\android\app\build\outputs\apk\debug\app-debug.apk`

如果本机网络无法访问 `services.gradle.org`，可以直接用已解压的发行版构建：

```bat
set JAVA_HOME=C:\Program Files\Eclipse Adoptium\jdk-21.0.13.10002-hotspot
D:\Screen\tools\gradle-8.9\bin\gradle.bat assembleDebug --no-daemon
```

`local.properties` 里已经写好 `sdk.dir=D:\\Screen\\tools\\android-sdk`。

单元测试（协议编解码 / Annex-B / SPS / 坐标换算，纯 JVM，不需要设备）：

```bat
gradlew.bat testDebugUnitTest --no-daemon
```

---

## 2. 安装到平板

### 2.1 开启 USB 调试

1. 平板 **设置 → 关于平板电脑** → 连续点击 **版本号** 7 次，开启开发者选项；
2. **设置 → 系统 → 开发者选项 → USB 调试** 打开；
3. 用数据线连上电脑，平板上弹出 "允许 USB 调试吗？" → 勾选"始终允许" → 确定。

### 2.2 安装 APK

```bat
adb devices                       # 确认设备已连接
adb install -r -t D:\Screen\android\app\build\outputs\apk\debug\app-debug.apk
```

也可以把 APK 传到平板后手动安装（需要允许"安装未知来源应用"）。

### 2.3 权限说明

| 权限 | 用途 | 是否必须 |
|------|------|----------|
| `INTERNET` | 建立 TCP 连接 | 必须 |
| `FOREGROUND_SERVICE` | 前台服务常驻监听端口 | 必须 |
| `FOREGROUND_SERVICE_DATA_SYNC` | Android 14+ 声明 `dataSync` 前台服务类型 | Android 14+ 必须 |
| `POST_NOTIFICATIONS` | 显示前台服务通知（Android 13+） | 建议允许（拒绝也能跑，只是看不到通知） |
| `WAKE_LOCK` | 保持投屏期间不休眠 | 建议 |

应用启动后会自动申请通知权限；拒绝也不影响投屏。

### 2.4 保持屏幕常亮

* Activity 里同时设置了 `WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON` 和 `rootView.keepScreenOn = true`；
* 应用进入前台后进入 **沉浸式全屏**（隐藏状态栏/导航栏，手指上滑可临时唤出）。

---

## 3. 与 Windows 端配合

### 3.1 建立 USB 隧道（Windows 端执行）

```bat
adb forward tcp:5000 tcp:50000
```

* 左边 `5000` 是 Windows 本机端口（可换成任意空闲端口，例如 `tcp:55000`）；
* 右边 `5000` 是平板上 Android 端监听的端口（协议规定，不可改）；
* 之后 Windows 端用 TCP 客户端连接 `127.0.0.1:50000`（或 `127.0.0.1:55000`）即可，
  流量会被 ADB 转发到平板的 `5000` 端口。

Windows 端连上后，平板端**自动**开始接收视频，不需要平板侧再点任何按钮。

### 3.2 时序

```
Windows                                       Android
  |--- TCP connect (adb forward) ------------->|  accept()
  |<-- Ready (0x11, version+name) -------------|   连接建立后立即发送
  |--- Hello (0x01) -------------------------->|
  |<-- HelloAck (0x15) ----------------------  |
  |--- StreamConfig (0x02) ------------------->|  记录分辨率/fps/源区域
  |--- VideoParams (0x04) -------------------->|  记录码率/GOP
  |--- VideoFrame (0x03) ... ----------------->|  Annex-B 访问单元 -> MediaCodec -> Surface
  |<-- Stats (0x14, 每 1s) -------------------|
  |<-- Input (0x12, 触摸回传) -----------------|
```

### 3.3 自检脚本

Windows 端还没写好时，可以用仓库里的模拟客户端验证平板端协议链路：

```bat
adb forward tcp:5000 tcp:50000
python D:\Screen\android\tools\mock_client.py --host 127.0.0.1 --port 5000
```

脚本会打印服务端发来的 `Ready / HelloAck / Stats / Pong / Input`。
注意脚本里的 `VideoFrame` 是**合成**的（非真实码流），平板端解码器报错属于预期。

---

## 4. 协议实现细节

### 4.1 帧格式

```
+--------+------------------+------------------+
| type   | length (u32 LE)  | payload          |
| 1 byte | 4 bytes          | length bytes     |
+--------+------------------+------------------+
```

* payload 内所有多字节整数 **小端**，浮点 **IEEE754 小端**，字符串 **UTF-8（u16 长度前缀，长度是字节数）**。
* 实现见 `app/src/main/java/com/screenlink/android/protocol/Protocol.kt`
  （`PayloadWriter` / `PayloadReader` / `buildFrame` / `FrameReader`）。

### 4.2 H.264 解码与 csd-0 / csd-1 的提取（重点）

码流是 **Annex-B**（`00 00 00 01` 起始码），**一个 `VideoFrame` 消息 = 一个访问单元**。

`H264Decoder.processAccessUnit()` 的处理流程：

1. `AnnexB.split(accessUnit)` 扫描所有起始码，把访问单元拆成 NAL 列表
   （NAL 头低 5 位是 `nal_unit_type`）；兼容 3 字节 `00 00 01` 起始码；
2. 找出 **SPS（type 7）** 和 **PPS（type 8）**；
3. `csd-0` = `00 00 00 01` + SPS 原始字节，**csd-1` = `00 00 00 01` + PPS 原始字节
   （两者都带 4 字节起始码，与协议文档要求一致）；
4. `MediaFormat.createVideoFormat("video/avc", width, height)`，设置
   `KEY_MAX_INPUT_SIZE`（帧大小上限）、`KEY_FRAME_RATE`（fps）、
   `setByteBuffer("csd-0", …)` / `setByteBuffer("csd-1", …)`；
5. `MediaCodec.createDecoderByType("video/avc")` → `configure(format, surface, null, 0)` → `start()`；
6. **输入**：把 Annex-B 访问单元**整包**写进 `getInputBuffer()`（不转成 AVCC 长度前缀格式），
   `queueInputBuffer(index, 0, size, ptsUs, 0)`；
7. **输出**：`dequeueOutputBuffer()` → `releaseOutputBuffer(index, true)` 直接渲染到 `Surface`；
   `INFO_OUTPUT_FORMAT_CHANGED` 时用 `outputFormat` 里的宽高更新"实际显示尺寸"；
   `INFO_TRY_AGAIN_LATER` 直接返回。

辅助模块：

* `codec/AnnexB.kt` —— Annex-B 拆分、CS 组装；
* `codec/SpsParser.kt` —— 解析 SPS 里的图像宽高，用于和 `StreamConfig` 交叉校验
  （协议要求分辨率必须与 `StreamConfig` 一致，不一致时以 `StreamConfig` 为准并打日志），
  `StreamConfig` 尚未到达时用作兜底尺寸。

### 4.3 分辨率变化

`StreamConfig` 的宽高与当前不一致时：

* 丢弃缓存的 SPS/PPS（旧的 SPS 描述的是旧分辨率）；
* `stop()` + `release()` 掉 `MediaCodec`；
* 等下一帧里重新出现的 SPS/PPS（协议保证 **每个 IDR 前都带 SPS+PPS**）后重建解码器。

### 4.4 Surface 生命周期

`SurfaceView` 的 Surface 在旋转 / Activity 重建时会被销毁：

* `surfaceDestroyed` → 解码器收到 `SetSurface(null)` → **释放 MediaCodec**
  （继续把 buffer 提交给已失效的 Surface 会让 `MediaCodec` 进入 ERROR 状态）；
* `surfaceCreated` → `SetSurface(newSurface)` → 下一帧到达时用缓存的 SPS/PPS 重建解码器；
* 如果 Surface 只是换尺寸（`surfaceChanged`），则用 `MediaCodec.setOutputSurface()`（API 23+）热切换。

### 4.5 触摸回传

* 事件类型：`ACTION_DOWN→0`、`ACTION_MOVE→1`、`ACTION_UP→2`、`ACTION_CANCEL→3`；
  快速滑动额外发 `4 (Scroll)`，`y` 字段承载滚动量（**正数向上**，单位=每秒滚动多少屏）。
* payload：`kind:u8, x:f32, y:f32, pressure:f32`（13 字节）。
* **坐标归一化**（`ui/VideoGeometry.kt`）：
  1. 画面按视频宽高比 **等比缩放并居中**（letterbox），
     `SurfaceView` 尺寸就是"视频内容矩形"，黑边由容器背景承担，因此视频不会被拉伸变形；
  2. 触摸点先从视图坐标换算到容器坐标；
  3. 用 `VideoGeometry.contentRect()` 反算回视频内容矩形，
     再归一化到 `[0,1]`；落在黑边上的点直接丢弃（`normalize()` 返回 null）；
  4. 若 Surface 存在额外线性变换，可用 `VideoGeometry.applyInverseMatrix()` 做逆矩阵反变换
     （`TextureView.getTransform()` 场景已预留，SurfaceView 场景为恒等变换）。
* 协议要求：**必须在 `HelloAck` 之后**才发送 `Input`（服务端已做该判断）。
* Input 走**同一条 TCP 连接**的反向通道，由独立的 writer 线程串行写出。

### 4.6 超时与重连

| 场景 | 行为（协议要求） |
|------|------|
| accept 后 10 秒没收到 `Hello` | 主动断开，回到 `accept()` |
| 视频流阶段 5 秒没收到任何数据 | 视为异常，断开回到 `accept()` |
| Windows 端断线 | Android 端回到 `accept()` 等待重连；重连后**重新发送 `Ready`**，并重新走一遍握手/解码器重建 |

### 4.7 线程模型

| 线程 | 职责 |
|------|------|
| `screenlink-accept` | `accept()` → 读协议帧 → 分发处理 |
| `screenlink-writer` | A→W 消息排队写出（保证帧不交叉、顺序稳定） |
| `screenlink-decoder` | **所有** `MediaCodec` 调用（`MediaCodec` 非线程安全） |
| `screenlink-stats` | 每秒统计并发送 `Stats(0x14)` |
| 主线程 | UI 刷新（状态栏、布局） |

---

## 5. 界面说明

```
┌───────────────────────────────┐
│ ● 接收中 | 1920x1080 | 30 fps | 延迟 25 ms   ← 顶部状态栏
├───────────────────────────────┤
│                               │
│         视频画面（letterbox）  │
│                               │
├───────────────────────────────┤
│ Windows: …| 码率: 8.0 Mbps | GOP: 2s | 源: …  ← 底部状态栏
└───────────────────────────────┘
```

* `●/○/▲`：`●` 接收中、`○` 等待连接、`▲` 出错；
* "延迟"= Android 侧一帧从收到数据到渲染完成的耗时（协议没有定义客户端→服务端的 RTT 测量方式，
  这里给的是本端流水线延迟，见 `NOTES.md`）。

---

## 6. 目录结构

```
android/
├── app/src/main/java/com/screenlink/android/
│   ├── MainActivity.kt          全屏 UI、SurfaceView、letterbox、触摸采集
│   ├── ScreenLinkService.kt     前台服务：TCP 服务端 + 会话 + Stats + 解码器管理
│   ├── codec/
│   │   ├── AnnexB.kt            Annex-B 拆分 / CSD 组装
│   │   ├── SpsParser.kt         SPS 宽高解析
│   │   └── H264Decoder.kt       MediaCodec 封装（解码/重建/Surface 切换/统计）
│   ├── protocol/Protocol.kt     帧格式与 payload 编解码
│   └── ui/
│       ├── VideoGeometry.kt     letterbox 与触摸坐标归一化
│       └── LinkState.kt         状态快照
├── app/src/test/…               单元测试（协议 / Annex-B / SPS / 几何）
├── tools/mock_client.py         模拟 Windows 端的自检脚本
├── build.gradle.kts / settings.gradle.kts / gradle.properties / local.properties
└── gradle/wrapper/…             Gradle 8.9 wrapper（gradlew / gradlew.bat）
```

---

## 7. 常见问题

| 现象 | 排查 |
|------|------|
| 平板一直显示"等待连接" | Windows 端是否执行了 `adb forward tcp:5000 tcp:50000`；端口是否被占用；`adb shell netstat -ltnp \| grep 5000` |
| 连上了但黑屏 | 看 `adb logcat -s ScreenLinkService H264Decoder`：多半是码流不是 Annex-B（MF 默认输出 AVCC），或 SPS/PPS 没带上 |
| 画面被拉伸变形 | 说明 Windows 端送来的 `StreamConfig` 宽高与实际码流不一致，检查 Windows 端编码尺寸 |
| 触摸位置偏移 | 检查 Windows 端是否用 `regionW/regionH` 做比例映射；Android 端归一化基于视频内容矩形 |
| 应用被杀后不再监听 | 重新打开应用即可（服务是 `START_STICKY`，被杀后系统会尝试重启） |
