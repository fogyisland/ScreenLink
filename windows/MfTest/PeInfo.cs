using System.Text;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 打印一个 PE 文件（.sys / .dll / .exe）的**节表**和**导入表**。
///
/// 用途：调试虚拟 HID 驱动时，确认
///   * 到底导入了哪些 DLL（应该只有 ntoskrnl / WdfLdr / hal）
///   * 有没有 .gfids 节（CFG 的函数指针表）—— 有的话内容必须是合法的，
///     我们用占位符凑出来的假表会让内核的 CFG 检查失败
///
/// 用法：MfTest.exe peinfo &lt;文件路径&gt;
/// </summary>
internal static class PeInfo
{
    public static int Run(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length < 1)
        {
            Console.WriteLine("用法：MfTest.exe peinfo <文件路径>");
            return 1;
        }

        string path = args[0];
        if (!File.Exists(path))
        {
            Console.WriteLine("  找不到文件：" + path);
            return 1;
        }

        byte[] f = File.ReadAllBytes(path);
        int peOff = BitConverter.ToInt32(f, 0x3C);
        if (Encoding.ASCII.GetString(f, peOff, 4) != "PE\0\0")
        {
            Console.WriteLine("  不是 PE 文件");
            return 1;
        }

        int coff = peOff + 4;
        int machine = BitConverter.ToInt16(f, coff);
        int numSections = BitConverter.ToInt16(f, coff + 2);
        int optSize = BitConverter.ToInt16(f, coff + 16);
        int opt = coff + 20;
        int magic = BitConverter.ToInt16(f, opt);
        bool pe32Plus = magic == 0x20B;
        long imageBase = pe32Plus ? BitConverter.ToInt64(f, opt + 24) : BitConverter.ToUInt32(f, opt + 28);

        int numRvaAndSizes = BitConverter.ToInt32(f, opt + (pe32Plus ? 108 : 92));
        int ddOff = opt + (pe32Plus ? 112 : 96);

        Console.WriteLine($"  文件：{path}");
        Console.WriteLine($"  机器：0x{machine:X4}（0x8664 = x64）  映像基址：0x{imageBase:X}");
        Console.WriteLine($"  节（{numSections} 个）：");

        var sections = new List<(string name, int vsize, int vaddr, int rawSize, int rawPtr)>();
        int secOff = opt + optSize;
        for (int i = 0; i < numSections; i++)
        {
            int o = secOff + i * 40;
            string name = Encoding.ASCII.GetString(f, o, 8).TrimEnd('\0');
            int vsize = BitConverter.ToInt32(f, o + 8);
            int vaddr = BitConverter.ToInt32(f, o + 12);
            int rawSize = BitConverter.ToInt32(f, o + 16);
            int rawPtr = BitConverter.ToInt32(f, o + 20);
            int chars = BitConverter.ToInt32(f, o + 36);
            sections.Add((name, vsize, vaddr, rawSize, rawPtr));
            Console.WriteLine($"    {name,-10} 虚拟 0x{vaddr:X8} 大小 0x{vsize:X8}  原始 0x{rawPtr:X8} 大小 0x{rawSize:X8}  特性 0x{chars:X8}");
        }

        // ---- 导入表 ----
        Console.WriteLine("  导入表：");
        if (numRvaAndSizes < 2)
        {
            Console.WriteLine("    （没有数据目录）");
        }
        else
        {
            int importRva = BitConverter.ToInt32(f, ddOff + 8);
            if (importRva == 0)
            {
                Console.WriteLine("    （空）");
            }
            else
            {
                int p = RvaToOffset(sections, importRva);
                while (p > 0 && p + 20 <= f.Length)
                {
                    int origThunk = BitConverter.ToInt32(f, p + 0);
                    int nameRva = BitConverter.ToInt32(f, p + 12);
                    int firstThunk = BitConverter.ToInt32(f, p + 16);
                    if (origThunk == 0 && nameRva == 0 && firstThunk == 0) break;

                    Console.WriteLine($"    {ReadAscii(f, sections, nameRva)}:");
                    int t = RvaToOffset(sections, origThunk != 0 ? origThunk : firstThunk);
                    while (t > 0 && t + 8 <= f.Length)
                    {
                        long val = BitConverter.ToInt64(f, t);
                        if (val == 0) break;
                        if (val < 0)
                            Console.WriteLine($"        序号 {val & 0xFFFF}");
                        else
                            Console.WriteLine($"        {ReadAscii(f, sections, (int)(val & 0x7FFFFFFF) + 2)}");
                        t += 8;
                    }
                    p += 20;
                }
            }
        }

        // ---- CFG 相关的节 ----
        foreach (var s in sections)
        {
            if (s.name == ".gfids" || s.name == ".giats" || s.name == ".00cfg")
            {
                Console.WriteLine($"  {s.name} 节内容（前 96 字节）：");
                int n = Math.Min(96, s.rawSize);
                var sb = new StringBuilder();
                for (int i = 0; i < n; i += 16)
                {
                    sb.Append("    ");
                    for (int j = 0; j < 16 && i + j < n; j++)
                        sb.Append(f[i + j].ToString("X2")).Append(' ');
                    sb.AppendLine();
                }
                Console.Write(sb.ToString());
            }
        }

        return 0;
    }

    private static int RvaToOffset(List<(string name, int vsize, int vaddr, int rawSize, int rawPtr)> sections, int rva)
    {
        foreach (var s in sections)
        {
            int size = Math.Max(s.vsize, s.rawSize);
            if (rva >= s.vaddr && rva < s.vaddr + size)
                return s.rawPtr + (rva - s.vaddr);
        }
        return -1;
    }

    private static string ReadAscii(byte[] f, List<(string name, int vsize, int vaddr, int rawSize, int rawPtr)> sections, int rva)
    {
        int off = RvaToOffset(sections, rva);
        if (off < 0) return "<无效 RVA>";
        var sb = new StringBuilder();
        for (int i = off; i < f.Length && f[i] != 0; i++) sb.Append((char)f[i]);
        return sb.ToString();
    }
}
