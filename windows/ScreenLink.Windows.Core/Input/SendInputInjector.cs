using ScreenLink.Windows.Core.Capture;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Input;

/// <summary>
/// 现有方式：用 <c>SendInput</c> 注入。
///
/// 特点：
/// * **不需要任何驱动**，任何 Windows 机器上都能用；
/// * 普通桌面完全没问题；
/// * **安全桌面（登录界面 / UAC）上键盘会被 SAS 过滤器直接拒掉**（err=5），
///   鼠标反而能进去（过滤器只拦键盘）。
///
/// 这就是"当前的方式" —— 默认后端。
/// </summary>
public sealed class SendInputInjector : IInputInjector
{
    public string Name => "SendInput";

    public bool IsAvailable => true;

    public bool IsHid => false;

    public bool SendKey(int vkCode, int unicodeChar, bool down, KeyModifiers modifiers)
        => ScreenCapture.InjectKey(vkCode, unicodeChar, down);

    public int SendMouse(int desktopX, int desktopY, bool leftDown, bool leftUp,
                         bool rightDown = false, bool rightUp = false)
        => ScreenCapture.InjectMouse(desktopX, desktopY, leftDown, leftUp, rightDown, rightUp);

    public int SendScroll(int delta) => ScreenCapture.InjectScroll(delta);
}
