using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Input;

/// <summary>
/// 输入注入后端。
///
/// # 为什么要有这层抽象
///
/// Windows 上把键盘事件送进系统有两条路，能力差别很大：
///
/// | 后端 | 普通桌面 | 安全桌面（登录界面 / UAC） | 需要驱动 |
/// |---|---|---|---|
/// | <see cref="SendInputInjector"/> | 可以 | **不行**（SAS 过滤器直接拒，err=5） | 否 |
/// | <see cref="VirtualHidInjector"/> | 可以 | **可以**（内核里被当成真键盘） | 是 |
///
/// 虚拟 HID 那条路需要装一个内核驱动，很多机器上装不了
/// （没签名、策略不让装驱动、Secure Boot 开着……）。
/// 所以**默认走 SendInput**，只有明确要求、且驱动确实在的时候才切到 HID，
/// 切不过去就自动退回 —— 保证"装了驱动更好用，没装也不影响"���
/// </summary>
public interface IInputInjector
{
    /// <summary>后端名称（写进日志，方便排查）。</summary>
    string Name { get; }

    /// <summary>
    /// 当前是否可用。
    ///
    /// 虚拟 HID 后端要看驱动在不在、能不能连上；
    /// 不可用时上层会自动退回 SendInput。
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// 是不是"虚拟 HID"后端。
    ///
    /// 上层用它决定**要不要先试 SendInput**：
    /// 在安全桌面上 SendInput 必然失败（err=5），
    /// 所以用了 HID 后端时应该直接走 HID，而不是先去撞 SendInput 的墙。
    /// </summary>
    bool IsHid { get; }

    /// <summary>
    /// 注入一个按键。
    /// </summary>
    /// <param name="vkCode">Windows 虚拟键码（0 表示没有）。</param>
    /// <param name="unicodeChar">字符码点（0 表示没有）。</param>
    /// <param name="down">true = 按下，false = 抬起。</param>
    /// <returns>true = 已送出。</returns>
    bool SendKey(int vkCode, int unicodeChar, bool down, KeyModifiers modifiers);

    /// <summary>
    /// 注入鼠标。
    /// </summary>
    /// <param name="rightDown">按下右键。</param>
    /// <param name="rightUp">抬起右键。</param>
    /// <returns>实际注入的事件数；0 表示失败。</returns>
    int SendMouse(int desktopX, int desktopY, bool leftDown, bool leftUp,
                  bool rightDown = false, bool rightUp = false);

    /// <summary>
    /// 注入滚轮。
    /// </summary>
    /// <param name="delta">滚动格数，正 = 向上/远离用户，负 = 向下。</param>
    /// <returns>实际注入的事件数；0 表示失败。</returns>
    /// <remarks>
    /// ⚠️ 这个方法以前**根本不存在** —— <c>LinkSessionRunner</c> 里有个静态
    /// <c>InjectScroll</c> 直接构造 <c>Win32.INPUT</c> 调 <c>SendInput</c>，
    /// 完全绕开 <see cref="IInputInjector"/>。后果是：选了虚拟 HID 后端，
    /// 滚轮事件仍然走 SendInput，在安全桌面上必然失效。抽象被绕过就没意义了。
    /// </remarks>
    int SendScroll(int delta);
}

/// <summary>输入注入方式（配置项 <c>InputMethod</c>）。</summary>
public enum InputMethod
{
    /// <summary>自动：优先用虚拟 HID（如果驱动在），否则用 SendInput。</summary>
    Auto = 0,

    /// <summary>只用 SendInput（默认行为，不需要任何驱动）。</summary>
    SendInput = 1,

    /// <summary>只用虚拟 HID（驱动不在就不可用，不自动退回）。</summary>
    VirtualHid = 2,
}
