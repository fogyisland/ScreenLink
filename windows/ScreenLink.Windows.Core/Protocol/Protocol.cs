using System.Buffers.Binary;
using System.Text;

namespace ScreenLink.Windows.Core.Protocol;

/// <summary>
/// 消息类型。与 docs/PROTOCOL.md 严格对应。
/// </summary>
public enum MessageType : byte
{
    /// <summary>Windows → Android：version:u32, flags:u32</summary>
    Hello = 0x01,
    /// <summary>Windows → Android：流参数（宽高、帧率、源区域）</summary>
    StreamConfig = 0x02,
    /// <summary>Windows → Android：H.264 Annex-B 访问单元</summary>
    VideoFrame = 0x03,
    /// <summary>Windows → Android：码率等编码参数</summary>
    VideoParams = 0x04,
    /// <summary>Windows → Android：保活</summary>
    Ping = 0x05,
    /// <summary>双向：断开</summary>
    Bye = 0x06,

    /// <summary>Android → Windows：服务就绪</summary>
    Ready = 0x11,
    /// <summary>Android → Windows：触摸事件</summary>
    Input = 0x12,
    /// <summary>Android → Windows：保活响应</summary>
    Pong = 0x13,
    /// <summary>Android → Windows：统计信息</summary>
    Stats = 0x14,
    /// <summary>Android → Windows：握手确认</summary>
    HelloAck = 0x15,
    /// <summary>Android → Windows：平板端更新选项</summary>
    SetOptions = 0x16,
    /// <summary>Windows → Android：可投屏的 Windows 会话列表</summary>
    SessionList = 0x17,
    /// <summary>Android → Windows：平板端请求切换到某个会话</summary>
    SelectSession = 0x18,
    /// <summary>Windows → Android：运行状态（能否注入输入等）</summary>
    Status = 0x19,
    /// <summary>Android → Windows：键盘事件</summary>
    KeyEvent = 0x1A,
    /// <summary>
    /// Android → Windows：发送 Ctrl+Alt+Del（安全注意序列 SAS）。
    ///
    /// 无 payload。
    /// </summary>
    CtrlAltDel = 0x1B,
    /// <summary>
    /// Android → Windows：远程登录（用户在平板上输入用户名/密码）。
    ///
    /// payload: userLen:u16, user:utf8, pwdLen:u16, pwd:utf8
    /// </summary>
    RemoteLogon = 0x1C,

    /// <summary>
    /// Windows → Android：可投屏的**显示器列表**（主屏 / 副屏）。
    ///
    /// payload: count:u32，然后每项
    ///   { index:u32, left:i32, top:i32, width:u32, height:u32,
    ///     flags:u8(bit0=isPrimary), nameLen:u16, name:utf8 }
    /// </summary>
    DisplayList = 0x1D,

    /// <summary>
    /// Android → Windows：平板端选择投**哪个显示器**。
    ///
    /// payload: index:u32
    ///   * 0xFFFFFFFF = 整个虚拟桌面（所有屏幕拼在一起）
    ///   * 其它 = 显示器在列表里的序号
    /// </summary>
    SelectDisplay = 0x1E,

    // ------------------------------------------------------------------
    // 文件传输（FileTransfer）
    //
    // PC -> 平板：Windows 是发起方，平板是接收方
    //   Windows -> Android: FileBegin / FileChunk / FileEnd
    //   Android -> Windows: FileAck（落盘完成后回）
    //
    // 平板 -> PC：平板是发起方，Windows 是接收方
    //   Android -> Windows: FileBegin / FileChunk / FileEnd
    //   Windows -> Android: FileAck（落盘完成后回）
    //
    // 两条方向复用同一套消息类型（协议上是"谁先发 Begin"，谁就是发起方）。
    // ------------------------------------------------------------------

    /// <summary>
    /// 文件传输：发起方开始传文件，接收方准备写入。
    ///
    /// payload: nameLen:u16, name:utf8, totalSize:u32
    /// </summary>
    FileBegin = 0x1F,

    /// <summary>
    /// 文件传输：文件数据块，payload 就是原始文件字节。
    /// </summary>
    FileChunk = 0x20,

    /// <summary>
    /// 文件传输：文件传输结束（接收方把累计内容写盘，随后回 FileAck）。
    /// payload: 无
    /// </summary>
    FileEnd = 0x21,

    /// <summary>
    /// 文件传输：接收方确认已把文件落盘（回复 FileEnd）。
    /// payload: savedPathLen:u16, savedPath:utf8
    /// </summary>
    FileAck = 0x22,
}

/// <summary>KeyEvent(0x1A) 的修饰键位。</summary>
[Flags]
public enum KeyModifiers : byte
{
    None = 0,
    Ctrl = 1,
    Alt = 2,
    Shift = 4,
    Win = 8,
}

/// <summary>Status(0x19) 的标志位。</summary>
[Flags]
public enum StatusFlags : uint
{
    None = 0,
    /// <summary>
    /// 当前 Windows 会话处于断开/非活动状态，触摸回传无法注入输入。
    /// （RDP 断开后输入桌面交给安全桌面，SendInput 会被拒。）
    /// </summary>
    InputUnavailable = 0x1,
    /// <summary>
    /// 采集目标**没有画面**（屏幕 DC 抓不到东西）。
    ///
    /// 典型场景：物理控制台会话没人登录 → 那个会话的显示设备没有在渲染，
    /// `GetDC(NULL)+BitBlt` 直接失败。此时链路是通的，但没有帧可发。
    /// 平板端据此提示"控制台没有画面"，而不是让用户对着黑屏发呆。
    /// </summary>
    NoPicture = 0x2,
    /// <summary>
    /// 刚刚发送了 Ctrl+Alt+Del（一次性提示，下一次状态同步就清掉）。
    /// </summary>
    CtrlAltDelSent = 0x4,
    /// <summary>
    /// Ctrl+Alt+Del **没能送达**。
    ///
    /// 原因：`sas.dll!SendSAS` 要求目标会话里有**已登录的用户**
    /// （没有 logon session 时返回 `ERROR_NO_SUCH_LOGON_SESSION(1753)`）。
    /// 典型场景：物理控制台会话压根没人登录。
    /// </summary>
    CtrlAltDelFailed = 0x8,
    /// <summary>
    /// 当前停在 **Windows 登录界面**（安全桌面）。
    ///
    /// 这时**任何程序都无法注入键盘/鼠标** ——
    /// `SendInput` 返回 `ACCESS_DENIED (5)`，因为安全桌面只接受物理键盘和 SAS。
    /// 平板端据此提示用户："请在工位上登录，或配置控制台自动登录"。
    /// </summary>
    SecureDesktop = 0x10,
}

/// <summary>SetOptions 的标志位。</summary>
[Flags]
public enum OptionFlags : uint
{
    None = 0,
    /// <summary>平板请求开启触摸回传</summary>
    TouchReturn = 0x1,
}

/// <summary>触摸事件类型。</summary>
public enum InputKind : byte
{
    Down = 0,
    Move = 1,
    Up = 2,
    Cancel = 3,
    Scroll = 4,

    /// <summary>
    /// 右键点击（平板上长按产生）。
    ///
    /// 之前没有这个类型，平板上**根本没法右键** ——
    /// 桌面右键菜单、属性对话框、"显示设置"这类操作全都做不了。
    /// </summary>
    RightClick = 5,
}

/// <summary>采集源类型。</summary>
public enum SourceKind : byte
{
    Screen = 0,
    Monitor = 1,
    Window = 2,
    Region = 3,
}

/// <summary>
/// 协议帧编解码。
///
/// 帧格式：type:u8 | length:u32(LE) | payload
/// 所有多字节整数小端；浮点 IEEE754 小端；字符串 UTF-8（u16 长度前缀）。
/// </summary>
public static class ProtocolCodec
{
    public const int Version = 1;

    /// <summary>Hello.flags：平板请求触摸回传。</summary>
    public const uint FlagTouchReturn = 0x1;

    /// <summary>帧头长度：1 字节类型 + 4 字节长度。</summary>
    public const int HeaderSize = 5;

    /// <summary>写入帧头。</summary>
    public static byte[] BuildHeader(MessageType type, int payloadLength)
    {
        var header = new byte[HeaderSize];
        header[0] = (byte)type;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(1), (uint)payloadLength);
        return header;
    }

    /// <summary>构造 Hello 的 payload。</summary>
    public static byte[] BuildHello(uint flags)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, Version);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), flags);
        return payload;
    }

    /// <summary>构造 StreamConfig 的 payload。</summary>
    public static byte[] BuildStreamConfig(
        int width, int height, int fps,
        SourceKind sourceKind,
        int originX, int originY, int regionWidth, int regionHeight,
        string title)
    {
        byte[] titleBytes = Encoding.UTF8.GetBytes(title ?? "");
        var payload = new byte[4 * 6 + 1 + 4 + 2 + titleBytes.Length];
        int p = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)width); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)height); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)fps); p += 4;
        payload[p++] = (byte)sourceKind;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(p), originX); p += 4;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(p), originY); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)regionWidth); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)regionHeight); p += 4;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(p), (ushort)titleBytes.Length); p += 2;
        titleBytes.CopyTo(payload.AsSpan(p));
        return payload;
    }

    /// <summary>构造 VideoParams 的 payload。</summary>
    public static byte[] BuildVideoParams(int bitrate, int fps, int gopSeconds)    {
        var payload = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)bitrate);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), (uint)fps);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(8), (uint)gopSeconds);
        return payload;
    }

    /// <summary>构造 Input 的 payload。</summary>
    public static byte[] BuildInput(InputKind kind, float x, float y, float pressure)
    {
        var payload = new byte[13];
        payload[0] = (byte)kind;
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(1), x);
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(5), y);
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(9), pressure);
        return payload;
    }

    /// <summary>解析 Input 的 payload。</summary>
    public static InputEvent ParseInput(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 13)
            throw new ArgumentException($"Input payload 长度不足: {payload.Length}", nameof(payload));

        return new InputEvent(
            (InputKind)payload[0],
            BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(1)),
            BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(5)),
            BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(9)));
    }

    /// <summary>解析 SetOptions 的 payload。</summary>
    public static OptionFlags ParseOptions(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4)
            throw new ArgumentException($"SetOptions payload 长度不足: {payload.Length}", nameof(payload));

        return (OptionFlags)BinaryPrimitives.ReadUInt32LittleEndian(payload);
    }

    /// <summary>
    /// 构造 SessionList 的 payload。
    /// 格式：current:u32, count:u32，然后每项 { id:u32, kind:u8, userLen:u16, user:utf8 }
    /// </summary>
    public static byte[] BuildSessionList(int currentSessionId, IReadOnlyList<SessionInfo> sessions)
    {
        sessions ??= Array.Empty<SessionInfo>();

        int size = 8;
        foreach (var s in sessions)
            size += 4 + 1 + 2 + Encoding.UTF8.GetByteCount(s.UserName ?? "");

        var payload = new byte[size];
        int p = 0;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(p), currentSessionId); p += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)sessions.Count); p += 4;

        foreach (var s in sessions)
        {
            byte[] name = Encoding.UTF8.GetBytes(s.UserName ?? "");
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)s.Id); p += 4;
            payload[p++] = (byte)(s.IsConsole ? SessionKind.Console : SessionKind.Network);
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(p), (ushort)name.Length); p += 2;
            name.CopyTo(payload.AsSpan(p)); p += name.Length;
        }

        return payload;
    }

    /// <summary>解析 SessionList 的 payload：返回 (当前会话 id, 会话列表)。</summary>
    public static (int Current, List<SessionInfo> Sessions) ParseSessionList(ReadOnlySpan<byte> payload)
    {
        var result = new List<SessionInfo>();
        if (payload.Length < 8) return (0, result);

        int p = 0;
        int current = BinaryPrimitives.ReadInt32LittleEndian(payload);
        p += 4;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(p));
        p += 4;

        for (uint i = 0; i < count; i++)
        {
            if (p + 7 > payload.Length) break;

            int id = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(p)); p += 4;
            var kind = (SessionKind)payload[p]; p += 1;
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(p)); p += 2;

            if (p + nameLen > payload.Length) break;
            string user = Encoding.UTF8.GetString(payload.Slice(p, nameLen));
            p += nameLen;

            result.Add(new SessionInfo
            {
                Id = id,
                UserName = user,
                IsConsole = kind == SessionKind.Console,
            });
        }

        return (current, result);
    }

    /// <summary>构造 SelectSession 的 payload（会话 id）。</summary>
    public static byte[] BuildSelectSession(int sessionId)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, sessionId);
        return payload;
    }

    /// <summary>构造 Status 的 payload（标志位）。</summary>
    public static byte[] BuildStatus(StatusFlags flags)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)flags);
        return payload;
    }

    /// <summary>解析 Status 的 payload。</summary>
    public static StatusFlags ParseStatus(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4)
            throw new ArgumentException($"Status payload 长度不足: {payload.Length}", nameof(payload));

        return (StatusFlags)BinaryPrimitives.ReadUInt32LittleEndian(payload);
    }

    /// <summary>
    /// 构造 KeyEvent 的 payload。
    /// 格式：vkCode:u32, char:u32, down:u8, modifiers:u8
    /// </summary>
    public static byte[] BuildKeyEvent(int vkCode, int unicodeChar, bool down, KeyModifiers modifiers)
    {
        var payload = new byte[10];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0), (uint)vkCode);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), (uint)unicodeChar);
        payload[8] = down ? (byte)1 : (byte)0;
        payload[9] = (byte)modifiers;
        return payload;
    }

    /// <summary>解析 KeyEvent 的 payload。</summary>
    public static (int VkCode, int UnicodeChar, bool Down, KeyModifiers Modifiers) ParseKeyEvent(
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 10)
            throw new ArgumentException($"KeyEvent payload 长度不足: {payload.Length}", nameof(payload));

        int vk = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload);
        int ch = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4));
        bool down = payload[8] != 0;
        var mods = (KeyModifiers)payload[9];
        return (vk, ch, down, mods);
    }

    /// <summary>解析 SelectSession 的 payload（会话 id）。</summary>
    public static int ParseSelectSession(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4)
            throw new ArgumentException($"SelectSession payload 长度不足: {payload.Length}", nameof(payload));

        return BinaryPrimitives.ReadInt32LittleEndian(payload);
    }

    /// <summary>
    /// 构造 RemoteLogon 的 payload（用户名/密码）。
    ///
    /// 格式：**u16 长度 + 紧跟数据，不做对齐填充**
    ///     userLen:u16, user:utf8, pwdLen:u16, pwd:utf8
    ///
    /// ⚠️ 这里以前多写了 2 字节对齐填充，和 Android 端（以及协议文档）
    ///    都不一致 —— 结果是 C# 的 Parse 把 Android 写的用户名读成
    ///    "用户名尾部 2 字节 + pwdLen"，密码长度也被读错，
    ///    远程登录拿到的凭据必然是垃圾。
    ///    现在两端一致，且有跨语言断言守着（Android 端 DisplayListCrossLangTest
    ///    那种做法）。
    /// </summary>
    public static byte[] BuildRemoteLogon(string user, string password)
    {
        byte[] u = Encoding.UTF8.GetBytes(user ?? "");
        byte[] p = Encoding.UTF8.GetBytes(password ?? "");
        var buf = new byte[2 + u.Length + 2 + p.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0), (ushort)u.Length);
        u.CopyTo(buf, 2);
        int off = 2 + u.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(off), (ushort)p.Length);
        p.CopyTo(buf, off + 2);
        return buf;
    }

    /// <summary>解析 RemoteLogon 的 payload（用户名/密码）。格式同 <see cref="BuildRemoteLogon"/>。</summary>
    public static (string User, string Password) ParseRemoteLogon(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2)
            throw new ArgumentException($"RemoteLogon payload 长度不足: {payload.Length}", nameof(payload));

        int userLen = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (payload.Length < 2 + userLen + 2)
            throw new ArgumentException("RemoteLogon payload 长度不足", nameof(payload));

        string user = Encoding.UTF8.GetString(payload.Slice(2, userLen));
        int pwdLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2 + userLen));
        if (payload.Length < 2 + userLen + 2 + pwdLen)
            throw new ArgumentException("RemoteLogon payload 长度不足", nameof(payload));

        string pwd = Encoding.UTF8.GetString(payload.Slice(4 + userLen, pwdLen));
        return (user, pwd);
    }

    // ------------------------------------------------------------------
    // 显示器列表（主屏 / 副屏）
    // ------------------------------------------------------------------

    /// <summary>SelectDisplay 里表示"整个虚拟桌面"的值。</summary>
    public const uint DisplayIndexAll = 0xFFFFFFFF;

    /// <summary>
    /// 构造 DisplayList 的 payload。
    /// 格式：count:u32，然后每项
    ///   { index:u32, left:i32, top:i32, width:u32, height:u32,
    ///     flags:u8(bit0=isPrimary), nameLen:u16, name:utf8 }
    /// </summary>
    public static byte[] BuildDisplayList(IReadOnlyList<DisplayEntry> displays)
    {
        displays ??= Array.Empty<DisplayEntry>();

        int size = 4;
        foreach (var d in displays)
            size += 4 + 4 + 4 + 4 + 4 + 1 + 2 + Encoding.UTF8.GetByteCount(d.DeviceName ?? "");

        var payload = new byte[size];
        int p = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)displays.Count);
        p += 4;

        foreach (var d in displays)
        {
            byte[] name = Encoding.UTF8.GetBytes(d.DeviceName ?? "");
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)d.Index); p += 4;
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(p), d.Left); p += 4;
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(p), d.Top); p += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)d.Width); p += 4;
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(p), (uint)d.Height); p += 4;
            payload[p++] = (byte)(d.IsPrimary ? 1 : 0);
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(p), (ushort)name.Length); p += 2;
            name.CopyTo(payload.AsSpan(p));
            p += name.Length;
        }

        return payload;
    }

    /// <summary>解析 DisplayList 的 payload。</summary>
    public static List<DisplayEntry> ParseDisplayList(ReadOnlySpan<byte> payload)
    {
        var result = new List<DisplayEntry>();
        if (payload.Length < 4) return result;

        int p = 0;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(p)); p += 4;

        for (uint i = 0; i < count; i++)
        {
            if (p + 21 > payload.Length) break;

            int index = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(p)); p += 4;
            int left = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(p)); p += 4;
            int top = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(p)); p += 4;
            int width = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(p)); p += 4;
            int height = (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(p)); p += 4;
            bool isPrimary = (payload[p] & 1) != 0; p += 1;
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(p)); p += 2;

            if (p + nameLen > payload.Length) break;
            string name = Encoding.UTF8.GetString(payload.Slice(p, nameLen));
            p += nameLen;

            result.Add(new DisplayEntry
            {
                Index = index,
                DeviceName = name,
                Left = left,
                Top = top,
                Width = width,
                Height = height,
                IsPrimary = isPrimary,
            });
        }

        return result;
    }

    /// <summary>构造 SelectDisplay 的 payload（显示器序号）。</summary>
    public static byte[] BuildSelectDisplay(int index)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, index < 0 ? DisplayIndexAll : (uint)index);
        return payload;
    }

    /// <summary>解析 SelectDisplay 的 payload（显示器序号，-1 = 整个虚拟桌面）。</summary>
    public static int ParseSelectDisplay(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4)
            throw new ArgumentException("SelectDisplay payload 长度不足", nameof(payload));

        uint v = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        return v == DisplayIndexAll ? -1 : (int)v;
    }

    // ------------------------------------------------------------------
    // 文件传输（FileBegin / FileChunk / FileEnd / FileAck）
    // ------------------------------------------------------------------

    /// <summary>单次文件传输分块大小（字节）。</summary>
    public const int FileChunkSize = 256 * 1024;

    /// <summary>
    /// 构造 FileBegin 的 payload。
    /// 格式：nameLen:u16, name:utf8, totalSize:u32
    /// </summary>
    public static byte[] BuildFileBegin(string fileName, uint totalSize)
    {
        byte[] name = Encoding.UTF8.GetBytes(fileName ?? "");
        var payload = new byte[2 + name.Length + 4];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)name.Length);
        name.CopyTo(payload, 2);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(2 + name.Length), totalSize);
        return payload;
    }

    /// <summary>
    /// 解析 FileBegin 的 payload：文件名 + 总大小。
    /// </summary>
    public static bool TryParseFileBegin(ReadOnlySpan<byte> payload, out string fileName, out uint totalSize)
    {
        fileName = "";
        totalSize = 0;
        if (payload.Length < 2) return false;
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (payload.Length < 2 + nameLen + 4) return false;
        fileName = Encoding.UTF8.GetString(payload.Slice(2, nameLen));
        totalSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(2 + nameLen));
        return true;
    }

    /// <summary>构造 FileEnd 的 payload（当前无额外字段）。</summary>
    public static byte[] BuildFileEnd() => Array.Empty<byte>();

    /// <summary>
    /// 构造 FileAck 的 payload：savedPathLen:u16, savedPath:utf8。
    /// </summary>
    public static byte[] BuildFileAck(string savedPath)
    {
        byte[] path = Encoding.UTF8.GetBytes(savedPath ?? "");
        var payload = new byte[2 + path.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)path.Length);
        path.CopyTo(payload, 2);
        return payload;
    }

    /// <summary>
    /// 解析 FileAck 的 payload：对方保存的路径。
    /// </summary>
    public static bool TryParseFileAck(ReadOnlySpan<byte> payload, out string savedPath)
    {
        savedPath = "";
        if (payload.Length < 2) return false;
        int pathLen = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (payload.Length < 2 + pathLen) return false;
        savedPath = Encoding.UTF8.GetString(payload.Slice(2, pathLen));
        return true;
    }
}

/// <summary>会话类型。</summary>
public enum SessionKind : byte
{
    /// <summary>物理控制台会话。</summary>
    Console = 0,
    /// <summary>RDP / 网络会话。</summary>
    Network = 1,
}

/// <summary>一个可投屏的 Windows 会话。</summary>
public sealed record SessionInfo
{
    /// <summary>会话 ID（Windows 会话号）。</summary>
    public required int Id { get; init; }

    /// <summary>登录用户名。</summary>
    public string UserName { get; init; } = "";

    /// <summary>是否是物理控制台会话。</summary>
    public bool IsConsole { get; init; }
}

/// <summary>触摸事件。</summary>
public readonly record struct InputEvent(InputKind Kind, float X, float Y, float Pressure);

/// <summary>
/// 一个可投到平板上的显示器。
///
/// 平板端用它来显示"主屏 / 副屏"的选择器。
/// </summary>
public sealed record DisplayEntry
{
    /// <summary>显示器序号（对应 <c>EnumDisplayDevices</c> 的 iDevNum，从 0 开始）。</summary>
    public required int Index { get; init; }

    /// <summary>设备名，如 <c>\\.\DISPLAY1</c>。</summary>
    public string DeviceName { get; init; } = "";

    /// <summary>友好名称，如 "Generic PnP Monitor"。</summary>
    public string DeviceString { get; init; } = "";

    /// <summary>在虚拟桌面上的左上角 X（桌面像素）。</summary>
    public int Left { get; init; }

    /// <summary>在虚拟桌面上的左上角 Y（桌面像素）。</summary>
    public int Top { get; init; }

    /// <summary>宽度（像素）。</summary>
    public int Width { get; init; }

    /// <summary>高度（像素）。</summary>
    public int Height { get; init; }

    /// <summary>是否是主显示器（Windows 的"主屏"，任务栏在它上面）。</summary>
    public bool IsPrimary { get; init; }
}

/// <summary>
/// 流参数。断线重连后需重发给平板端，平板据此重建解码器与显示布局。
/// </summary>
public sealed record StreamParams
{
    /// <summary>视频宽度（像素）。</summary>
    public required int Width { get; init; }

    /// <summary>视频高度（像素）。</summary>
    public required int Height { get; init; }

    /// <summary>帧率。</summary>
    public required int Fps { get; init; }

    /// <summary>采集源类型。</summary>
    public required SourceKind SourceKind { get; init; }

    /// <summary>采集区域在桌面上的左上角 X（用于把触摸坐标映射回桌面）。</summary>
    public required int OriginX { get; init; }

    /// <summary>采集区域在桌面上的左上角 Y。</summary>
    public required int OriginY { get; init; }

    /// <summary>采集区域宽度（桌面像素）。</summary>
    public required int RegionWidth { get; init; }

    /// <summary>采集区域高度（桌面像素）。</summary>
    public required int RegionHeight { get; init; }

    /// <summary>源窗口标题（仅用于显示）。</summary>
    public string Title { get; init; } = "";
}

/// <summary>编码参数。</summary>
public sealed record VideoParamSettings
{
    /// <summary>目标码率（bps）。</summary>
    public required int Bitrate { get; init; }

    /// <summary>帧率。</summary>
    public required int Fps { get; init; }

    /// <summary>GOP 长度（秒）。</summary>
    public required int GopSeconds { get; init; }
}
