using System.Text;

namespace ScreenLink.Windows.Core.Transport;

/// <summary>
/// 文件名净化：把**对端给的**文件名变成一个能安全落盘的名字。
///
/// ⚠️ 为什么必须净化（这不是"洁癖"，有实测出来的真实后果）：
///
/// 对端的 FileBegin 里带一个 name，我们拿去落盘。`Path.GetFileName()` 能挡掉
/// 路径分隔符（`../../evil.txt` → `evil.txt`），但**挡不住**下面这些：
///
/// | 名字      | Path.GetFileName 之后 | 后果
/// |-----------|----------------------|------
/// | `..`      | `..`（没变！）        | Path.Combine(recvDir, "..") → **接收目录的上一层**（实测逃逸）
/// | `NUL`     | `NUL`                | 写进**空设备**：Move 返回成功、磁盘上**没有文件**、
/// |           |                      |   Agent 照样回 FileAck → 用户看到「已发送」但文件不见了（实测）
/// | `CON`     | `CON`                | 同上（控制台设备）
/// | `COM1`    | `COM1`               | 同上
/// | `a:b.txt` | `a:b.txt`            | `:` 是 NTFS 保留字符 → File.Move 抛异常 → 传输失败
/// | `a*b?.txt`| `a*b?.txt`           | `*` `?` 同上
/// | 含换行    | 原样                 | **日志伪造**（一行日志能伪装成多条）+ UI 文本伪造
/// | 超长名    | 原样                 | 落盘抛异常 → 文件永远停在 .part
///
/// ⚠️ Android 端也有一份等价实现（`SafeFileName.kt`）——
///    两边的规则必须一致，否则同一个文件在两端落出来的名字不一样。
/// </summary>
public static class SafeFileName
{
    /// <summary>Windows 保留设备名（不区分大小写、不看扩展名）。</summary>
    private static readonly string[] ReservedNames =
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>名字最长多少字符（不含路径）。</summary>
    public const int MaxLength = 128;

    /// <summary>
    /// 净化文件名。**永远返回一个非空、只含安全字符的名字**。
    /// </summary>
    /// <param name="raw">对端给的名字（不可信）。</param>
    /// <param name="fallback">净化后为空时用的兜底名。</param>
    public static string Sanitize(string? raw, string fallback = "file")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;

        // ① 只取最后一段（挡掉目录分隔符）——
        //    注意 `Path.GetFileName("..")` 会**原样返回 ".."**，所以还得继续往下走。
        string leaf = raw;
        int cut = leaf.LastIndexOfAny(new[] { '\\', '/', ':' });
        if (cut >= 0) leaf = leaf[(cut + 1)..];

        // ② 去掉不允许的字符：控制字符（含换行/制表符）、路径分隔符、
        //    NTFS 保留字符（< > : " / \ | ? *）。
        //    这些字符在 Windows 上要么非法，要么能用来伪造日志/UI。
        var sb = new StringBuilder(leaf.Length);
        foreach (char c in leaf)
        {
            if (c < 0x20) continue;                 // 控制字符（含 \n \r \t）
            if (c == '<' || c == '>' || c == ':' || c == '"' ||
                c == '/' || c == '\\' || c == '|' || c == '?' || c == '*') continue;
            sb.Append(c);
        }
        string name = sb.ToString().Trim();

        // ③ 去掉结尾的点和空格 —— Windows 自己也会去掉，
        //    不去的话"file."和"file"在磁盘上是同一个文件（用户会看到覆盖）。
        name = name.TrimEnd('.', ' ');

        // ④ 挡掉 "." / ".."（上跳）
        if (name.Length == 0 || name == "." || name == "..") return fallback;

        // ⑤ 保留设备名 → 在**设备名部分**后面插下划线
        //
        // ⚠️ Windows 的判定规则是：**去掉所有扩展名**后再比对保留名。
        //   "NUL.txt" 的设备名部分是 "NUL" —— 它照样会写到设备上！
        //   所以不能只取最后一个扩展名，要把第一个 '.' 之前的部分单独拎出来。
        //
        // ⚠️ 下划线要插在**第一个点之前**（"NUL.txt" → "NUL_.txt"），
        //    加在末尾（"NUL.txt_"）没用 —— 设备名部分还是 "NUL"。
        if (IsReserved(DeviceStem(name)))
        {
            int dot = name.IndexOf('.');
            name = dot < 0 ? name + "_" : name[..dot] + "_" + name[dot..];
        }

        // ⑥ 太长 → 截断（保留扩展名）
        if (name.Length > MaxLength)
        {
            string ext = Path.GetExtension(name);
            if (ext.Length > 16) ext = "";          // 扩展名本身也可能很长
            int keep = MaxLength - ext.Length;
            if (keep < 1) keep = 1;
            name = name[..keep] + ext;
        }

        return name.Length == 0 ? fallback : name;
    }

    /// <summary>
    /// 取「设备名部分」：第一个 '.' 之前的部分。
    ///
    /// Windows 的保留设备名判定就是这样 —— "NUL.txt" 的设备名部分是 "NUL"，
    /// 它照样写到设备上（不是写到 "NUL.txt" 文件）。
    /// </summary>
    private static string DeviceStem(string name)
    {
        int dot = name.IndexOf('.');
        return dot < 0 ? name : name[..dot];
    }

    /// <summary>是不是 Windows 保留设备名。</summary>
    private static bool IsReserved(string stem)
    {
        if (string.IsNullOrEmpty(stem)) return false;
        foreach (string r in ReservedNames)
        {
            if (stem.Equals(r, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
