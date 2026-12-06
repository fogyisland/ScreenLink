# assets —— 应用图标资源

Windows 端和安卓平板端用的图标，都从**同一张源图**生成，保证两边长得一样。

## 文件

| 文件 | 说明 |
|---|---|
| `logo-matte.jpg` | **源图**（4096×4096，图像模型生成的）。纯色（品红）背景，无 alpha 通道 |
| `IconForge/` | 生成工具：抠图 + 导出各平台资源 |
| `out/` | 生成结果（可以随时删掉重跑） |

## 为什么要"纯色背景"而不是"透明背景"

图像模型返回的图**是 JPG** —— 没有 alpha 通道。

* 要求"透明背景"，模型会画一个**假棋盘格**当透明 —— 那棋盘格是实打实的像素，
  直接用会带一身格子。
* 所以改成要求"纯色背景"，再用工具把底色抠成真透明。

而且模型给的"纯色"未必真是纯色 —— 实际给的是**带暗角的渐变**
（四角被洗白到 `255,182,221`，正中间是 `196,31,103`）。
抠图工具必须按**逐像素的背景场**来算，不能拿一个常数色去比。

## 生成

```bash
dotnet run --project assets/IconForge -- assets/logo-matte.jpg assets/out
```

产物：

```
out/
├── preview.png                          ← 检查图（512/128/64/32/16 拼在一起）
├── windows/
│   ├── screenlink.ico                   ← 16/24/32/48/64/256 多尺寸
│   ├── screenlink.png                   ← 256×256
│   └── screenlink-512.png
└── android/
    ├── mipmap-{m,h,xh,xxh,xxxh}dpi/
    │   ├── ic_launcher.png              ← 传统方形图标（圆角底）
    │   ├── ic_launcher_round.png        ← 圆形
    │   └── ic_launcher_foreground.png   ← 自适应图标前景层
    └── reference/ic_notification.png    ← 通知栏单色剪影（参考，实际用矢量）
```

## 怎么用

**Windows**：`windows/ScreenLink.Windows.Core/Assets/` 下已经放好了
`screenlink.ico` / `screenlink.png`，并以 `EmbeddedResource` 嵌进程序集：

* 托盘图标 → `TrayIconImage.Load()`（取 .ico 里 16×16 那一帧，单独画好的）
* 窗口图标 → `WindowIconSource.Load()`（用嵌入的 png）
* exe 图标 → csproj 的 `<ApplicationIcon>`

**安卓**：`android/app/src/main/res/` 下：

* `mipmap-anydpi-v26/ic_launcher.xml` → 自适应图标（背景 `@color/ic_launcher_background`）
* `mipmap-*/ic_launcher*.png` → 传统图标
* `drawable/ic_launcher_monochrome.xml` → Android 13+ 主题图标（单色）
* `drawable/ic_notification.xml` → 通知栏小图标（单色剪影）

## 抠图是怎么做的

`IconForge` 的核心（`KeyOut`）：

1. **缩到 1024** —— 顺便把 JPEG 噪点抹平。
2. **裁到 logo 附近** —— 暗角只在四角，先按"明显是前景"的像素取包围盒裁掉，
   否则抠完会剩一圈矩形边。
3. **估计背景场 B(x,y)**：
   * 只用确定是背景的像素做归一化滤波；
   * logo **内部**（比如那一大块屏幕）周围没有背景样本，
     所以对没有样本的区域做**扩散填充**（解拉普拉斯方程 = 插值）。
     不做这一步，屏幕中间会被抠成一个透明洞。
4. **解混色**：`C = a·F + (1-a)·B`
   * `F`（前景色）从**调色板**里挑 —— 只取"明确是前景"的像素的颜色，
     5bit 量化做直方图取代表色；
   * `a` 由最小二乘解出，选残差最小的那个 `F`。
   * ⚠️ 不能简单按"离背景多远"来定 alpha：白色弧线压在品红背景上，
     50% 混合色离品红很远，按距离算会当成完全不透明，边缘留一圈粉边。

## 想换 logo

1. 让图像模型出一张**纯色背景**的图（提示词里写死底色，例如 `#FF00FF`），
   存成 `assets/logo-matte.jpg`；
2. 重跑上面的 `dotnet run`；
3. 把 `out/windows/*` 拷到 `windows/ScreenLink.Windows.Core/Assets/`；
4. 把 `out/android/mipmap-*` 拷到 `android/app/src/main/res/`；
5. 重新编译。
