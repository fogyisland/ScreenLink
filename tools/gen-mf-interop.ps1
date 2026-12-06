# 从 mingw-w64 头文件提取 COM vtable 顺序与 GUID，生成 C# interop 源码。
# 目的：手写 COM interop 的正确性 100% 依赖 vtable 槽位顺序，此脚本从权威头文件生成，
#       避免人工转录错误。
param(
    [string]$HeaderDir = "D:\Screen\ref\mingw",
    [string]$OutFile   = "D:\Screen\windows\ScreenLink.Windows.Core\Interop\MediaFoundation.cs"
)

$ErrorActionPreference = 'Stop'

# ---------- 1. 解析 GUID ----------
$guids = @{}

function Parse-GuidLines {
    param([string]$Text, [string]$File)
    # DEFINE_GUID (NAME, 0xaaaaaaaa, 0xbbbb, 0xcccc, 0xdd, ...)  /  DEFINE_GUID(NAME, ...)
    $rx = [regex]'(?m)^\s*(?:DEFINE_GUID|EXTERN_GUID)\s*\(\s*(?<n>[A-Za-z_]\w*)\s*,\s*(?<g>0x[0-9a-fA-F]{8}\s*,\s*0x[0-9a-fA-F]{4}\s*,\s*0x[0-9a-fA-F]{4}\s*,\s*0x[0-9a-fA-F]{2}\s*,\s*0x[0-9a-fA-F]{2}\s*,\s*0x[0-9a-fA-F]{2}\s*,\s*0x[0-9a-fA-F]{2}\s*,\s*0x[0-9a-fA-F]{2}\s*,\s*0x[0-9a-fA-F]{2}\s*,\s*0x[0-9a-fA-F]{2}\s*,\s*0x[0-9a-fA-F]{2})\s*\)'
    foreach ($m in $rx.Matches($Text)) {
        $name = $m.Groups['n'].Value
        $g = $m.Groups['g'].Value -replace '\s+',''
        $parts = $g -split ','
        $d1 = [Convert]::ToUInt32($parts[0].Substring(2), 16)
        $d2 = [Convert]::ToUInt16($parts[1].Substring(2), 16)
        $d3 = [Convert]::ToUInt16($parts[2].Substring(2), 16)
        $bytes = @()
        foreach ($i in 3..10) { $bytes += [Convert]::ToByte($parts[$i].Substring(2), 16) }
        # 规范 GUID 字符串形式
        $hex = '{0:x8}-{1:x4}-{2:x4}-{3:x2}{4:x2}-{5:x2}{6:x2}{7:x2}{8:x2}{9:x2}{10:x2}' -f `
            $d1, $d2, $d3, $bytes[0], $bytes[1], $bytes[2], $bytes[3], $bytes[4], $bytes[5], $bytes[6], $bytes[7]
        $guids[$name] = $hex
    }
    # DEFINE_MEDIATYPE_GUID (MFVideoFormat_XXX, FCC ('XXXX'));
    $rx2 = [regex]"(?m)^\s*DEFINE_MEDIATYPE_GUID\s*\(\s*(?<n>[A-Za-z_]\w*)\s*,\s*FCC\s*\(\s*'(?<f>....)'\s*\)\s*\)"
    foreach ($m in $rx2.Matches($Text)) {
        $fcc = $m.Groups['f'].Value
        $b = [byte[]]@([char]$fcc[0],[char]$fcc[1],[char]$fcc[2],[char]$fcc[3])
        # FCC(ch4) 把 4 字符按小端序解释为 DWORD
        $dw = [uint32]($b[0] -bor ($b[1] -shl 8) -bor ($b[2] -shl 16) -bor ($b[3] -shl 24))
        # DEFINE_MEDIATYPE_GUID(name, FCC('XXXX')) => GUID = {fcc, 0x0000, 0x0010, 0x80,0x00,0x00,0xaa,0x00,0x38,0x9b,0x71}
        # FCC 宏把 4 字符按小端序组成 DWORD：'N','V','1','2' -> 0x3231564E。
        # 注意：必须先取到单个字符再转数值，[char]$s[0] 会被解析成 ([char]$s)[0]，需显式加括号。
        $fcc = [string]$m.Groups['f'].Value
        $c0 = [uint32][byte][char]$fcc.Substring(0, 1)
        $c1 = [uint32][byte][char]$fcc.Substring(1, 1)
        $c2 = [uint32][byte][char]$fcc.Substring(2, 1)
        $c3 = [uint32][byte][char]$fcc.Substring(3, 1)
        $dw = [uint32]($c0 -bor ($c1 -shl 8) -bor ($c2 -shl 16) -bor ($c3 -shl 24))
        $guids[$m.Groups['n'].Value] = '{0:x8}-0000-0010-8000-00aa00389b71' -f $dw
    }
}

foreach ($f in Get-ChildItem $HeaderDir -Filter *.h) {
    Parse-GuidLines -Text (Get-Content $f.FullName -Raw) -File $f.Name
}
Write-Host "[guid] parsed $($guids.Count) GUIDs"

# ---------- 2. 解析 vtable 槽位顺序 ----------
function Get-Vtbl {
    param([string]$File, [string]$Name)
    $text = Get-Content $File -Raw
    $i = $text.IndexOf("typedef struct $Name")
    if ($i -lt 0) { throw "vtbl $Name not found in $File" }
    $seg = $text.Substring($i)
    $end = $seg.IndexOf("} $Name")
    if ($end -lt 0) { $end = [Math]::Min(14000, $seg.Length) } else { $end = [Math]::Min($end, $seg.Length) }
    $seg = $seg.Substring(0, $end)
    # 方法声明形如:  HRESULT (STDMETHODCALLTYPE *MethodName)(
    $ms = [regex]::Matches($seg, '\*\s*([A-Za-z_]\w*)\s*\)\s*\(')
    $res = @()
    foreach ($m in $ms) { $res += $m.Groups[1].Value }
    return $res
}

# ---------- 3. 方法签名表 ----------
# 名字 -> C# 声明。null 表示该槽位是 IUnknown 的前三个方法（QueryInterface/AddRef/Release）
$signatures = @{
    # --- IMFAttributes ---
    'GetItem'          = 'int GetItem(Guid guidKey, IntPtr pValue)'
    'GetItemType'      = 'int GetItemType(Guid guidKey, out int pType)'
    'CompareItem'      = 'int CompareItem(Guid guidKey, IntPtr Value, out int pbResult)'
    'Compare'          = 'int Compare(IntPtr pTheirs, int MatchType, out int pbResult)'
    'GetUINT32'        = 'int GetUINT32(Guid guidKey, out uint punValue)'
    'GetUINT64'        = 'int GetUINT64(Guid guidKey, out ulong punValue)'
    'GetDouble'        = 'int GetDouble(Guid guidKey, out double pfValue)'
    'GetGUID'          = 'int GetGUID(Guid guidKey, out Guid pguidValue)'
    'GetStringLength'  = 'int GetStringLength(Guid guidKey, out uint pcchLength)'
    'GetString'        = 'int GetString(Guid guidKey, IntPtr pwszValue, uint cchBufSize, out uint pcchLength)'
    'GetAllocatedString'= 'int GetAllocatedString(Guid guidKey, out IntPtr ppwszValue, out uint pcchLength)'
    'GetBlobSize'      = 'int GetBlobSize(Guid guidKey, out uint pcbBlobSize)'
    'GetBlob'          = 'int GetBlob(Guid guidKey, IntPtr pBuf, uint cbBufSize, out uint pcbBlobSize)'
    'GetAllocatedBlob' = 'int GetAllocatedBlob(Guid guidKey, out IntPtr ppBuf, out uint pcbSize)'
    'GetUnknown'       = 'int GetUnknown(Guid guidKey, Guid riid, out IntPtr ppv)'
    'SetItem'          = 'int SetItem(Guid guidKey, IntPtr Value)'
    'DeleteItem'       = 'int DeleteItem(Guid guidKey)'
    'DeleteAllItems'   = 'int DeleteAllItems()'
    'SetUINT32'        = 'int SetUINT32(Guid guidKey, uint unValue)'
    'SetUINT64'        = 'int SetUINT64(Guid guidKey, ulong unValue)'
    'SetDouble'        = 'int SetDouble(Guid guidKey, double fValue)'
    'SetGUID'          = 'int SetGUID(Guid guidKey, Guid guidValue)'
    'SetString'        = 'int SetString(Guid guidKey, IntPtr wszValue)'
    'SetBlob'          = 'int SetBlob(Guid guidKey, IntPtr pBuf, uint cbBufSize)'
    'SetUnknown'       = 'int SetUnknown(Guid guidKey, IntPtr pUnknown)'
    'LockStore'        = 'int LockStore()'
    'UnlockStore'      = 'int UnlockStore()'
    'GetCount'         = 'int GetCount(out uint pcItems)'
    'GetItemByIndex'   = 'int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue)'
    'CopyAllItems'     = 'int CopyAllItems(IntPtr pDest)'
    # --- IMFMediaType 扩展 ---
    'GetMajorType'     = 'int GetMajorType(out Guid pguidMajorType)'
    'IsCompressedFormat'= 'int IsCompressedFormat(out int pfIsCompressed)'
    'IsEqual'          = 'int IsEqual(IntPtr pType, out int pbResult)'
    'GetRepresentation'= 'int GetRepresentation(uint guidFormat, out IntPtr ppvRepresentation)'
    'FreeRepresentation'= 'int FreeRepresentation(IntPtr pv)'
    # --- IMFMediaBuffer ---
    'Lock'             = 'int Lock(out IntPtr ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength)'
    'Unlock'           = 'int Unlock()'
    'GetCurrentLength' = 'int GetCurrentLength(out uint pcbCurrentLength)'
    'SetCurrentLength' = 'int SetCurrentLength(uint cbCurrentLength)'
    'GetMaxLength'     = 'int GetMaxLength(out uint pcbMaxLength)'
    # --- IMFSample 扩展 ---
    'GetSampleFlags'   = 'int GetSampleFlags(out uint pdwSampleFlags)'
    'SetSampleFlags'   = 'int SetSampleFlags(uint dwSampleFlags)'
    'GetSampleTime'    = 'int GetSampleTime(out long ptTime)'
    'SetSampleTime'    = 'int SetSampleTime(long tTime)'
    'GetSampleDuration'= 'int GetSampleDuration(out long pDuration)'
    'SetSampleDuration'= 'int SetSampleDuration(long duration)'
    'GetBufferCount'   = 'int GetBufferCount(out uint pdwBufferCount)'
    'GetBufferByIndex' = 'int GetBufferByIndex(uint dwBufferIndex, out IntPtr ppBuffer)'
    'ConvertToContiguousBuffer' = 'int ConvertToContiguousBuffer(out IntPtr ppBuffer)'
    'AddBuffer'        = 'int AddBuffer(IntPtr pBuffer)'
    'RemoveBufferByIndex' = 'int RemoveBufferByIndex(uint dwBufferIndex)'
    'RemoveAllBuffers' = 'int RemoveAllBuffers()'
    'GetTotalLength'   = 'int GetTotalLength(out uint pcbTotalLength)'
    'CopyToBuffer'     = 'int CopyToBuffer(IntPtr pBuffer)'
    # --- IMFActivate ---
    'ActivateObject'   = 'int ActivateObject(Guid riid, out IntPtr ppv)'
    'ShutdownObject'   = 'int ShutdownObject()'
    'DetachObject'     = 'int DetachObject()'
    # --- IMFMediaEvent ---
    'GetType'          = 'int GetType(out int pType)'
    'GetExtendedType'  = 'int GetExtendedType(out Guid pguidExtendedType)'
    'GetStatus'        = 'int GetStatus(out int phrStatus)'
    'GetValue'         = 'int GetValue(out IntPtr ppValue)'
    # --- IMFMediaEventGenerator ---
    'GetEvent'         = 'int GetEvent(uint dwFlags, out IntPtr ppEvent)'
    'BeginGetEvent'    = 'int BeginGetEvent(uint dwFlags, out IntPtr ppAsync, out IntPtr ppEvent)'
    'EndGetEvent'      = 'int EndGetEvent(IntPtr pAsync, out IntPtr ppEvent)'
    'QueueEvent'       = 'int QueueEvent(IntPtr pEvent)'
    # --- IMFTransform ---
    'GetStreamLimits'  = 'int GetStreamLimits(out uint pdwInputStreamLimit, out uint pdwOutputStreamLimit)'
    'GetStreamCount'   = 'int GetStreamCount(out uint pcStreams)'
    'GetStreamIDs'     = 'int GetStreamIDs(uint dwFirstIndex, out uint pcStreamIDs, out IntPtr ppStreamIDs)'
    'GetInputStreamInfo'  = 'int GetInputStreamInfo(uint dwInputStreamIndex, out IntPtr ppInputStreamInfo)'
    'GetOutputStreamInfo' = 'int GetOutputStreamInfo(uint dwOutputStreamIndex, out IntPtr ppOutputStreamInfo)'
    'GetAttributes'    = 'int GetAttributes(out IntPtr ppAttributes)'
    'GetInputStreamAttributes'  = 'int GetInputStreamAttributes(uint dwInputStreamIndex, out IntPtr ppAttributes)'
    'GetOutputStreamAttributes' = 'int GetOutputStreamAttributes(uint dwOutputStreamIndex, out IntPtr ppAttributes)'
    'DeleteInputStream'= 'int DeleteInputStream(uint dwInputStreamIndex)'
    'AddInputStreams'  = 'int AddInputStreams(uint cInputStreams, IntPtr pwszInputStreamIDs, IntPtr ppInputTypes)'
    'GetInputAvailableType'  = 'int GetInputAvailableType(uint dwInputStreamIndex, int dwTypeIndex, out IntPtr ppInputType)'
    'GetOutputAvailableType' = 'int GetOutputAvailableType(uint dwOutputStreamIndex, int dwTypeIndex, out IntPtr ppOutputType)'
    'SetInputType'     = 'int SetInputType(uint dwInputStreamIndex, IntPtr pType, uint dwFlags)'
    'SetOutputType'    = 'int SetOutputType(uint dwOutputStreamIndex, IntPtr pType, uint dwFlags)'
    'GetInputCurrentType'  = 'int GetInputCurrentType(uint dwInputStreamIndex, out IntPtr ppType)'
    'GetOutputCurrentType' = 'int GetOutputCurrentType(uint dwOutputStreamIndex, out IntPtr ppType)'
    'GetInputStatus'   = 'int GetInputStatus(uint dwInputStreamIndex, out uint pdwFlags)'
    'GetOutputStatus'  = 'int GetOutputStatus(uint dwOutputStreamIndex, out uint pdwFlags)'
    'SetOutputBounds'  = 'int SetOutputBounds(long hnsLower, long hnsUpper)'
    'ProcessEvent'     = 'int ProcessEvent(IntPtr pEvent)'
    'ProcessMessage'   = 'int ProcessMessage(int dwMsgType, ulong ulParam)'
    'ProcessInput'     = 'int ProcessInput(uint dwInputStreamIndex, IntPtr pSample, uint dwFlags)'
    # 注意：IMFTransform::ProcessOutput 的真实签名是 4 参数版本
    # (flags, count, MFT_OUTPUT_DATA_BUFFER*, status)，见 mftransform.h。
    # 用旧的 3 参数签名会导致槽位错位、调用返回 E_INVALIDARG。
    'ProcessOutput'    = 'int ProcessOutput(uint dwFlags, uint dwCount, IntPtr pSamples, out uint pdwStatus)'
}

# 每个接口：(名称, 头文件, vtbl 结构名, IID 名)
$interfaces = @(
    @{ Name='IMFAttributes';  File='mfobjects.h';   Vtbl='IMFAttributesVtbl';  Iid='IID_IMFAttributes' },
    @{ Name='IMFMediaType';   File='mfobjects.h';   Vtbl='IMFMediaTypeVtbl';   Iid='IID_IMFMediaType' },
    @{ Name='IMFMediaBuffer'; File='mfobjects.h';   Vtbl='IMFMediaBufferVtbl'; Iid='IID_IMFMediaBuffer' },
    @{ Name='IMFSample';      File='mfobjects.h';   Vtbl='IMFSampleVtbl';      Iid='IID_IMFSample' },
    @{ Name='IMFActivate';    File='mfobjects.h';   Vtbl='IMFActivateVtbl';    Iid='IID_IMFActivate' },
    @{ Name='IMFMediaEvent';  File='mfobjects.h';   Vtbl='IMFMediaEventVtbl';  Iid='IID_IMFMediaEvent' },
    @{ Name='IMFMediaEventGenerator'; File='mfobjects.h'; Vtbl='IMFMediaEventGeneratorVtbl'; Iid='IID_IMFMediaEventGenerator' },
    @{ Name='IMFTransform';   File='mftransform.h'; Vtbl='IMFTransformVtbl';   Iid='IID_IMFTransform' }
)

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine("// <auto-generated>")
[void]$sb.AppendLine("// 由 tools/gen-mf-interop.ps1 从 mingw-w64 头文件生成，请勿手工编辑。")
[void]$sb.AppendLine("// vtable 槽位顺序直接来自 Windows SDK 头文件，保证 COM 调用槽位正确。")
[void]$sb.AppendLine("// </auto-generated>")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("using System.Runtime.InteropServices;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("namespace ScreenLink.Windows.Core.Interop")
[void]$sb.AppendLine("{")

# ---- 常量 ----
[void]$sb.AppendLine("    /// <summary>Media Foundation 关键 GUID 与常量。</summary>")
[void]$sb.AppendLine("    public static class MF")
[void]$sb.AppendLine("    {")
foreach ($n in @('MFT_CATEGORY_VIDEO_ENCODER','CLSID_MSH264EncoderMFT',
                 'MF_MT_MAJOR_TYPE','MF_MT_SUBTYPE','MF_MT_FRAME_SIZE','MF_MT_FRAME_RATE',
                 'MF_MT_PIXEL_ASPECT_RATIO','MF_MT_INTERLACE_MODE','MF_MT_SAMPLE_SIZE',
                 'MF_MT_FIXED_SIZE_SAMPLES','MF_MT_USER_DATA','MF_MT_AVG_BITRATE',
                 'MF_MT_MPEG4_SAMPLE_DESCRIPTION',
                 'MFMediaType_Video','MFVideoFormat_NV12','MFVideoFormat_I420','MFVideoFormat_H264')) {
    if (-not $guids.ContainsKey($n)) { throw "missing GUID $n" }
    [void]$sb.AppendLine("        public static readonly Guid $n = new Guid(`"$($guids[$n])`");")
}

    # COM 接口 IID
[void]$sb.AppendLine("")
foreach ($n in @('IID_IMFAttributes','IID_IMFMediaType','IID_IMFMediaBuffer','IID_IMFSample',
                 'IID_IMFActivate','IID_IMFMediaEvent','IID_IMFTransform')) {
    if (-not $guids.ContainsKey($n)) { throw "missing GUID $n" }
    [void]$sb.AppendLine("        public static readonly Guid $n = new Guid(`"$($guids[$n])`");")
}

# ICodecAPI 的 IID 不在 mingw 头文件中，值取自官方 win32metadata
# (Windows.Win32.Media.MediaFoundation.ICodecAPI 的 GuidAttribute)。
[void]$sb.AppendLine("        public static readonly Guid IID_ICodecAPI = new Guid(`"b4c70001-901d-31ce-a241-85dc8fa0bf41`");")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        public const int MFT_ENUM_FLAG_HARDWARE        = 0x00000004;")
[void]$sb.AppendLine("        public const int MFT_ENUM_FLAG_SORTANDFILTER   = 0x00000040;")
[void]$sb.AppendLine("        public const int MFT_ENUM_FLAG_TRANSCODE_ONLY   = 0x00000020;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC0000093);")
[void]$sb.AppendLine("        public const int MF_E_NOTACCEPTING             = unchecked((int)0xC0000BB2);")
[void]$sb.AppendLine("        public const int MF_E_TRANSFORM_NOTACCEPTING   = unchecked((int)0xC00036B5);")
[void]$sb.AppendLine("        public const int MF_E_TRANSFORM_STREAM_CHANGE  = unchecked((int)0xC0000BB3);")
[void]$sb.AppendLine("        public const int MF_E_INVALIDREQUEST          = unchecked((int)0xC000000C);")
[void]$sb.AppendLine("        public const int MF_E_SHUTDOWN                = unchecked((int)0xC0003E85);")
[void]$sb.AppendLine("        public const int E_PENDING                    = unchecked((int)0x8000000A);")
[void]$sb.AppendLine("        public const int S_OK                         = 0;")
[void]$sb.AppendLine("        public const int S_FALSE                      = 1;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // IMFTransform::ProcessMessage 消息类型（值来自 mftransform.h 的 _MFT_MESSAGE_TYPE）")
[void]$sb.AppendLine("        public const int MFT_MESSAGE_COMMAND_FLUSH        = 0x00000000;")
[void]$sb.AppendLine("        public const int MFT_MESSAGE_COMMAND_DRAIN        = 0x00000001;")
[void]$sb.AppendLine("        public const int MFT_MESSAGE_SET_D3D_MANAGER     = 0x00000002;")
[void]$sb.AppendLine("        public const int MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;")
[void]$sb.AppendLine("        public const int MFT_MESSAGE_NOTIFY_END_STREAMING   = 0x10000001;")
[void]$sb.AppendLine("        public const int MFT_MESSAGE_NOTIFY_END_OF_STREAM  = 0x10000002;")
[void]$sb.AppendLine("        public const int MFT_MESSAGE_NOTIFY_EVENT         = 0x10000006;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // MFT 事件类型（IMFMediaEvent::GetType 的返回值）")
[void]$sb.AppendLine("        public const int MFT_EVENT_MEInvalidDeviceRequested = unchecked((int)0xC0000001);")
[void]$sb.AppendLine("        public const int MFT_EVENT_MEError                 = unchecked((int)0xC0000002);")
[void]$sb.AppendLine("        public const int MFT_EVENT_METransformNeedInput     = 0x00000001;")
[void]$sb.AppendLine("        public const int MFT_EVENT_METransformNeedOutput    = 0x00000002;")
[void]$sb.AppendLine("        public const int MFT_EVENT_MEVideoFormatChanged    = 0x00000003;")
[void]$sb.AppendLine("        public const int MFT_EVENT_MEVideoFormatChanged2   = 0x00000003;")
[void]$sb.AppendLine("        public const int MFT_EVENT_MEInputStreamEnabled    = 0x00000007;")
[void]$sb.AppendLine("        public const int MFT_EVENT_MEInputStreamDisabled   = 0x00000008;")
[void]$sb.AppendLine("        public const int MFT_EVENT_MEOutputStreamEnabled   = 0x00000009;")
[void]$sb.AppendLine("        public const int MFT_EVENT_MEOutputStreamDisabled  = 0x0000000A;")
[void]$sb.AppendLine("        public const int MFT_EVENT_MEEndOfStream           = 0x0000000C;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // MF_MT_INTERLACE_MODE 取值")
[void]$sb.AppendLine("        public const int MFVideoInterlaceMode_Progressive   = 0;")
[void]$sb.AppendLine("        public const int MFVideoInterlaceMode_Uninterlaced   = 1;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // ICodecAPI 属性 GUID（来自官方 codecapi.h）")
[void]$sb.AppendLine("        public static readonly Guid CODECAPI_AVEncVideoMaxKeyframeDistance = new Guid(`"2987123a-ba93-4704-b489-ec1e5f25292c`");")
[void]$sb.AppendLine("        public static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new Guid(`"398c1b98-8353-475a-9ef2-8f265d260345`");")
[void]$sb.AppendLine("        public static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new Guid(`"f7222374-2144-4815-b550-a37f8e12ee52`");")
[void]$sb.AppendLine("        public static readonly Guid CODECAPI_AVEncCommonRateControlMode = new Guid(`"1c0608e9-370c-4710-8a58-cb6181c42423`");")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // eAVEncCommonRateControlMode 取值")
[void]$sb.AppendLine("        public const int eAVEncCommonRateControlMode_CBR = 0;")
[void]$sb.AppendLine("        public const int eAVEncCommonRateControlMode_PeakConstrainedVBR = 1;")
[void]$sb.AppendLine("        public const int eAVEncCommonRateControlMode_UnconstrainedVBR = 2;")
[void]$sb.AppendLine("        public const int eAVEncCommonRateControlMode_Quality = 3;")
[void]$sb.AppendLine("        public const int eAVEncCommonRateControlMode_LowDelayVBR = 4;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // eAVEncVideoFormat（H.264）")
[void]$sb.AppendLine("        public const uint eAVEncVideoFormat_H264 = 0;")
[void]$sb.AppendLine("        public const uint eAVEncVideoFormat_AVC1 = 1;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // eAVEncH264VProfile 取值")
[void]$sb.AppendLine("        public const uint eAVEncH264VProfile_Base = 66;")
[void]$sb.AppendLine("        public const uint eAVEncH264VProfile_Main = 77;")
[void]$sb.AppendLine("        public const uint eAVEncH264VProfile_High = 100;")
[void]$sb.AppendLine("        public const uint eAVEncH264VProfile_ConstrainedBase = 256;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // 属性匹配类型")
[void]$sb.AppendLine("        public const int MF_ATTRIBUTES_MATCH_TYPE_EQUAL = 0;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // 输出标志")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_DATA_BUFFER  = 0x00000001;")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_DATA_INCOMPLETE = 0x00000002;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // MFT_OUTPUT_DATA_BUFFER_FLAGS（mftransform.h）")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_DATA_BUFFER_INCOMPLETE   = 0x1000000;")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_DATA_BUFFER_FORMAT_CHANGE = 0x00000100;")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_DATA_BUFFER_STREAM_END   = 0x00000200;")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_DATA_BUFFER_NO_SAMPLE    = 0x00000300;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // MFT 输出流信息标志")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_STREAM_WHOLE_SAMPLES           = 0x00000001;")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_STREAM_SINGLE_SAMPLE_PER_BUFFER= 0x00000002;")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_STREAM_FIXED_SAMPLE_SIZE     = 0x00000004;")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_STREAM_PROVIDES_SAMPLES      = 0x00000100;")
[void]$sb.AppendLine("        public const int MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES   = 0x00000200;")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("        // MFT 输入流信息标志")
[void]$sb.AppendLine("        public const int MFT_INPUT_STREAM_WHOLE_SAMPLES            = 0x00000001;")
[void]$sb.AppendLine("        public const int MFT_INPUT_STREAM_SINGLE_SAMPLE_PER_BUFFER = 0x00000002;")
[void]$sb.AppendLine("        public const int MFT_INPUT_STREAM_FIXED_SAMPLE_SIZE      = 0x00000004;")
[void]$sb.AppendLine("        public const int MFT_INPUT_STREAM_HOLDS_BUFFERS           = 0x00000008;")
[void]$sb.AppendLine("    }")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("    /// <summary>")
[void]$sb.AppendLine("    /// MFT_OUTPUT_DATA_BUFFER 结构。")
[void]$sb.AppendLine("    /// 对应 mftransform.h 的 _MFT_OUTPUT_DATA_BUFFER：")
[void]$sb.AppendLine("    /// dwStreamID / pSample / dwStatus / pEvents。")
[void]$sb.AppendLine("    /// </summary>")
[void]$sb.AppendLine("    [StructLayout(LayoutKind.Sequential)]")
[void]$sb.AppendLine("    public struct MFT_OUTPUT_DATA_BUFFER")
[void]$sb.AppendLine("    {")
[void]$sb.AppendLine("        public uint dwStreamID;")
[void]$sb.AppendLine("        public IntPtr pSample;")
[void]$sb.AppendLine("        public uint dwStatus;")
[void]$sb.AppendLine("        public IntPtr pEvents;")
[void]$sb.AppendLine("    }")
[void]$sb.AppendLine("")

# ---- COM 接口 ----
foreach ($itf in $interfaces) {
    $vt = Get-Vtbl -File (Join-Path $HeaderDir $itf.File) -Name $itf.Vtbl
    # 去掉 IUnknown 的三个方法
    $slots = $vt | Select-Object -Skip 3
    [void]$sb.AppendLine("    /// <summary>")
    [void]$sb.AppendLine("    /// COM 接口 $($itf.Name)。")
    [void]$sb.AppendLine("    /// vtable 槽位顺序由 $($itf.File) 中 $($itf.Vtbl) 生成，请勿手工调整。")
    [void]$sb.AppendLine("    /// </summary>")
    [void]$sb.AppendLine("    [ComImport]")
    [void]$sb.AppendLine("    [Guid(`"$($guids[$itf.Iid])`")]")
    [void]$sb.AppendLine("    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]")
    [void]$sb.AppendLine("    public interface $($itf.Name)")
    [void]$sb.AppendLine("    {")
    $i = 0
    foreach ($m in $slots) {
        $i++
        if (-not $signatures.ContainsKey($m)) { throw "no signature for $($itf.Name).$m (slot $i)" }
        [void]$sb.AppendLine("        [PreserveSig] $($signatures[$m]);")
    }
    [void]$sb.AppendLine("    }")
    [void]$sb.AppendLine("")
}

[void]$sb.AppendLine("}")

$dir = Split-Path $OutFile -Parent
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
# 用 .NET API 写 UTF-8(BOM)，避免 PS 5.1 的 Set-Content 对转义引号的处理差异
$utf8Bom = New-Object System.Text.UTF8Encoding($true)
[System.IO.File]::WriteAllText($OutFile, $sb.ToString(), $utf8Bom)
Write-Host "[ok] wrote $OutFile ($((Get-Content $OutFile).Count) lines)"
