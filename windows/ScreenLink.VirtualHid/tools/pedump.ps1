<#
    pedump.ps1 —— 极简 PE 解析器（无外部依赖），用来对比内核驱动镜像。

    用法：
        powershell -ExecutionPolicy Bypass -File tools\pedump.ps1 <path-to-pe> [-Brief]
        powershell -ExecutionPolicy Bypass -File tools\pedump.ps1 <path> -Compare <other-path>
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string] $Path,
    [string] $Compare,
    [switch] $Brief
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$code = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

public static class PeDump
{
    public static string Dump(string path)
    {
        byte[] b = File.ReadAllBytes(path);
        var sb = new StringBuilder();
        var bs = new BinaryReader(new MemoryStream(b));

        if (b.Length < 0x40) { return "!! 文件太小，不是 PE"; }

        ushort mz = bs.ReadUInt16();
        if (mz != 0x5A4D) { return "!! DOS 签名不是 MZ (0x" + mz.ToString("X4") + ")"; }
        bs.BaseStream.Position = 0x3C;
        int lfanew = bs.ReadInt32();
        if (lfanew <= 0 || lfanew + 0x100 > b.Length) { return "!! e_lfanew 非法: 0x" + lfanew.ToString("X"); }

        bs.BaseStream.Position = lfanew;
        uint peSig = bs.ReadUInt32();
        if (peSig != 0x00004550) { return "!! NT 签名不是 PE\\0\\0 (0x" + peSig.ToString("X8") + ")"; }

        ushort machine = bs.ReadUInt16();
        ushort numSec = bs.ReadUInt16();
        uint timeDateStamp = bs.ReadUInt32();
        uint ptrSymTab = bs.ReadUInt32();
        uint numSym = bs.ReadUInt32();
        ushort sizeOptHdr = bs.ReadUInt16();
        ushort characteristics = bs.ReadUInt16();

        sb.AppendLine("== FILE HEADER ==");
        sb.AppendLine(string.Format("  Machine              0x{0:X4}  ({1})", machine, MachineName(machine)));
        sb.AppendLine(string.Format("  NumberOfSections     {0}", numSec));
        sb.AppendLine(string.Format("  TimeDateStamp        0x{0:X8}", timeDateStamp));
        sb.AppendLine(string.Format("  PointerToSymbolTable 0x{0:X8}", ptrSymTab));
        sb.AppendLine(string.Format("  NumberOfSymbols      {0}", numSym));
        sb.AppendLine(string.Format("  SizeOfOptionalHeader 0x{0:X4}", sizeOptHdr));
        sb.AppendLine(string.Format("  Characteristics      0x{0:X4}  [{1}]", characteristics, FileCharFlags(characteristics)));

        // ---- Optional header ----
        long optStart = lfanew + 24;
        bs.BaseStream.Position = optStart;
        ushort magic = bs.ReadUInt16();
        sb.AppendLine("== OPTIONAL HEADER ==");
        sb.AppendLine(string.Format("  Magic                0x{0:X4}  ({1})", magic, magic == 0x20b ? "PE32+" : (magic == 0x10b ? "PE32" : "??")));

        int ddCount;
        long ddStart;
        uint sizeOfCode, sizeOfInitData, sizeOfUninitData, entryPoint, baseOfCode;
        ulong imageBase;
        uint sectionAlignment, fileAlignment;
        uint sizeOfImage, sizeOfHeaders, checkSum;
        ushort subsystem, dllCharacteristics;
        uint loaderFlags;

        if (magic == 0x20b)
        {
            byte majorLinker = bs.ReadByte();
            byte minorLinker = bs.ReadByte();
            sizeOfCode = bs.ReadUInt32();
            sizeOfInitData = bs.ReadUInt32();
            sizeOfUninitData = bs.ReadUInt32();
            entryPoint = bs.ReadUInt32();
            baseOfCode = bs.ReadUInt32();
            imageBase = bs.ReadUInt64();
            sectionAlignment = bs.ReadUInt32();
            fileAlignment = bs.ReadUInt32();
            ushort osMajor = bs.ReadUInt16(); ushort osMinor = bs.ReadUInt16();
            ushort imgMajor = bs.ReadUInt16(); ushort imgMinor = bs.ReadUInt16();
            ushort subMajor = bs.ReadUInt16(); ushort subMinor = bs.ReadUInt16();
            uint win32Ver = bs.ReadUInt32();
            sizeOfImage = bs.ReadUInt32();
            sizeOfHeaders = bs.ReadUInt32();
            checkSum = bs.ReadUInt32();
            subsystem = bs.ReadUInt16();
            dllCharacteristics = bs.ReadUInt16();
            ulong stackReserve = bs.ReadUInt64(); ulong stackCommit = bs.ReadUInt64();
            ulong heapReserve = bs.ReadUInt64(); ulong heapCommit = bs.ReadUInt64();
            loaderFlags = bs.ReadUInt32();
            ddCount = (int)bs.ReadUInt32();
            sb.AppendLine(string.Format("  LinkerVersion        {0}.{1}", majorLinker, minorLinker));
            sb.AppendLine(string.Format("  OSVersion            {0}.{1}   ImageVersion {2}.{3}   SubsystemVersion {4}.{5}", osMajor, osMinor, imgMajor, imgMinor, subMajor, subMinor));
            sb.AppendLine(string.Format("  StackReserve/Commit  0x{0:X}/0x{1:X}   HeapReserve/Commit 0x{2:X}/0x{3:X}", stackReserve, stackCommit, heapReserve, heapCommit));
        }
        else
        {
            return "!! 只支持 PE32+ (x64)，magic=0x" + magic.ToString("X4");
        }

        sb.AppendLine(string.Format("  SizeOfCode           0x{0:X8}", sizeOfCode));
        sb.AppendLine(string.Format("  SizeOfInitializedData 0x{0:X8}", sizeOfInitData));
        sb.AppendLine(string.Format("  SizeOfUninitData     0x{0:X8}", sizeOfUninitData));
        sb.AppendLine(string.Format("  AddressOfEntryPoint  0x{0:X8}", entryPoint));
        sb.AppendLine(string.Format("  BaseOfCode           0x{0:X8}", baseOfCode));
        sb.AppendLine(string.Format("  ImageBase            0x{0:X16}", imageBase));
        sb.AppendLine(string.Format("  SectionAlignment     0x{0:X}  ({0})", sectionAlignment));
        sb.AppendLine(string.Format("  FileAlignment        0x{0:X}  ({0})", fileAlignment));
        sb.AppendLine(string.Format("  SizeOfImage          0x{0:X8}", sizeOfImage));
        sb.AppendLine(string.Format("  SizeOfHeaders        0x{0:X8}", sizeOfHeaders));
        sb.AppendLine(string.Format("  CheckSum             0x{0:X8}", checkSum));
        sb.AppendLine(string.Format("  Subsystem            {0}  ({1})", subsystem, SubsystemName(subsystem)));
        sb.AppendLine(string.Format("  DllCharacteristics   0x{0:X4}  [{1}]", dllCharacteristics, DllCharFlags(dllCharacteristics)));
        sb.AppendLine(string.Format("  LoaderFlags          0x{0:X8}", loaderFlags));
        sb.AppendLine(string.Format("  NumberOfRvaAndSizes  {0}", ddCount));

        // ---- Data directories ----
        ddStart = bs.BaseStream.Position;
        string[] ddNames = new string[] {
            "EXPORT","IMPORT","RESOURCE","EXCEPTION","SECURITY","BASERELOC","DEBUG","ARCHITECTURE",
            "GLOBALPTR","TLS","LOAD_CONFIG","BOUND_IMPORT","IAT","DELAY_IMPORT","CLR","RESERVED" };
        var dirs = new List<uint[]>();
        sb.AppendLine("== DATA DIRECTORIES ==");
        for (int i = 0; i < ddCount; i++)
        {
            uint rva = bs.ReadUInt32(); uint size = bs.ReadUInt32();
            dirs.Add(new uint[] { rva, size });
            if (rva != 0 || size != 0)
            {
                string nm = i < ddNames.Length ? ddNames[i] : ("DIR" + i);
                sb.AppendLine(string.Format("  [{0,2}] {1,-14} RVA 0x{2:X8}  Size 0x{3:X8}", i, nm, rva, size));
            }
        }

        // ---- Section table ----
        long secStart = optStart + sizeOptHdr;
        sb.AppendLine("== SECTIONS ==");
        sb.AppendLine("  Name        VirtAddr   VirtSize   RawPtr     RawSize    Char       Flags");
        var secs = new List<SecInfo>();
        for (int i = 0; i < numSec; i++)
        {
            bs.BaseStream.Position = secStart + (long)i * 40;
            byte[] nmBytes = bs.ReadBytes(8);
            int nlen = 0;
            while (nlen < 8 && nmBytes[nlen] != 0) nlen++;
            string name = Encoding.ASCII.GetString(nmBytes, 0, nlen);
            uint vsize = bs.ReadUInt32();
            uint vaddr = bs.ReadUInt32();
            uint rawSize = bs.ReadUInt32();
            uint rawPtr = bs.ReadUInt32();
            uint relocPtr = bs.ReadUInt32();
            uint linePtr = bs.ReadUInt32();
            ushort nreloc = bs.ReadUInt16();
            ushort nline = bs.ReadUInt16();
            uint ch = bs.ReadUInt32();
            var s = new SecInfo { Name = name, VA = vaddr, VS = vsize, RawPtr = rawPtr, RawSize = rawSize, Char = ch };
            secs.Add(s);
            sb.AppendLine(string.Format("  {0,-10}  0x{1:X6}   0x{2:X6}   0x{3:X6}   0x{4:X6}   0x{5:X8}  [{6}]",
                name, vaddr, vsize, rawPtr, rawSize, ch, SecCharFlags(ch)));
        }

        // ---- Sanity checks ----
        sb.AppendLine("== SANITY ==");
        uint maxEnd = 0;
        foreach (var s in secs)
        {
            uint end = Align(s.VA + (s.VS != 0 ? s.VS : s.RawSize), sectionAlignment);
            if (end > maxEnd) maxEnd = end;
        }
        sb.AppendLine(string.Format("  SectionTableEnd(aligned) 0x{0:X}   SizeOfImage 0x{1:X}   {2}",
            maxEnd, sizeOfImage, maxEnd == sizeOfImage ? "OK" : "*** MISMATCH ***"));
        bool epInCode = false;
        foreach (var s in secs)
            if (entryPoint >= s.VA && entryPoint < s.VA + Math.Max(s.VS, s.RawSize)) { epInCode = true; sb.AppendLine(string.Format("  EntryPoint 0x{0:X} 落在节 [{1}] (VA 0x{2:X}..0x{3:X})", entryPoint, s.Name, s.VA, s.VA + Math.Max(s.VS, s.RawSize))); }
        if (!epInCode) sb.AppendLine(string.Format("  *** EntryPoint 0x{0:X} 不在任何节里 ***", entryPoint));
        sb.AppendLine(string.Format("  SizeOfHeaders 0x{0:X}  {1}", sizeOfHeaders, sizeOfHeaders % fileAlignment == 0 ? "OK(对齐)" : "*** 非 FileAlignment 对齐 ***"));
        sb.AppendLine(string.Format("  SectionAlignment >= FileAlignment ? {0}", sectionAlignment >= fileAlignment ? "OK" : "*** NO ***"));
        bool badChar = false;
        foreach (var s in secs)
        {
            bool r = (s.Char & 0x40000000) != 0, w = (s.Char & 0x80000000) != 0, x = (s.Char & 0x20000000) != 0;
            if (!r && !w && !x) { sb.AppendLine(string.Format("  *** 节 [{0}] Characteristics=0x{1:X8} 既不可读也不可执行 —— 非法 ***", s.Name, s.Char)); badChar = true; }
            if (w && x) { sb.AppendLine(string.Format("  *** 节 [{0}] 可写且可执行 (W+X) —— 内核会拒绝 ***", s.Name)); badChar = true; }
            if (s.RawPtr % fileAlignment != 0) { sb.AppendLine(string.Format("  *** 节 [{0}] PointerToRawData 0x{1:X} 未按 FileAlignment 对齐 ***", s.Name, s.RawPtr)); badChar = true; }
            if (s.RawSize % fileAlignment != 0) { sb.AppendLine(string.Format("  *** 节 [{0}] SizeOfRawData 0x{1:X} 未按 FileAlignment 对齐 ***", s.Name, s.RawSize)); badChar = true; }
            if (s.RawPtr + s.RawSize > (uint)b.Length) { sb.AppendLine(string.Format("  *** 节 [{0}] 原始数据超出文件尾 (0x{1:X} > 0x{2:X}) ***", s.Name, s.RawPtr + s.RawSize, b.Length)); badChar = true; }
        }
        if (!badChar) sb.AppendLine("  节 Characteristics / 对齐：未发现明显问题");
        sb.AppendLine(string.Format("  有 .reloc ? {0}   有 .pdata ? {1}   有 .xdata ? {2}",
            HasSec(secs, ".reloc"), HasSec(secs, ".pdata"), HasSec(secs, ".xdata")));
        if (dirs.Count > 5)
            sb.AppendLine(string.Format("  BASERELOC 目录 RVA 0x{0:X} Size 0x{1:X}", dirs[5][0], dirs[5][1]));
        if (dirs.Count > 4)
            sb.AppendLine(string.Format("  SECURITY  目录 off 0x{0:X} Size 0x{1:X}  ({2})", dirs[4][0], dirs[4][1], dirs[4][1] == 0 ? "未签名" : "已签名"));
        if (dirs.Count > 10)
            sb.AppendLine(string.Format("  LOAD_CONFIG RVA 0x{0:X} Size 0x{1:X}", dirs[10][0], dirs[10][1]));

        // ---- Imports ----
        sb.AppendLine("== IMPORTS ==");
        if (dirs.Count > 1 && dirs[1][0] != 0)
        {
            uint impRva = dirs[1][0];
            int off = RvaToOff(secs, impRva, sectionAlignment);
            if (off < 0) { sb.AppendLine("  *** 导入表 RVA 无法映射到文件偏移 ***"); }
            else
            {
                int k = 0;
                while (true)
                {
                    int p = off + k * 20;
                    if (p + 20 > b.Length) break;
                    uint origFirstThunk = BitConverter.ToUInt32(b, p);
                    uint timeStamp = BitConverter.ToUInt32(b, p + 4);
                    uint forwarder = BitConverter.ToUInt32(b, p + 8);
                    uint nameRva = BitConverter.ToUInt32(b, p + 12);
                    uint firstThunk = BitConverter.ToUInt32(b, p + 16);
                    if (origFirstThunk == 0 && nameRva == 0 && firstThunk == 0) break;
                    int noff = RvaToOff(secs, nameRva, sectionAlignment);
                    string dll = noff >= 0 ? ReadCStr(b, noff) : "??";
                    sb.AppendLine("  " + dll);
                    uint thunk = origFirstThunk != 0 ? origFirstThunk : firstThunk;
                    int toff = RvaToOff(secs, thunk, sectionAlignment);
                    if (toff >= 0)
                    {
                        int n = 0;
                        while (toff + n * 8 + 8 <= b.Length)
                        {
                            ulong val = BitConverter.ToUInt64(b, toff + n * 8);
                            if (val == 0) break;
                            if ((val & 0x8000000000000000UL) != 0)
                                sb.AppendLine(string.Format("      ordinal {0}", val & 0xFFFF));
                            else
                            {
                                int hoff = RvaToOff(secs, (uint)(val & 0x7FFFFFFF), sectionAlignment);
                                if (hoff >= 0 && hoff + 2 < b.Length)
                                    sb.AppendLine("      " + ReadCStr(b, hoff + 2));
                                else sb.AppendLine("      <bad hint RVA>");
                            }
                            n++;
                        }
                    }
                    k++;
                }
            }
        }
        else sb.AppendLine("  (无导入表)");

        // ---- Exports ----
        if (dirs.Count > 0 && dirs[0][0] != 0)
        {
            sb.AppendLine("== EXPORTS ==");
            int eoff = RvaToOff(secs, dirs[0][0], sectionAlignment);
            if (eoff >= 0 && eoff + 40 <= b.Length)
            {
                uint nameRva = BitConverter.ToUInt32(b, eoff + 12);
                uint numFuncs = BitConverter.ToUInt32(b, eoff + 20);
                uint numNames = BitConverter.ToUInt32(b, eoff + 24);
                uint addrFuncs = BitConverter.ToUInt32(b, eoff + 28);
                uint addrNames = BitConverter.ToUInt32(b, eoff + 32);
                int noff = RvaToOff(secs, nameRva, sectionAlignment);
                sb.AppendLine("  DLLName: " + (noff >= 0 ? ReadCStr(b, noff) : "??"));
                sb.AppendLine(string.Format("  NumberOfFunctions {0}  NumberOfNames {1}", numFuncs, numNames));
                int anoff = RvaToOff(secs, addrNames, sectionAlignment);
                for (int i = 0; i < numNames && anoff >= 0; i++)
                {
                    uint nr = BitConverter.ToUInt32(b, anoff + i * 4);
                    int x = RvaToOff(secs, nr, sectionAlignment);
                    if (x >= 0) sb.AppendLine("      " + ReadCStr(b, x));
                }
            }
        }

        sb.AppendLine(string.Format("== FILE SIZE 0x{0:X} ({0}) ==", b.Length));
        return sb.ToString();
    }

    static bool HasSec(List<SecInfo> secs, string n)
    {
        foreach (var s in secs) if (string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static uint Align(uint v, uint a) { return a == 0 ? v : ((v + a - 1) / a) * a; }

    static int RvaToOff(List<SecInfo> secs, uint rva, uint sa)
    {
        foreach (var s in secs)
        {
            uint size = Math.Max(s.VS, s.RawSize);
            if (rva >= s.VA && rva < s.VA + size)
                return (int)(s.RawPtr + (rva - s.VA));
        }
        return -1;
    }

    static string ReadCStr(byte[] b, int off)
    {
        if (off < 0 || off >= b.Length) return "??";
        var sb = new StringBuilder();
        while (off < b.Length && b[off] != 0) { sb.Append((char)b[off]); off++; }
        return sb.ToString();
    }

    class SecInfo { public string Name; public uint VA, VS, RawPtr, RawSize, Char; }

    static string MachineName(ushort m)
    {
        switch (m)
        {
            case 0x8664: return "AMD64";
            case 0x14c: return "I386";
            case 0xAA64: return "ARM64";
            case 0xA641: return "ARM64EC";
            default: return "unknown";
        }
    }

    static string FileCharFlags(ushort c)
    {
        var l = new List<string>();
        if ((c & 0x0001) != 0) l.Add("RELOCS_STRIPPED");
        if ((c & 0x0002) != 0) l.Add("EXECUTABLE_IMAGE");
        if ((c & 0x0004) != 0) l.Add("LINE_NUMS_STRIPPED");
        if ((c & 0x0008) != 0) l.Add("LOCAL_SYMS_STRIPPED");
        if ((c & 0x0010) != 0) l.Add("AGGRESSIVE_WS_TRIM");
        if ((c & 0x0020) != 0) l.Add("LARGE_ADDRESS_AWARE");
        if ((c & 0x0080) != 0) l.Add("BYTES_REVERSED_LO");
        if ((c & 0x0100) != 0) l.Add("32BIT_MACHINE");
        if ((c & 0x0200) != 0) l.Add("DEBUG_STRIPPED");
        if ((c & 0x0400) != 0) l.Add("REMOVABLE_RUN_FROM_SWAP");
        if ((c & 0x0800) != 0) l.Add("NET_RUN_FROM_SWAP");
        if ((c & 0x1000) != 0) l.Add("SYSTEM");
        if ((c & 0x2000) != 0) l.Add("DLL");
        if ((c & 0x4000) != 0) l.Add("UP_SYSTEM_ONLY");
        if ((c & 0x8000) != 0) l.Add("BYTES_REVERSED_HI");
        if (l.Count == 0) l.Add("-none-");
        return string.Join("|", l.ToArray());
    }

    static string DllCharFlags(ushort c)
    {
        var l = new List<string>();
        if ((c & 0x0020) != 0) l.Add("HIGH_ENTROPY_VA");
        if ((c & 0x0040) != 0) l.Add("DYNAMIC_BASE");
        if ((c & 0x0080) != 0) l.Add("FORCE_INTEGRITY");
        if ((c & 0x0100) != 0) l.Add("NX_COMPAT");
        if ((c & 0x0200) != 0) l.Add("NO_ISOLATION");
        if ((c & 0x0400) != 0) l.Add("NO_SEH");
        if ((c & 0x0800) != 0) l.Add("NO_BIND");
        if ((c & 0x1000) != 0) l.Add("APPCONTAINER");
        if ((c & 0x2000) != 0) l.Add("WDM_DRIVER");
        if ((c & 0x4000) != 0) l.Add("GUARD_CF");
        if ((c & 0x8000) != 0) l.Add("TERMINAL_SERVER_AWARE");
        if (l.Count == 0) l.Add("-none-");
        return string.Join("|", l.ToArray());
    }

    static string SecCharFlags(uint c)
    {
        var l = new List<string>();
        if ((c & 0x00000008) != 0) l.Add("NO_PAD");
        if ((c & 0x00000020) != 0) l.Add("CNT_CODE");
        if ((c & 0x00000040) != 0) l.Add("CNT_INIT_DATA");
        if ((c & 0x00000080) != 0) l.Add("CNT_UNINIT_DATA");
        if ((c & 0x00000100) != 0) l.Add("LNK_OTHER");
        if ((c & 0x00000200) != 0) l.Add("LNK_INFO");
        if ((c & 0x00000800) != 0) l.Add("LNK_REMOVE");
        if ((c & 0x00001000) != 0) l.Add("LNK_COMDAT");
        if ((c & 0x00008000) != 0) l.Add("GPREL");
        if ((c & 0x01000000) != 0) l.Add("LNK_NRELOC_OVFL");
        if ((c & 0x02000000) != 0) l.Add("MEM_DISCARDABLE");
        if ((c & 0x04000000) != 0) l.Add("MEM_NOT_CACHED");
        if ((c & 0x08000000) != 0) l.Add("MEM_NOT_PAGED");
        if ((c & 0x10000000) != 0) l.Add("MEM_SHARED");
        if ((c & 0x20000000) != 0) l.Add("MEM_EXECUTE");
        if ((c & 0x40000000) != 0) l.Add("MEM_READ");
        if ((c & 0x80000000) != 0) l.Add("MEM_WRITE");
        if (l.Count == 0) l.Add("*** 0 ***");
        return string.Join("|", l.ToArray());
    }

    static string SubsystemName(ushort s)
    {
        switch (s)
        {
            case 0: return "UNKNOWN";
            case 1: return "NATIVE";
            case 2: return "WINDOWS_GUI";
            case 3: return "WINDOWS_CUI";
            case 9: return "WINDOWS_CE_GUI";
            case 10: return "EFI_APPLICATION";
            case 12: return "XBOX";
            case 13: return "WINDOWS_BOOT_APPLICATION";
            default: return "?";
        }
    }
}
'@

Add-Type -TypeDefinition $code -Language CSharp

Write-Host "################ $Path ################"
Write-Host ([PeDump]::Dump((Resolve-Path $Path).Path))
if ($Compare) {
    Write-Host "################ $Compare ################"
    Write-Host ([PeDump]::Dump((Resolve-Path $Compare).Path))
}
