$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

# 从 Windows SDK 头文件里提取 COM 接口的 vtable 槽位顺序（含基类）。
#
# 为什么必须这么做：ID3D11DeviceContext 有 60 多个方法，
# 手数槽位几乎必错（这个项目之前就被 Media Foundation 的 vtable 坑过）。
# 头文件里声明的顺序 = vtable 顺序，从这里抄最可靠。

$SdkDir = "C:\Users\Administrator\AppData\Local\Temp\opencode\pkgs\sdkx\c\Include\10.0.29648.0"

$script:HeaderCache = @{}

function Get-Header([string]$rel) {
    if (-not $script:HeaderCache.ContainsKey($rel)) {
        $p = Join-Path $SdkDir $rel
        if (-not (Test-Path $p)) { throw "找不到头文件 $p" }
        $script:HeaderCache[$rel] = [System.IO.File]::ReadAllText($p)
    }
    return $script:HeaderCache[$rel]
}

# 找某个接口在哪个头文件里
$searchOrder = @("shared\dxgi.h", "shared\dxgi1_2.h", "um\d3d11.h")

function Find-Interface([string]$Iface) {
    foreach ($f in $searchOrder) {
        $text = Get-Header $f
        $m = [regex]::Match($text, [regex]::Escape($Iface) + "\s*:\s*public\s+(\w+)")
        if ($m.Success) {
            # 往前找 MIDL_INTERFACE（拿 IID）
            $from = [Math]::Max(0, $m.Index - 260)
            $head = $text.Substring($from, $m.Index - $from)
            $iidM = [regex]::Match($head, 'MIDL_INTERFACE\("([0-9A-Fa-f\-]+)"\)')
            $end = $text.IndexOf("};", $m.Index)
            $body = $text.Substring($m.Index, $end - $m.Index)
            $methods = @()
            foreach ($mm in [regex]::Matches($body, "virtual\s+([A-Za-z_][\w:]*)\s+STDMETHODCALLTYPE\s+([A-Za-z_]\w*)\s*\(")) {
                $methods += [pscustomobject]@{ Ret = $mm.Groups[1].Value; Name = $mm.Groups[2].Value }
            }
            return [pscustomobject]@{
                File = $f; Base = $m.Groups[1].Value
                Iid = $(if ($iidM.Success) { $iidM.Groups[1].Value } else { "" })
                Methods = $methods
            }
        }
    }
    throw "找不到接口 $Iface"
}

# 递归展开基类，返回 vtable 顺序（基类在前）
function Get-VTable([string]$Iface) {
    $all = @()
    $cur = $Iface
    while ($cur -and $cur -ne "IUnknown") {
        $info = Find-Interface $cur
        $all = $info.Methods + $all
        $cur = $info.Base
    }
    # IUnknown 占前 3 个槽（QueryInterface / AddRef / Release）
    return @("QueryInterface", "AddRef", "Release") + @($all | ForEach-Object { $_.Name })
}

$targets = @(
    "IDXGIFactory1", "IDXGIAdapter1", "IDXGIOutput1", "IDXGIResource",
    "IDXGIOutputDuplication", "ID3D11Device", "ID3D11DeviceContext", "ID3D11Texture2D"
)

foreach ($t in $targets) {
    $info = Find-Interface $t
    $vt = Get-VTable $t
    Write-Host ""
    Write-Host "=== $t   IID=$($info.Iid)   vtable 槽位数=$($vt.Count) ==="
    for ($i = 0; $i -lt $vt.Count; $i++) {
        $mark = if ($vt[$i] -in @("CopyResource", "Map", "Unmap", "CreateTexture2D", "GetImmediateContext",
                                   "AcquireNextFrame", "ReleaseFrame", "EnumAdapters1", "EnumOutputs",
                                   "DuplicateOutput", "GetDevice", "GetDesc", "GetDesc1", "CopySubresourceRegion")) { " <<<" } else { "" }
        Write-Host ("  [{0,2}] {1}{2}" -f $i, $vt[$i], $mark)
    }
}
