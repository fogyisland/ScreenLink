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

    /// <summary>
    /// Android → Windows：平板端要求**重新扫描**一遍显示器。
    ///
    /// payload: 无
    ///
    /// 什么时候用：用户插拔了显示器 / 改了扩展屏设置之后，
    /// 平板上那份列表是旧的（Windows 不会主动推新的 DisplayList）。
    /// 平板点「扫描」就发这条，Windows 重新枚举一遍再回 DisplayList。
    ///
    /// ⚠️ 老版本 Windows 收到这个类型会走 default 分支忽略掉 ——
    ///    所以加这个类型**不会**破坏与老版本的兼容。
    /// </summary>
    RequestDisplayList = 0x26,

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
    /// payload: nameLen:u16, name:utf8, totalSize:u32, reqIdLen:u16, reqId:utf8
    ///
    /// reqId 是可选尾巴：走完老格式（没有 reqId）也照旧能解析，
    /// 用来区分「用户自己点的发送」和「PC 端浏览时请求的下载」。
    /// 老版本平板不发这一段，解析出来就是空串。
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
    ///
    /// payload: savedPathLen:u16, savedPath:utf8 [, reqIdLen:u16, reqId:utf8]
    ///
    /// ⚠️ reqId 必须放在**尾部**，不能插在前面。
    ///    老版本平板按 `savedPathLen:u16 + savedPath:utf8` 解析，
    ///    reqId 一旦放前面，它会把 reqId 的长度当成路径长度 —— 解析出乱码路径。
    ///    放尾部时老解析器读完路径就停，多出来的字节自然忽略，完全兼容。
    /// </summary>
    FileAck = 0x22,

    // ------------------------------------------------------------------
    // 平板文件浏览（PC -> 平板：列出目录、下载文件）
    //
    // PC 端「文件传递」窗口要能看平板上的文件，所以 PC 变成请求方：
    //   Windows -> Android: FileListReq(路径) -> FileListResp(条目)
    //   Windows -> Android: FileGetReq(路径)   -> 复用 FileBegin/Chunk/End 回传
    //
    // 路径一律是**相对路径**（相对平板的根：App 目录 + 已授权的 SAF 文件夹），
    // 用 `/` 分隔，`""` 表示根。平板自己把相对路径映射成真实的 SAF document id，
    // Windows 端不需要（也不应该）知道 /storage/emulated/0/... 这种绝对路径。
    // ------------------------------------------------------------------

    /// <summary>
    /// Windows → Android：列一个目录。
    ///
    /// payload: reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8
    /// </summary>
    FileListReq = 0x23,

    /// <summary>
    /// Android → Windows：目录列表结果。
    ///
    /// payload: reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8,
    ///          rootCount:u8, { rootIdLen:u16, rootId:utf8, rootNameLen:u16, rootName:utf8 }*,
    ///          count:u32, { nameLen:u16, name:utf8, size:u32, flags:u8, mtime:u64 }*
    ///   flags: bit0 = 是目录
    ///
    /// rootCount 只在 relPath 为空（列根）时有意义 —— PC 端用它展示
    /// 「App 目录」「下载」等几个可浏览的根，让用户能选进哪个。
    /// </summary>
    FileListResp = 0x24,

    /// <summary>
    /// Windows → Android：请把某个文件发给我（平板作为发起方回传）。
    ///
    /// payload: reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8
    ///
    /// 平板收到后立刻用 FileBegin/FileChunk/FileEnd 回传该文件，
    /// 并在 FileBegin 的 reqId 里带回同一个 id —— 这样 PC 端能对上
    /// 「这个文件是我刚请求的」，不会和用户自己点的发送混在一起。
    /// </summary>
    FileGetReq = 0x25,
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
    ///
    /// ⚠️ `displayIndex` 追加在**末尾**（title 之后）—— 老版本的平板端解析完
    ///    title 就结束，多出来的 4 字节它直接忽略，所以是兼容的。
    public static byte[] BuildStreamConfig(
        int width, int height, int fps,
        SourceKind sourceKind,
        int originX, int originY, int regionWidth, int regionHeight,
        string title, int displayIndex = -1)
    {
        byte[] titleBytes = Encoding.UTF8.GetBytes(title ?? "");
        var payload = new byte[4 * 6 + 1 + 4 + 2 + titleBytes.Length + 4];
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
        titleBytes.CopyTo(payload.AsSpan(p)); p += titleBytes.Length;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(p), displayIndex);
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
    /// 格式：nameLen:u16, name:utf8, totalSize:u32, reqIdLen:u16, reqId:utf8
    ///
    /// <paramref name="reqId"/> 为空时**只写前三段**（老格式）——
    /// 旧版平板只认这个长度，多写一段会让它按老布局解析出垃圾。
    /// </summary>
    public static byte[] BuildFileBegin(string fileName, uint totalSize, string reqId = "")
    {
        byte[] name = Encoding.UTF8.GetBytes(fileName ?? "");
        byte[] id = reqId is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(reqId);
        int extra = id.Length > 0 ? 2 + id.Length : 0;
        var payload = new byte[2 + name.Length + 4 + extra];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)name.Length);
        name.CopyTo(payload, 2);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(2 + name.Length), totalSize);
        if (id.Length > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2 + name.Length + 4), (ushort)id.Length);
            id.CopyTo(payload, 2 + name.Length + 4 + 2);
        }
        return payload;
    }

    /// <summary>
    /// 解析 FileBegin 的 payload：文件名 + 总大小（+ 可选的 reqId）。
    ///
    /// 没有 reqId 尾巴的老格式也认，<paramref name="reqId"/> 返回空串。
    /// </summary>
    public static bool TryParseFileBegin(ReadOnlySpan<byte> payload, out string fileName, out uint totalSize)
        => TryParseFileBegin(payload, out fileName, out totalSize, out _);

    /// <summary>同 <see cref="TryParseFileBegin(ReadOnlySpan{byte}, out string, out uint)"/>，额外带出 reqId。</summary>
    public static bool TryParseFileBegin(ReadOnlySpan<byte> payload, out string fileName,
                                         out uint totalSize, out string reqId)
    {
        fileName = "";
        totalSize = 0;
        reqId = "";
        if (payload.Length < 2) return false;
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (payload.Length < 2 + nameLen + 4) return false;
        fileName = Encoding.UTF8.GetString(payload.Slice(2, nameLen));
        totalSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(2 + nameLen));

        // 可选尾巴：老发送方没有这一段
        int tail = 2 + nameLen + 4;
        if (payload.Length >= tail + 2)
        {
            int idLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(tail));
            if (payload.Length >= tail + 2 + idLen)
            {
                reqId = Encoding.UTF8.GetString(payload.Slice(tail + 2, idLen));
            }
        }
        return true;
    }

    /// <summary>构造 FileEnd 的 payload（当前无额外字段）。</summary>
    public static byte[] BuildFileEnd() => Array.Empty<byte>();

    /// <summary>
    /// 构造 FileAck 的 payload：savedPathLen:u16, savedPath:utf8 [, reqIdLen:u16, reqId:utf8]。
    ///
    /// <paramref name="reqId"/> 为空时只写老格式（路径），保持对旧版平板的兼容。
    /// </summary>
    public static byte[] BuildFileAck(string savedPath, string reqId = "")
    {
        byte[] path = Encoding.UTF8.GetBytes(savedPath ?? "");
        byte[] id = reqId is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(reqId);
        int extra = id.Length > 0 ? 2 + id.Length : 0;
        var payload = new byte[2 + path.Length + extra];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)path.Length);
        path.CopyTo(payload, 2);
        if (id.Length > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2 + path.Length), (ushort)id.Length);
            id.CopyTo(payload, 2 + path.Length + 2);
        }
        return payload;
    }

    /// <summary>
    /// 解析 FileAck 的 payload：对方保存的路径（+ 可选的 reqId）。
    /// </summary>
    public static bool TryParseFileAck(ReadOnlySpan<byte> payload, out string savedPath)
        => TryParseFileAck(payload, out savedPath, out _);

    /// <summary>同 <see cref="TryParseFileAck(ReadOnlySpan{byte}, out string)"/>，额外带出 reqId。</summary>
    public static bool TryParseFileAck(ReadOnlySpan<byte> payload, out string savedPath, out string reqId)
    {
        savedPath = "";
        reqId = "";
        if (payload.Length < 2) return false;
        int pathLen = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (payload.Length < 2 + pathLen) return false;
        savedPath = Encoding.UTF8.GetString(payload.Slice(2, pathLen));

        // 可选尾巴：老接收方没有这一段
        int tail = 2 + pathLen;
        if (payload.Length >= tail + 2)
        {
            int idLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(tail));
            if (payload.Length >= tail + 2 + idLen)
                reqId = Encoding.UTF8.GetString(payload.Slice(tail + 2, idLen));
        }
        return true;
    }

    // ------------------------------------------------------------------
    // 平板文件浏览（FileListReq / FileListResp / FileGetReq）
    // ------------------------------------------------------------------

    /// <summary>
    /// 构造 FileListReq / FileGetReq 的 payload：reqIdLen:u16, reqId:utf8, relPathLen:u16, relPath:utf8。
    ///
    /// 两个消息的 payload 布局完全一样（只是语义不同），所以共用一个构造器 ——
    /// 少一个函数就少一处写错字节的机会。
    /// </summary>
    public static byte[] BuildFileBrowseRequest(string reqId, string relPath)
    {
        byte[] id = Encoding.UTF8.GetBytes(reqId ?? "");
        byte[] path = Encoding.UTF8.GetBytes(relPath ?? "");
        var payload = new byte[2 + id.Length + 2 + path.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)id.Length);
        id.CopyTo(payload, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(2 + id.Length), (ushort)path.Length);
        path.CopyTo(payload, 2 + id.Length + 2);
        return payload;
    }

    /// <summary>解析 FileListReq / FileGetReq 的 payload。</summary>
    public static bool TryParseFileBrowseRequest(ReadOnlySpan<byte> payload, out string reqId, out string relPath)
    {
        reqId = "";
        relPath = "";
        if (payload.Length < 2) return false;
        int idLen = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (payload.Length < 2 + idLen + 2) return false;
        reqId = Encoding.UTF8.GetString(payload.Slice(2, idLen));
        int pathLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2 + idLen));
        if (payload.Length < 2 + idLen + 2 + pathLen) return false;
        relPath = Encoding.UTF8.GetString(payload.Slice(2 + idLen + 2, pathLen));
        return true;
    }

    /// <summary>构造 FileListResp 的 payload。</summary>
    public static byte[] BuildFileListResp(
        string reqId,
        string relPath,
        IReadOnlyList<FileRoot>? roots,
        IReadOnlyList<FileEntry> entries)
    {
        using var ms = new MemoryStream();

        void WriteStr(Stream s, string v)
        {
            byte[] b = Encoding.UTF8.GetBytes(v ?? "");
            s.Write(BitConverter.GetBytes((ushort)b.Length).AsSpan(0, 2));
            s.Write(b);
        }

        // reqIdLen + reqId + relPathLen + relPath
        WriteStr(ms, reqId ?? "");
        WriteStr(ms, relPath ?? "");

        // 根列表（只在目录为根时有内容）
        roots ??= Array.Empty<FileRoot>();
        ms.WriteByte((byte)Math.Min(roots.Count, 255));
        foreach (var r in roots.Take(255))
        {
            WriteStr(ms, r.Id);
            WriteStr(ms, r.Name);
        }

        // 条目
        var list = entries ?? Array.Empty<FileEntry>();
        ms.Write(BitConverter.GetBytes((uint)list.Count).AsSpan(0, 4));
        foreach (var e in list)
        {
            WriteStr(ms, e.Name);
            ms.Write(BitConverter.GetBytes((uint)Math.Max(0, e.Size)).AsSpan(0, 4));
            ms.WriteByte(e.IsDir ? (byte)1 : (byte)0);
            ms.Write(BitConverter.GetBytes(e.ModifiedUnixMs).AsSpan(0, 8));
        }

        return ms.ToArray();
    }

    /// <summary>解析 FileListResp 的 payload。</summary>
    public static bool TryParseFileListResp(
        ReadOnlySpan<byte> payload,
        out string reqId,
        out string relPath,
        out List<FileRoot> roots,
        out List<FileEntry> entries)
    {
        reqId = "";
        relPath = "";
        roots = new List<FileRoot>();
        entries = new List<FileEntry>();

        // ⚠️ 读字符串的小工具写成**静态局部函数**并把 buffer 显式传进来：
        //    ReadOnlySpan 是 ref struct，不能被 lambda / 捕获它的局部函数引用
        //    （CS9108）。以前把它写在闭包里直接编译不过。
        int pos = 0;
        static bool ReadStr(ReadOnlySpan<byte> buf, ref int p, out string value)
        {
            value = "";
            if (buf.Length < p + 2) return false;
            int len = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(p));
            p += 2;
            if (buf.Length < p + len) return false;
            value = Encoding.UTF8.GetString(buf.Slice(p, len));
            p += len;
            return true;
        }

        if (!ReadStr(payload, ref pos, out reqId)) return false;
        if (!ReadStr(payload, ref pos, out relPath)) return false;

        if (payload.Length < pos + 1) return false;
        int rootCount = payload[pos];
        pos += 1;
        for (int i = 0; i < rootCount; i++)
        {
            if (!ReadStr(payload, ref pos, out string id)) return false;
            if (!ReadStr(payload, ref pos, out string name)) return false;
            roots.Add(new FileRoot { Id = id, Name = name });
        }

        if (payload.Length < pos + 4) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(pos));
        pos += 4;
        // 防御：长度明显不对就别读了（对端实现有 bug 时不要死循环 / 越界）
        if (count > 100_000) return false;

        for (int i = 0; i < count; i++)
        {
            if (!ReadStr(payload, ref pos, out string name)) return false;
            if (payload.Length < pos + 4 + 1 + 8) return false;
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(pos));
            pos += 4;
            bool isDir = payload[pos] != 0;
            pos += 1;
            long mtime = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(pos));
            pos += 8;
            entries.Add(new FileEntry { Name = name, Size = size, IsDir = isDir, ModifiedUnixMs = mtime });
        }

        return true;
    }
}

/// <summary>平板上一个可浏览的根目录（App 目录 / 用户选的 SAF 文件夹）。</summary>
public sealed class FileRoot
{
    /// <summary>相对路径前缀（PC 端后续列目录就用它）。</summary>
    public string Id { get; set; } = "";

    /// <summary>给用户看的名字。</summary>
    public string Name { get; set; } = "";
}

/// <summary>平板上的一个文件 / 目录条目（文件名是相对改名后的显示名）。</summary>
public sealed class FileEntry
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public bool IsDir { get; set; }

    /// <summary>修改时间（Unix ms；拿不到就是 0）。</summary>
    public long ModifiedUnixMs { get; set; }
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

    /// <summary>
    /// 当前投的显示器序号（-1 = 整个虚拟桌面 / 不是按显示器采集）。
    ///
    /// 平板端拿它**纠正自己的选中状态**：Windows 可能保存着"投某块屏"的配置，
    /// 而平板刚连上时只知道"还没选过"。不纠偏的话，平板上勾选列表会默认停在
    /// 「整个桌面」，用户点「整个桌面」时被幂等判断吃掉 → 点了没反应。
    /// </summary>
    public int DisplayIndex { get; init; } = -1;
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
