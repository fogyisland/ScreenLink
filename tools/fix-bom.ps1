# 修复 PowerShell 脚本的 UTF-8 BOM。
# PowerShell 5.1 用 ANSI(GBK) 读取无 BOM 的 UTF-8 脚本，导致中文字符乱码、
# 引号被破坏而报语法错误。本脚本为指定文件补上 BOM。
param([Parameter(Mandatory = $true)][string[]]$Path)

foreach ($p in $Path) {
    if (-not (Test-Path $p)) { Write-Host "跳过（不存在）: $p"; continue }
    $bytes = [System.IO.File]::ReadAllBytes($p)
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        Write-Host "已有 BOM: $p"
        continue
    }
    $bom = [byte[]](0xEF, 0xBB, 0xBF)
    $out = New-Object byte[] ($bom.Length + $bytes.Length)
    [Array]::Copy($bom, 0, $out, 0, $bom.Length)
    [Array]::Copy($bytes, 0, $out, $bom.Length, $bytes.Length)
    [System.IO.File]::WriteAllBytes($p, $out)
    Write-Host "已添加 BOM: $p"
}
