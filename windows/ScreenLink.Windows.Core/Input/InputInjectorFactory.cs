using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Input;

/// <summary>按配置创建输入注入后端。</summary>
public static class InputInjectorFactory
{
    /// <summary>
    /// 创建后端。
    /// </summary>
    /// <param name="method">配置项 <c>InputMethod</c>。</param>
    /// <param name="log">日志回调（用来记录选了哪个后端、有没有降级）。</param>
    public static IInputInjector Create(string? method, Action<string>? log = null)
    {
        var mode = ParseMethod(method);

        switch (mode)
        {
            case InputMethod.SendInput:
                log?.Invoke("输入注入方式: SendInput（现有方式）");
                return new SendInputInjector();

            case InputMethod.VirtualHid:
                var hid = new VirtualHidInjector();
                if (hid.IsAvailable)
                {
                    log?.Invoke("输入注入方式: 虚拟 HID 驱动");
                    return hid;
                }
                log?.Invoke("配置要求用虚拟 HID，但驱动不可用 —— 退回 SendInput");
                return new SendInputInjector();

            default:
                // Auto：驱动在就用虚拟 HID（能打进安全桌面），不在就用 SendInput
                var auto = new VirtualHidInjector();
                if (auto.IsAvailable)
                {
                    log?.Invoke("输入注入方式: 虚拟 HID 驱动（自动）");
                    return auto;
                }
                log?.Invoke("输入注入方式: SendInput（未检测到虚拟 HID 驱动）");
                return new SendInputInjector();
        }
    }

    /// <summary>解析配置字符串。</summary>
    public static InputMethod ParseMethod(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return InputMethod.Auto;
        return s.Trim().ToLowerInvariant() switch
        {
            "sendinput" or "send_input" or "现有" => InputMethod.SendInput,
            "virtualhid" or "hid" or "虚拟hid" => InputMethod.VirtualHid,
            _ => InputMethod.Auto,
        };
    }
}
