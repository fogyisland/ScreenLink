# Media Foundation H.264 编码器：踩坑记录

> 这是 Windows 端最核心也最难的部分。全部结论都经过本机实测验证
> （测试程序：`windows/MfTest/`，用 `dotnet run -- probe|msh264|sweep|diff|posweep` 复现）。

## 结论速查

| 问题 | 正确做法 |
|---|---|
| `Windows.Win32` COM 投影不存在 | `Microsoft.Windows.SDK.NET.Ref` 只有 WinRT 投影，没有 Win32 COM。手写 interop，vtable 顺序由 `tools/gen-mf-interop.ps1` 从 mingw 头文件生成 |
| `SetOutputType` 返回 `E_FAIL (0x80004005)` | **输出类型必须设置 `MF_MT_AVG_BITRATE`**（32 种组合穷举验证，唯一必要条件） |
| `SetOutputType` 返回 `MF_E_INVALIDREQUEST (0xC00D36B4)` | 帧率打包错误。`MF_MT_FRAME_RATE` 是 UINT64，高 32 位分子、低 32 位分母，即 `(fps << 32) \| 1`，**不是** `(fps << 16)` |
| `ProcessOutput` 返回 `E_INVALIDARG (0x80070057)` | 签名错了。真实签名是 **4 参数**：`ProcessOutput(flags, count, MFT_OUTPUT_DATA_BUFFER*, status)`。旧版 3 参数签名会槽位错位 |
| **第 6 帧开始 `ProcessInput` 返回 `MF_E_TRANSFORM_NOTACCEPTING (0xC00036B5)`** | **输出缓冲太小！** 编码器把整个 GOP 攒在内部缓冲里，一次性写入调用方的 buffer。缓冲不足 → `ProcessOutput` 写不下 → 输出流满 → 输入被拒。**必须给 ≥8MB 的输出缓冲**（16MB 更保险） |
| `ProcessOutput` 返回 `MF_E_TRANSFORM_NEED_MORE_INPUT (0xC00D6D72)` | 正常。编码器还在攒帧，继续送输入即可 |
| 输出类型必须用 `GetOutputAvailableType` 枚举得到的对象 | 不能自己 `MFCreateMediaType` 造一个等价类型，会丢编码器要求的私有属性 |
| `SetInputType`/`SetOutputType` 之后不能 `Marshal.Release` 接口指针 | MFT 仍持有对类型的引用，提前 Release 会让它看到失效类型，表现为 `ProcessInput` 立刻失败 |
| `ICodecAPI` 转型失败 `E_NOINTERFACE` | 微软软件 H.264 编码器（`mfh264enc.dll`）**不实现** ICodecAPI，码率/GOP 只能通过媒体类型属性设置 |
| 输入只接受 NV12 | 该编码器 `SetInputType` 只接受 `MFVideoFormat_NV12`；I420 会被拒 |

## 关键常量（来自官方 SDK 头文件）

```
MF_MT_FRAME_SIZE   = UINT64   (height << 32) | width
MF_MT_FRAME_RATE   = UINT64   (fps << 32) | 1        // 高 32 位分子，低 32 位分母
MF_MT_AVG_BITRATE  = UINT32   // 必设，否则 SetOutputType 失败
```

## 尺寸对齐

采集端与编码器端都把宽高**向下对齐到 16 的倍数**（H.264 宏块大小）。
两端规则必须一致，否则会出现"采集尺寸 ≠ 编码尺寸"导致编码器反复重建。

## COM 引用计数（极易踩坑）

- `Marshal.GetObjectForIUnknown` 会 AddRef —— 用完必须 `Marshal.Release` 原始指针，
  否则每次创建编码器都泄漏引用，最终 MF 内部资源耗尽。
- `Marshal.GetComInterfaceForObject` 每次调用都 AddRef —— 不要在循环里反复取接口指针。
- `SetInputType`/`SetOutputType` 之后**不能** Release 传入的接口指针：
  MFT 仍持有对类型的引用，提前 Release 会让它看到失效类型，
  表现为 `ProcessInput` 立刻返回 `MF_E_TRANSFORM_NOTACCEPTING`。
- 销毁编码器要用 `Marshal.FinalReleaseComObject`，只 Release 一次不足以让 MFT 真正销毁。

## 输出缓冲必须足够大（最隐蔽的一个坑）

微软 H.264 编码器会把整个 GOP 的数据攒在内部缓冲里，输出时**一次性**写入调用方
提供的 buffer。若 buffer 太小：

1. `ProcessOutput` 写不下 → 返回 `MF_E_TRANSFORM_NOTACCEPTING (0xC00D36B1)`
2. 输出流满 → 后续 `ProcessInput` 返回 `MF_E_TRANSFORM_NOTACCEPTING (0xC00D36B5)`

现象极具迷惑性：320×240 正常、640×480 起"第 6 帧开始失败"，看起来像分辨率限制，
实际是缓冲大小问题。**给 ≥8MB 的输出缓冲**（16MB 更保险）即可解决。

## COM vtable 顺序来源

手写 COM interop 的正确性 100% 依赖 vtable 槽位顺序。**不要手工转录**：

- 工具：`tools/gen-mf-interop.ps1`
- 输入：`D:\Screen\ref\mingw\*.h`（mingw-w64 头文件）
- 输出：`windows/ScreenLink.Windows.Core/Interop/MediaFoundation.cs`
- 用法：`powershell -File tools/gen-mf-interop.ps1`

生成器还负责：
- 从 `DEFINE_GUID` / `DEFINE_MEDIATYPE_GUID` 提取 GUID（FCC 需按小端序还原）
- 用 `windows.Win32.winmd`（微软官方 win32metadata）核对 `ICodecAPI` 的 IID
  （`ICodecAPI` 的 IID = `b4c70001-901d-31ce-a241-85dc8fa0bf41`）

## 硬件编码器说明

本机（虚拟机 + 远程显示适配器）只有 Intel QSV 硬件编码器
（`mfx_mft_h264ve_64.dll`，CLSID `{4BE8D3C0-0515-4A37-AD55-E4BAE19AF471}`）。
硬件 MFT 的输出类型只有 H.264、且 `GetInputAvailableType` 返回空
—— 说明它需要 D3D11 纹理输入（`MFT_MESSAGE_SET_D3D_MANAGER`），不能直接用 CPU 内存。

**当前实现优先使用微软软件编码器**（`CLSID_MSH264EncoderMFT`，
注册于 `C:\Windows\System32\mfh264enc.dll`），它在任何 Windows 上都存在，
CPU 占用可接受，输出格式符合协议要求。硬件编码器可作为后续优化。

## 验证方法

`windows/MfTest` 是独立验证程序，检查：
1. 能否创建编码器
2. 输出的 NAL 类型序列是否为 `[9,7,8,6,6,5]`（AUD/SPS/PPS/SEI/SEI/IDR）
3. 后续帧是否为 `[9,1]`（AUD + 非 IDR slice）

这正是 Android `MediaCodec` 解码所需的格式（见 `docs/PROTOCOL.md`）。
