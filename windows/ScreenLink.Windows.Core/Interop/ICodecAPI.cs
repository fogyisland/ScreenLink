using System.Runtime.InteropServices;

namespace ScreenLink.Windows.Core.Interop;

/// <summary>
/// COM 接口 ICodecAPI。
///
/// vtable 槽位顺序取自官方 win32metadata
/// (Windows.Win32.Media.MediaFoundation.ICodecAPI)，IID 同源。
/// 用于设置编码器的 codec 私有属性（码率、GOP、Profile 等）。
/// </summary>
[ComImport]
[Guid("b4c70001-901d-31ce-a241-85dc8fa0bf41")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ICodecAPI
{
    [PreserveSig] int IsSupported([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
    [PreserveSig] int IsModifiable([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
    [PreserveSig] int GetParameterRange([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValueMin, IntPtr pValueMax, IntPtr pValueDefault);
    [PreserveSig] int GetParameterValues([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr pValues, out uint pcValues);
    [PreserveSig] int GetDefaultValue([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
    [PreserveSig] int GetValue([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
    [PreserveSig] int SetValue([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);    [PreserveSig] int RegisterForEvent([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pEvent, IntPtr pfnCallback, IntPtr pv);
    [PreserveSig] int UnregisterForEvent([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pEvent);
    [PreserveSig] int SetAllDefaults(IntPtr pOption);
    [PreserveSig] int SetValueWithNotify([MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue, IntPtr pChanged);
    [PreserveSig] int SetAllDefaultsWithNotify(IntPtr pOption, IntPtr pChanged);
    [PreserveSig] int GetAllSettings(IntPtr pOptions);
    [PreserveSig] int SetAllSettings(IntPtr pOptions);
    [PreserveSig] int SetAllSettingsWithNotify(IntPtr pOptions, IntPtr pChanged);
}
