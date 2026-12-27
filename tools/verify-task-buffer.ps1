# 验证「每条接收任务独立设置网络缓冲」的接口、落盘与重启后保持。
#
# 全程用虚构设备号，不会真的去连来源或开声卡；测试前后备份并恢复 players.json 与 settings.json。
# 用法：powershell -ExecutionPolicy Bypass -File tools\verify-task-buffer.ps1 [-ExePath ...]

param(
    [string]$ExePath
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $ExePath) { $ExePath = Join-Path $root 'AudioStream\bin\Debug\AudioStream.exe' }

$configDir = Join-Path $env:LOCALAPPDATA 'yiyiooo\AudioStream'
$playersPath = Join-Path $configDir 'players.json'
$settingsPath = Join-Path $configDir 'settings.json'
$playersBackup = Join-Path $configDir 'players.json.verify-task-buffer-backup'
$settingsBackup = Join-Path $configDir 'settings.json.verify-task-buffer-backup'
$httpBase = 'http://127.0.0.1:12570'
$sourceId = '{0.0.0.00000000}.{bbbbbbbb-0000-0000-0000-000000000001}'
$sourceName = '虚构缓冲测试来源'
$targetId = '{0.0.0.00000000}.{bbbbbbbb-0000-0000-0000-000000000002}'
$targetName = '虚构缓冲测试目标'
$script:failed = 0
$script:checks = 0

function Write-Check([string]$name, [bool]$ok, [string]$detail) {
    $script:checks++
    if ($ok) { Write-Host ("[通过] " + $name) }
    else { $script:failed++; Write-Host ("[失败] " + $name + "  -> " + $detail) -ForegroundColor Red }
}

function Stop-Agent {
    Get-Process AudioStream -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 400
}

function Start-Agent {
    $proc = Start-Process -FilePath $ExePath -PassThru
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 250
        try {
            $null = Invoke-RestMethod "$httpBase/api/info" -TimeoutSec 2
            return $proc
        } catch { }
    }
    throw '配置界面没有起来，拿不到 /api/info'
}

function Get-Players {
    $reply = Invoke-RestMethod "$httpBase/api/players" -TimeoutSec 5
    return @($reply.Result)
}

function Send-Json([string]$url, $body) {
    $json = $body | ConvertTo-Json -Depth 8
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
    return Invoke-RestMethod $url -Method Post -ContentType 'application/json; charset=utf-8' -Body $bytes -TimeoutSec 10
}

function New-Body($networkBuffer, [switch]$OmitNetworkBuffer) {
    $body = [ordered]@{
        IP               = '10.0.0.9'
        SourceDeviceID   = $sourceId
        SourceDeviceName = $sourceName
        Policy           = 'All'
        Targets          = @([ordered]@{ DeviceID = $targetId; DeviceName = $targetName })
    }
    if (-not $OmitNetworkBuffer) { $body['NetworkBufferMs'] = $networkBuffer }
    return $body
}

if (-not (Test-Path $ExePath)) {
    Write-Host "找不到可执行文件：$ExePath" -ForegroundColor Red
    exit 1
}
Write-Host "被测程序：$ExePath"

$runKey = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
$runBefore = $null
try { $runBefore = (Get-ItemProperty -Path $runKey -Name 'AudioStream.exe' -ErrorAction SilentlyContinue).'AudioStream.exe' } catch { }

$proc = $null
$hadPlayers = Test-Path $playersPath
$hadSettings = Test-Path $settingsPath
Stop-Agent
if ($hadPlayers) { Copy-Item $playersPath $playersBackup -Force }
if ($hadSettings) { Copy-Item $settingsPath $settingsBackup -Force }
if (-not (Test-Path $configDir)) { New-Item -ItemType Directory -Path $configDir -Force | Out-Null }
Set-Content -Path $playersPath -Value '[]' -Encoding utf8 -NoNewline

try {
    $proc = Start-Agent
    $globalBefore = Invoke-RestMethod "$httpBase/api/buffer" -TimeoutSec 5
    $settingsBefore = if (Test-Path $settingsPath) { Get-Content $settingsPath -Raw } else { '' }

    # 1. 创建带独立缓冲的任务
    $reply = Send-Json "$httpBase/api/players" (New-Body 80)
    Write-Check '创建带独立缓冲(80ms)成功' (([bool]$reply.Success) -and ($reply.Result.NetworkBufferMs -eq 80)) ("Success=" + $reply.Success + " NetworkBufferMs=" + $reply.Result.NetworkBufferMs)
    $id = $reply.Result.ID

    $players = @(Get-Players)
    Write-Check '列表返回独立缓冲 80ms' (($players.Count -eq 1) -and ($players[0].NetworkBufferMs -eq 80)) ("条数=" + $players.Count + " 值=" + $players[0].NetworkBufferMs)

    $stored = @(Get-Content $playersPath -Raw -Encoding UTF8 | ConvertFrom-Json)
    Write-Check '独立缓冲已写入 players.json' (($stored.Count -eq 1) -and ($stored[0].NetworkBufferMs -eq 80)) ("配置值=" + $stored[0].NetworkBufferMs)

    $globalAfter = Invoke-RestMethod "$httpBase/api/buffer" -TimeoutSec 5
    $settingsAfter = if (Test-Path $settingsPath) { Get-Content $settingsPath -Raw } else { '' }
    Write-Check '设置任务缓冲不改全局默认与 settings.json' (($globalAfter.Result.NetworkBufferMs -eq $globalBefore.Result.NetworkBufferMs) -and ($settingsAfter -eq $settingsBefore)) ("全局前=" + $globalBefore.Result.NetworkBufferMs + " 后=" + $globalAfter.Result.NetworkBufferMs)

    # 2. 旧式更新请求没带该字段：保持 80ms，不被顺手清掉
    $reply = Send-Json "$httpBase/api/players/update?id=$id" (New-Body $null -OmitNetworkBuffer)
    $p = @(Get-Players | Where-Object { $_.ID -eq $id })
    Write-Check '更新请求省略字段时保留原有独立缓冲' (($p.Count -eq 1) -and ($p[0].NetworkBufferMs -eq 80)) ("值=" + $p[0].NetworkBufferMs)

    # 3. 明确改值
    $reply = Send-Json "$httpBase/api/players/update?id=$id" (New-Body 120)
    $p = @(Get-Players | Where-Object { $_.ID -eq $id })
    Write-Check '编辑可把独立缓冲改成 120ms' (([bool]$reply.Success) -and ($p.Count -eq 1) -and ($p[0].NetworkBufferMs -eq 120)) ("值=" + $p[0].NetworkBufferMs + " Message=" + $reply.Message)

    # 4. 重启后仍保留
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    Stop-Agent
    $proc = Start-Agent
    $p = @(Get-Players | Where-Object { $_.ID -eq $id })
    Write-Check '重启程序后独立缓冲仍为 120ms' (($p.Count -eq 1) -and ($p[0].NetworkBufferMs -eq 120)) ("值=" + $(if ($p.Count -eq 1) { $p[0].NetworkBufferMs } else { '<没找到>' }))

    # 5. 显式 null 清除覆盖，跟随全局默认
    $reply = Send-Json "$httpBase/api/players/update?id=$id" (New-Body $null)
    $p = @(Get-Players | Where-Object { $_.ID -eq $id })
    Write-Check '显式传 null 清除独立缓冲（跟随全局默认）' (([bool]$reply.Success) -and ($p.Count -eq 1) -and ($null -eq $p[0].NetworkBufferMs)) ("值=[" + $p[0].NetworkBufferMs + "]")

    # 6. 越界与非法值拒绝
    $count = @(Get-Players).Count
    $reply = Send-Json "$httpBase/api/players" (New-Body 501)
    Write-Check '创建 501ms 被拒绝并给出中文原因' ((-not [bool]$reply.Success) -and ($reply.Message -match '0 到 500')) ("Success=" + $reply.Success + " Message=" + $reply.Message)
    $reply = Send-Json "$httpBase/api/players" (New-Body -1)
    Write-Check '创建 -1ms 被拒绝并给出中文原因' ((-not [bool]$reply.Success) -and ($reply.Message -match '0 到 500')) ("Success=" + $reply.Success + " Message=" + $reply.Message)
    Write-Check '被拒绝的创建没有留下记录' (@(Get-Players).Count -eq $count) ("前=" + $count + " 后=" + @(Get-Players).Count)
    $reply = Send-Json "$httpBase/api/players/update?id=$id" (New-Body 999)
    Write-Check '更新越界值被拒绝' ((-not [bool]$reply.Success) -and ($reply.Message -match '0 到 500')) ("Success=" + $reply.Success + " Message=" + $reply.Message)
    $p = @(Get-Players | Where-Object { $_.ID -eq $id })
    Write-Check '被拒绝的更新不改动原值' ($p.Count -eq 1 -and $null -eq $p[0].NetworkBufferMs) ("值=[" + $p[0].NetworkBufferMs + "]")

    # 7. 边界值 0 与 500 合法
    $reply = Send-Json "$httpBase/api/players/update?id=$id" (New-Body 0)
    $p = @(Get-Players | Where-Object { $_.ID -eq $id })
    Write-Check '缓冲 0ms 合法' (([bool]$reply.Success) -and ($p.Count -eq 1) -and ($p[0].NetworkBufferMs -eq 0)) ("值=" + $p[0].NetworkBufferMs + " Message=" + $reply.Message)
    $reply = Send-Json "$httpBase/api/players/update?id=$id" (New-Body 500)
    $p = @(Get-Players | Where-Object { $_.ID -eq $id })
    Write-Check '缓冲 500ms 合法' (([bool]$reply.Success) -and ($p.Count -eq 1) -and ($p[0].NetworkBufferMs -eq 500)) ("值=" + $p[0].NetworkBufferMs + " Message=" + $reply.Message)

    # 8. 留空创建 = 跟随全局默认
    $reply = Send-Json "$httpBase/api/players" (New-Body $null)
    Write-Check '留空创建的任务不带独立缓冲（跟随默认）' (([bool]$reply.Success) -and ($null -eq $reply.Result.NetworkBufferMs)) ("值=[" + $reply.Result.NetworkBufferMs + "]")

    # 9. 两条任务各自独立
    $reply = Send-Json "$httpBase/api/players" (New-Body 60)
    Start-Sleep -Milliseconds 200
    $players = @(Get-Players)
    $task0 = @($players | Where-Object { $_.ID -eq $id })[0]
    $task60 = @($players | Where-Object { $_.NetworkBufferMs -eq 60 })
    Write-Check '同一时刻不同任务可持有不同缓冲（500 与 60）互不影响' (($task0.NetworkBufferMs -eq 500) -and ($task60.Count -eq 1)) ("任务1=" + $task0.NetworkBufferMs + " 任务2数量=" + $task60.Count)

    # 10. 老 add_player 接口不带覆盖，保持跟随默认
    $legacyUrl = "$httpBase/api/add_player?s_device=$sourceId&t_device=$targetId&ip=10.0.0.10&s_device_name=$sourceName&t_device_name=$targetName"
    $reply = Invoke-RestMethod $legacyUrl -Method Post -TimeoutSec 10
    Write-Check '老 add_player 创建的任务缓冲为空（跟随全局默认）' (($null -ne $reply.Result) -and ($null -eq $reply.Result.NetworkBufferMs)) ("值=[" + $reply.Result.NetworkBufferMs + "]")

    $globalEnd = Invoke-RestMethod "$httpBase/api/buffer" -TimeoutSec 5
    Write-Check '全局缓冲设置全程未被单任务设置改动' ($globalEnd.Result.NetworkBufferMs -eq $globalBefore.Result.NetworkBufferMs) ("前=" + $globalBefore.Result.NetworkBufferMs + " 后=" + $globalEnd.Result.NetworkBufferMs)
}
finally {
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    Stop-Agent
    if ($hadPlayers) { Copy-Item $playersBackup $playersPath -Force; Remove-Item $playersBackup -Force -ErrorAction SilentlyContinue }
    else { Remove-Item $playersPath -Force -ErrorAction SilentlyContinue }
    if ($hadSettings) { Copy-Item $settingsBackup $settingsPath -Force; Remove-Item $settingsBackup -Force -ErrorAction SilentlyContinue }
    else { Remove-Item $settingsPath -Force -ErrorAction SilentlyContinue }
    Write-Host '已恢复原有播放列表与缓冲设置文件'
    try {
        $runNow = (Get-ItemProperty -Path $runKey -Name 'AudioStream.exe' -ErrorAction SilentlyContinue).'AudioStream.exe'
        if ($runNow -and $runNow -ne $runBefore -and $runNow -eq $ExePath) {
            Remove-ItemProperty -Path $runKey -Name 'AudioStream.exe' -ErrorAction SilentlyContinue
            Write-Host '已清理测试期间写入的开机自启项'
        }
    } catch { }
}

Write-Host ""
if ($script:failed -eq 0) { Write-Host ("全部通过（{0} 项）" -f $script:checks) -ForegroundColor Green }
else { Write-Host ("{0}/{1} 项失败" -f $script:failed, $script:checks) -ForegroundColor Red; exit 1 }
