using ScreenLink.Windows.Core.Input;
using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 虚拟 HID 键盘映射自检。
///
/// 1) 把一批常用按键按协议里的形式（vkCode + unicodeChar）过一遍
///    <see cref="HidKeyboardMap"/>，看看译出来的 HID 用法对不对；
/// 2) 如果驱动装了，顺便连一下，问问它的状态。
///
/// 用法：MfTest.exe hidmap
/// </summary>
internal static class HidMapTest
{
    public static void Run()
    {
        Console.WriteLine("=== HID 键盘映射自检 ===");
        Console.WriteLine();

        // (说明, vkCode, unicodeChar, 期望的 usage)
        var cases = new (string desc, int vk, int uni, int expectUsage)[]
        {
            ("字符 'a'",  0x41, 'a',  0x04),
            ("字符 'z'",  0x5A, 'z',  0x1D),
            ("字符 'A'",  0x41, 'A',  0x04),   // 需要 Shift
            ("字符 '1'",  0x31, '1',  0x1E),
            ("字符 '0'",  0x30, '0',  0x27),
            ("字符 ' '",  0x20, ' ',  0x2C),
            ("字符 '.'",  0xBE, '.',  0x37),
            ("字符 ','",  0xBC, ',',  0x36),
            ("字符 '/'",  0xBF, '/',  0x38),
            ("字符 '?'",  0xBF, '?',  0x38),   // Shift+/
            ("字符 ':'",  0xDE, ':',  0x33),   // Shift+;
            ("字符 '\"'", 0xDE, '"',  0x34),   // Shift+'
            ("VK 回车",   0x0D, 0,    0x28),
            ("VK 退格",   0x08, 0,    0x2A),
            ("VK Tab",    0x09, 0,    0x2B),
            ("VK 空格",   0x20, 0,    0x2C),
            ("VK Esc",    0x1B, 0,    0x29),
            ("VK F1",     0x70, 0,    0x3A),
            ("VK F12",    0x7B, 0,    0x45),
            ("VK 左箭头", 0x25, 0,    0x50),
            ("VK 右箭头", 0x26, 0,    0x4F),
            ("VK 下箭头", 0x27, 0,    0x51),
            ("VK 上箭头", 0x28, 0,    0x52),
            ("VK Insert", 0x2D, 0,    0x49),
            ("VK Delete", 0x2E, 0,    0x4C),
            ("VK 主页",   0x22, 0,    0x4A),
            ("VK 翻页↑",  0x24, 0,    0x4B),
            ("VK End",    0x23, 0,    0x4D),
            ("VK 打印屏", 0x2C, 0,    0x46),
            ("小键盘 5",  0x65, 0,    0x22),
            ("小键盘 0",  0x60, 0,    0x27),
            ("VK 分号",   0x3B, 0,    0x33),
            // 纯 VK 路径的数字（不走字符码点那条路）——
            // 曾经整体差一位（VK_0 被译成 '1'），必须单独验
            ("VK '1'",    0x31, 0,    0x1E),
            ("VK '5'",    0x35, 0,    0x22),
            ("VK '9'",    0x39, 0,    0x26),
            ("VK '0'",    0x30, 0,    0x27),
        };

        int bad = 0;
        foreach (var (desc, vk, uni, expect) in cases)
        {
            bool ok = HidKeyboardMap.TryMap(vk, uni, KeyModifiers.None, out byte usage, out bool shift);
            bool match = ok && usage == expect;
            if (!match) bad++;

            Console.WriteLine($"  {(match ? "OK  " : "不符")} {desc,-12} → usage=0x{usage:X2}" +
                              (shift ? " +Shift" : "") +
                              (match ? "" : $"   （期望 0x{expect:X2}）"));
        }

        Console.WriteLine();
        Console.WriteLine(bad == 0
            ? $"全部 {cases.Length} 条映射正确"
            : $"有 {bad} 条对不上，需要检查 HidKeyboardMap");

        // 修饰键
        Console.WriteLine();
        Console.WriteLine("修饰键映射：");
        foreach (var (name, m) in new (string, KeyModifiers)[]
                 {
                     ("Ctrl", KeyModifiers.Ctrl),
                     ("Shift", KeyModifiers.Shift),
                     ("Alt", KeyModifiers.Alt),
                     ("Win", KeyModifiers.Win),
                     ("Ctrl+Shift", KeyModifiers.Ctrl | KeyModifiers.Shift),
                 })
        {
            Console.WriteLine($"  {name,-12} → 0x{HidKeyboardMap.MapModifiers(m):X2}");
        }

        // 中文（应该映射失败 → 退回 SendInput）
        Console.WriteLine();
        bool chineseOk = HidKeyboardMap.TryMap(0, '中', KeyModifiers.None, out _, out _);
        Console.WriteLine(chineseOk
            ? "  中文 '中' 被映射了 —— 不对！HID 键盘表达不了非 ASCII 字符"
            : "  中文 '中' 映射失败（正确）→ 会退回 SendInput / 走「Windows 组合」模式");

        // 驱动在不在
        Console.WriteLine();
        var injector = new VirtualHidInjector();
        Console.WriteLine($"  虚拟 HID 驱动：{(injector.IsAvailable ? "已安装 ✓" : "未安装（用 SendInput）")}");
    }
}
