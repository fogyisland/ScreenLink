using ScreenLink.Windows.Core.Protocol;

namespace ScreenLink.Windows.Core.Input;

/// <summary>
/// 把协议里的按键（Windows 虚拟键码 + 字符码点）翻译成
/// **USB HID 键盘用法**（Usage Page 0x07）。
///
/// # 为什么要这张表
///
/// 虚拟 HID 设备只能说"我按了键盘上的哪个键"，不能说"我打了个字符"。
/// 而我们协议里传的是 `vkCode` + `unicodeChar`（为了支持中文和符号）。
/// 所以要在这里把它**降维**成美式键盘布局的 (usage, 是否按 Shift)。
///
/// 降维的代价：**非 ASCII 字符（中文等）没法直接发**。
/// 那部分靠"中文由 Windows 组合"模式 ——
/// 平板只推拼音按键，Windows 自己的输入法负责组合上屏，
/// 这正是真键盘的行为，也是虚拟 HID 唯一正确的做法。
///
/// # 参考
/// USB HID Usage Tables §10 Keyboard/Keypad Page (0x07)
/// </summary>
public static class HidKeyboardMap
{
    // ---- 修饰键位（HID 报告第 0 字节）----
    public const byte ModLeftCtrl = 0x01;
    public const byte ModLeftShift = 0x02;
    public const byte ModLeftAlt = 0x04;
    public const byte ModLeftWin = 0x08;
    public const byte ModRightCtrl = 0x10;
    public const byte ModRightShift = 0x20;
    public const byte ModRightAlt = 0x40;
    public const byte ModRightWin = 0x80;

    // ---- 常用用法 ID ----
    public const byte UsageEnter = 0x28;
    public const byte UsageEscape = 0x29;
    public const byte UsageBackspace = 0x2A;
    public const byte UsageTab = 0x2B;
    public const byte UsageSpace = 0x2C;
    public const byte UsageCapsLock = 0x39;
    public const byte UsageDelete = 0x4C;
    public const byte UsageRight = 0x4F;
    public const byte UsageLeft = 0x50;
    public const byte UsageDown = 0x51;
    public const byte UsageUp = 0x52;
    public const byte UsageMenu = 0x65;

    /// <summary>
    /// 把按键翻译成 HID 用法。
    /// </summary>
    /// <param name="vkCode">Windows 虚拟键码（0 表示没有）。</param>
    /// <param name="unicodeChar">字符码点（0 表示没有）。</param>
    /// <param name="modifiers">修饰键。</param>
    /// <param name="usage">输出的 HID 用法（0x07 页）。</param>
    /// <param name="shift">是否需要额外按 Shift（美式布局的符号键）。</param>
    /// <returns>false = 这个键没法用 HID 表达（调用方应退回 SendInput）。</returns>
    public static bool TryMap(int vkCode, int unicodeChar, KeyModifiers modifiers,
                              out byte usage, out bool shift)
    {
        usage = 0;
        shift = false;

        // 1) 有字符码点优先 —— 协议层已经把字符解析好了
        if (unicodeChar > 0)
        {
            char c = (char)unicodeChar;
            if (c is >= 'a' and <= 'z')
            {
                usage = (byte)(0x04 + (c - 'a'));
                return true;
            }
            if (c is >= 'A' and <= 'Z')
            {
                usage = (byte)(0x04 + (c - 'A'));
                shift = true;
                return true;
            }
            if (c is >= '1' and <= '9')
            {
                usage = (byte)(0x1E + (c - '1'));
                return true;
            }
            if (c == '0')
            {
                usage = 0x27;
                return true;
            }
            if (c == ' ')
            {
                usage = UsageSpace;
                return true;
            }

            // 需要 Shift 的符号（美式布局）
            if (TryShiftedSymbol(c, out usage))
            {
                shift = true;
                return true;
            }
            // 不需要 Shift 的符号
            if (TryPlainSymbol(c, out usage))
            {
                return true;
            }

            // 其余（中文等）没法用 HID 表达
            return false;
        }

        // 2) 只有虚拟键码
        if (vkCode <= 0) return false;
        return TryMapVirtualKey(vkCode, out usage);
    }

    /// <summary>美式布局里需要按 Shift 的符号。</summary>
    private static bool TryShiftedSymbol(char c, out byte usage)
    {
        usage = 0;
        switch (c)
        {
            case '!': usage = 0x1E; return true;   // Shift+1
            case '@': usage = 0x1F; return true;
            case '#': usage = 0x20; return true;
            case '$': usage = 0x21; return true;
            case '%': usage = 0x22; return true;
            case '^': usage = 0x23; return true;
            case '&': usage = 0x24; return true;
            case '*': usage = 0x25; return true;
            case '(': usage = 0x26; return true;
            case ')': usage = 0x27; return true;
            case '_': usage = 0x2D; return true;
            case '+': usage = 0x2E; return true;
            case '{': usage = 0x2F; return true;
            case '}': usage = 0x30; return true;
            case '|': usage = 0x31; return true;
            case ':': usage = 0x33; return true;
            case '"': usage = 0x34; return true;
            case '<': usage = 0x36; return true;
            case '>': usage = 0x37; return true;
            case '?': usage = 0x38; return true;
            case '~': usage = 0x35; return true;
            default: return false;
        }
    }

    /// <summary>美式布局里不需要 Shift 的符号。</summary>
    private static bool TryPlainSymbol(char c, out byte usage)
    {
        usage = 0;
        switch (c)
        {
            case '-': usage = 0x2D; return true;
            case '=': usage = 0x2E; return true;
            case '[': usage = 0x2F; return true;
            case ']': usage = 0x30; return true;
            case '\\': usage = 0x31; return true;
            case ';': usage = 0x33; return true;
            case '\'': usage = 0x34; return true;
            case '`': usage = 0x35; return true;
            case ',': usage = 0x36; return true;
            case '.': usage = 0x37; return true;
            case '/': usage = 0x38; return true;
            default: return false;
        }
    }

    /// <summary>Windows 虚拟键码 → HID 用法。</summary>
    private static bool TryMapVirtualKey(int vk, out byte usage)
    {
        usage = 0;

        // 字母
        if (vk is >= 0x41 and <= 0x5A) { usage = (byte)(0x04 + (vk - 0x41)); return true; }
        //
        // 数字（VK_0..VK_9 = 0x30..0x39）
        //
        // ⚠️ HID 的数字用法是 '1'=0x1E … '9'=0x26、**'0'=0x27**（'0' 在最后），
        //    所以不能直接 `0x1E + (vk - 0x30)` —— 那样 VK_0 会变成 '1'。
        if (vk is >= 0x30 and <= 0x39)
        {
            usage = (byte)(0x1E + ((vk - 0x30 + 9) % 10));
            return true;
        }
        //
        // 小键盘 0..9 = 0x60..0x69（同样 '0' 在最后）
        //
        if (vk is >= 0x60 and <= 0x69)
        {
            usage = (byte)(0x1E + ((vk - 0x60 + 9) % 10));
            return true;
        }
        // F1..F12 = 0x70..0x7B；HID 用法 0x3A..0x45
        if (vk is >= 0x70 and <= 0x7B) { usage = (byte)(0x3A + (vk - 0x70)); return true; }

        switch (vk)
        {
            // --- 基础键 ---
            case 0x08: usage = UsageBackspace; return true;   // VK_BACK
            case 0x09: usage = UsageTab; return true;        // VK_TAB
            case 0x0D: usage = UsageEnter; return true;       // VK_RETURN
            case 0x1B: usage = UsageEscape; return true;      // VK_ESCAPE
            case 0x20: usage = UsageSpace; return true;       // VK_SPACE
            case 0x3A: usage = UsageCapsLock; return true;    // VK_CAPITAL
            case 0x3B: usage = 0x33; return true;             // VK_COLON    → ;

            // --- 美式布局的符号键（VK_OEM_*）---
            case 0xBA: usage = 0x2D; return true;            // VK_OEM_MINUS   -
            case 0xBB: usage = 0x2E; return true;            // VK_OEM_PLUS    =
            case 0xBC: usage = 0x36; return true;            // VK_OEM_COMMA   ,
            case 0xBD: usage = 0x2D; return true;            // VK_OEM_MINUS   -
            case 0xBE: usage = 0x37; return true;            // VK_OEM_PERIOD  .
            case 0xBF: usage = 0x38; return true;            // VK_OEM_2       /
            case 0xDB: usage = 0x2F; return true;            // VK_OEM_4       [
            case 0xDC: usage = 0x31; return true;            // VK_OEM_6       \
            case 0xDD: usage = 0x30; return true;            // VK_OEM_7       ]
            case 0xDE: usage = 0x33; return true;            // VK_OEM_1       ;
            case 0xDF: usage = 0x35; return true;            // VK_OEM_3       `

            // --- 小键盘运算符 ---
            case 0x6A: usage = 0x25; return true;            // VK_MULTIPLY
            case 0x6B: usage = 0x2E; return true;            // VK_ADD
            case 0x6D: usage = 0x2D; return true;            // VK_SUBTRACT
            case 0x6E: usage = 0x37; return true;            // VK_DECIMAL
            case 0x6F: usage = 0x38; return true;            // VK_DIVIDE
            case 0x90: usage = 0x53; return true;            // VK_NUMLOCK
            case 0x91: usage = 0x47; return true;            // VK_SCROLL

            // --- 导航键 ---
            //
            // ⚠️ Windows 的 VK 码和直觉差很多，**别照着"Insert/Home/PageUp"的顺序写**：
            //   0x21 VK_PRIORITY(Insert)  0x22 VK_NEXT(Home)   0x23 VK_END
            //   0x24 VK_PRIOR(PageUp)     0x25 VK_LEFT         0x26 VK_RIGHT
            //   0x27 VK_DOWN              0x28 VK_UP
            //   0x2C VK_SNAPSHOT(PrintScreen) 0x2D VK_INSERT  0x2E VK_DELETE
            //
            case 0x21: usage = 0x49; return true;            // VK_PRIORITY → Insert
            case 0x22: usage = 0x4A; return true;            // VK_NEXT     → Home
            case 0x23: usage = 0x4D; return true;            // VK_END
            case 0x24: usage = 0x4B; return true;            // VK_PRIOR    → PageUp
            case 0x25: usage = 0x50; return true;            // VK_LEFT
            case 0x26: usage = 0x4F; return true;            // VK_RIGHT
            case 0x27: usage = 0x51; return true;            // VK_DOWN
            case 0x28: usage = 0x52; return true;            // VK_UP
            case 0x2C: usage = 0x46; return true;            // VK_SNAPSHOT → PrintScreen
            case 0x2D: usage = 0x49; return true;            // VK_INSERT
            case 0x2E: usage = 0x4C; return true;            // VK_DELETE
        }

        return false;
    }

    /// <summary>修饰键 → HID 报告第 0 字节。</summary>
    public static byte MapModifiers(KeyModifiers mods)
    {
        byte b = 0;
        if (mods.HasFlag(KeyModifiers.Ctrl)) b |= ModLeftCtrl;
        if (mods.HasFlag(KeyModifiers.Shift)) b |= ModLeftShift;
        if (mods.HasFlag(KeyModifiers.Alt)) b |= ModLeftAlt;
        if (mods.HasFlag(KeyModifiers.Win)) b |= ModLeftWin;
        return b;
    }
}
