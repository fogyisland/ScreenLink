using System.Runtime.InteropServices;

namespace ScreenLink.Windows.Core.Interop;

/// <summary>
/// PROPVARIANT 结构（Windows Variant 联合体）。
///
/// ICodecAPI 的 GetValue/SetValue 使用 PROPVARIANT 传递属性值。
/// 这里只实现实际用到的类型：VT_UINT / VT_UINT32 / VT_BOOL / VT_UINT64。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PROPVARIANT
{
    private const int VT_EMPTY = 0;
    private const int VT_BOOL = 0x0002;
    private const int VT_UINT = 0x0010;
    private const int VT_UINT32 = 0x0013;
    private const int VT_UINT64 = 0x0015;

    private ushort _vt;
    private ushort _wReserved1;
    private ushort _wReserved2;
    private ushort _wReserved3;

    // 联合体在 x64 下为 8 字节，x86 下为 8 字节（指针/64 位值）
    private ulong _value;

    public int ValueType => _vt;

    /// <summary>构造一个 VT_UINT 值。</summary>
    public static PROPVARIANT FromUInt(uint value)
    {
        var p = new PROPVARIANT();
        p._vt = VT_UINT;
        p._value = value;
        return p;
    }

    /// <summary>构造一个 VT_UINT64 值。</summary>
    public static PROPVARIANT FromUInt64(ulong value)
    {
        var p = new PROPVARIANT();
        p._vt = VT_UINT64;
        p._value = value;
        return p;
    }

    /// <summary>构造一个 VT_BOOL 值。</summary>
    public static PROPVARIANT FromBool(bool value)
    {
        var p = new PROPVARIANT();
        p._vt = VT_BOOL;
        // VARIANT_BOOL：TRUE = -1 (0xFFFF)，FALSE = 0
        p._value = value ? 0xFFFFFFFFFFFFFFFFUL : 0UL;
        return p;
    }

    /// <summary>清空（释放）PROPVARIANT。</summary>
    public void Clear()
    {
        _vt = VT_EMPTY;
        _value = 0;
    }
}
