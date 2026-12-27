param([string]$ExePath, [string]$OutPrefix, [switch]$RunUiNew)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = if ($ExePath) { $ExePath } else { Join-Path $root 'AudioStream\bin\Debug\AudioStream.exe' }
$out = if ($OutPrefix) { $OutPrefix } else { Join-Path $PSScriptRoot '_layout' }
$dir = Join-Path $env:LOCALAPPDATA 'yiyiooo\AudioStream'
$players = Join-Path $dir 'players.json'
$settings = Join-Path $dir 'settings.json'
$bp = Join-Path $dir 'players.json.shotbak'
$bs = Join-Path $dir 'settings.json.shotbak'
$hadP = Test-Path $players
$hadS = Test-Path $settings
$proc = $null
$chrome = $null
$profile = Join-Path $env:TEMP ('astream-layout-' + [guid]::NewGuid().ToString('N'))
try {
    Get-Process AudioStream -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500
    if ($hadP) { Copy-Item $players $bp -Force }
    if ($hadS) { Copy-Item $settings $bs -Force }
    if (Test-Path $settings) { Remove-Item $settings -Force }
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    $json = @'
[
  {"ID":"11111111-1111-1111-1111-111111111111","SourceDeviceID":"{0.0.1.00000000}.{aaaaaaaa-0000-0000-0000-000000000001}","SourceDeviceName":"麦克风阵列 (Realtek(R) Audio)","IP":"192.168.31.80","PcName":"192.168.31.80","RemakeName":null,"Volume":0.0,"NetworkBufferMs":80,"Index":1,"Play":false,"Hidden":false,"Policy":"All","Targets":[{"DeviceID":"{0.0.0.00000000}.{aaaaaaaa-0000-0000-0000-0000000000aa}","DeviceName":"扬声器 (Realtek(R) Audio)","Priority":0}]},
  {"ID":"22222222-2222-2222-2222-222222222222","SourceDeviceID":"default-input","SourceDeviceName":"系统默认输入设备","IP":"","PcName":null,"RemakeName":null,"Volume":0.0,"NetworkBufferMs":null,"Index":2,"Play":false,"Hidden":false,"Policy":"All","Targets":[{"DeviceID":"{0.0.0.00000000}.{aaaaaaaa-0000-0000-0000-0000000000bb}","DeviceName":"Virtual Speakers (Virtual Speakers for AudioRelay)","Priority":0}]}
]
'@
    Set-Content -Path $players -Value $json -Encoding UTF8 -NoNewline
    $proc = Start-Process -FilePath $exe -PassThru
    $info = $null
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 250
        try { $info = Invoke-RestMethod 'http://127.0.0.1:12570/api/info' -TimeoutSec 2; break } catch { }
    }
    if (-not $info) { throw '应用未启动' }
    Write-Host ("被测版本：" + $info.Result.Version)
    $chrome = Start-Process -FilePath 'C:\Program Files\Google\Chrome\Application\chrome.exe' -ArgumentList @(
        '--headless=new','--disable-gpu','--remote-debugging-port=9235',
        "--user-data-dir=$profile",'--window-size=1366,1000','http://127.0.0.1:12570/'
    ) -PassThru
    $cdpOk = $false
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 250
        try { $null = Invoke-RestMethod 'http://127.0.0.1:9235/json/list' -TimeoutSec 2; $cdpOk = $true; break } catch { }
    }
    if (-not $cdpOk) { throw 'Chrome CDP 未就绪' }
    & node (Join-Path $PSScriptRoot '_layout_shot.js') 'http://127.0.0.1:9235' $out
    if ($LASTEXITCODE -ne 0) { throw ('截图脚本失败：' + $LASTEXITCODE) }
    if ($RunUiNew) {
        & node (Join-Path $PSScriptRoot '_ui_new.js') 'http://127.0.0.1:9235'
        if ($LASTEXITCODE -ne 0) { throw ('界面只读自检失败：' + $LASTEXITCODE) }
    }
} finally {
    if ($chrome -and -not $chrome.HasExited) { & taskkill /PID $chrome.Id /T /F 2>$null | Out-Null }
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    Get-Process AudioStream -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 400
    if ($hadP) { Copy-Item $bp $players -Force; Remove-Item $bp -Force -ErrorAction SilentlyContinue } else { Remove-Item $players -Force -ErrorAction SilentlyContinue }
    if ($hadS) { Copy-Item $bs $settings -Force; Remove-Item $bs -Force -ErrorAction SilentlyContinue } else { Remove-Item $settings -Force -ErrorAction SilentlyContinue }
    Remove-Item $profile -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host '已恢复原有配置并清理测试浏览器'
}
