# 缓冲设置接口与持久化验证（开发期用）：临时停掉正在运行的实例，用指定构建起一个测试实例，
# 备份并最终还原配置与原实例。
param(
    [string]$ExePath,
    [string]$OriginalExe = 'C:\apps\AudioStream\AudioStream.exe'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $ExePath) { $ExePath = Join-Path $root 'AudioStream\bin\Debug\AudioStream.exe' }
$cfg = Join-Path $env:LOCALAPPDATA 'yiyiooo\AudioStream'
$http = 'http://127.0.0.1:12570'
$hadSettings = Test-Path (Join-Path $cfg 'settings.json')
$settingsBak = Join-Path $cfg 'settings.json.bufprobe-bak'
$playersBak = Join-Path $cfg 'players.json.bufprobe-bak'
$running = Get-Process AudioStream -ErrorAction SilentlyContinue
$hadOriginal = ($running | Where-Object { $_.Path -eq $OriginalExe }).Count -gt 0

try {
    Get-Process AudioStream -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
    if (Test-Path (Join-Path $cfg 'settings.json')) { Move-Item (Join-Path $cfg 'settings.json') $settingsBak -Force }
    if (Test-Path (Join-Path $cfg 'players.json')) { Copy-Item (Join-Path $cfg 'players.json') $playersBak -Force }

    Start-Process -FilePath $ExePath | Out-Null
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 250
        try { Invoke-RestMethod "$http/api/info" -TimeoutSec 2 | Out-Null; break } catch { }
    }
    $ver = (Invoke-RestMethod "$http/api/info" -TimeoutSec 5).Result.Version
    $got = (Invoke-RestMethod "$http/api/buffer" -TimeoutSec 5).Result
    Write-Output ("GET 默认：本机 {0}ms 网络 {1}ms 范围 {2}~{3}ms 文件 {4} version={5}" -f $got.LocalBufferMs, $got.NetworkBufferMs, $got.MinMs, $got.MaxMs, $got.File, $ver)

    try {
        $bad = Invoke-RestMethod "$http/api/buffer" -Method Post -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes('{"LocalBufferMs":-1,"NetworkBufferMs":35}')) -TimeoutSec 5
        Write-Output ("非法值：Success={0} Message={1}" -f $bad.Success, $bad.Message)
    } catch { Write-Output ("非法值请求异常：" + $_.Exception.Message) }

    $before = (Invoke-RestMethod "$http/api/play-status" -TimeoutSec 5).Result
    if ($before) { Write-Output ("重启前 Attempts=" + $before.Attempts + " State=" + $before.State) }
    $ok = Invoke-RestMethod "$http/api/buffer" -Method Post -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes('{"LocalBufferMs":20,"NetworkBufferMs":40}')) -TimeoutSec 10
    Write-Output ("保存：Success={0} 本机={1}ms 网络={2}ms" -f $ok.Success, $ok.Result.LocalBufferMs, $ok.Result.NetworkBufferMs)
    Write-Output ("落盘：" + ((Get-Content (Join-Path $cfg 'settings.json') -Raw) -replace '\s+', ' '))
    $got2 = (Invoke-RestMethod "$http/api/buffer" -TimeoutSec 5).Result
    Write-Output ("GET 再读：本机 {0}ms 网络 {1}ms" -f $got2.LocalBufferMs, $got2.NetworkBufferMs)
    $after = (Invoke-RestMethod "$http/api/play-status" -TimeoutSec 5).Result
    if ($after) { Write-Output ("重启后 Attempts=" + $after.Attempts + " State=" + $after.State) }
    $logs = (Invoke-RestMethod "$http/api/logs?lines=30" -TimeoutSec 5).Result.Lines
    $hit = $logs | Where-Object { $_ -match '播放缓冲设置已更新' } | Select-Object -First 1
    Write-Output ("日志确认：" + $hit)
}
finally {
    Get-Process AudioStream -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500
    if (Test-Path $playersBak) { Copy-Item $playersBak (Join-Path $cfg 'players.json') -Force; Remove-Item $playersBak -Force }
    if (Test-Path $settingsBak) { Move-Item $settingsBak (Join-Path $cfg 'settings.json') -Force }
    elseif (-not $hadSettings -and (Test-Path (Join-Path $cfg 'settings.json'))) { Remove-Item (Join-Path $cfg 'settings.json') -Force }
    if ($hadOriginal -and (Test-Path $OriginalExe)) { Start-Process -FilePath $OriginalExe | Out-Null }
}
