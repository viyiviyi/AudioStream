param([string]$ExePath)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$exe = if ($ExePath) { $ExePath } else { Join-Path $root 'AudioStream\bin\Debug\AudioStream.exe' }
$dir = Join-Path $env:LOCALAPPDATA 'yiyiooo\AudioStream'
$players = Join-Path $dir 'players.json'
$settings = Join-Path $dir 'settings.json'
$bp = Join-Path $dir 'players.json.uibak'
$bs = Join-Path $dir 'settings.json.uibak'
$hadP = Test-Path $players
$hadS = Test-Path $settings
$proc = $null
$chrome = $null
$profile = Join-Path $env:TEMP ('astream-ui-' + [guid]::NewGuid().ToString('N'))
try {
    Get-Process AudioStream -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500
    if ($hadP) { Copy-Item $players $bp -Force }
    if ($hadS) { Copy-Item $settings $bs -Force }
    if (Test-Path $settings) { Remove-Item $settings -Force }
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    $json = @'
[
  {"ID":"11111111-1111-1111-1111-111111111111","SourceDeviceID":"{0.0.1.00000000}.{aaaaaaaa-0000-0000-0000-000000000001}","SourceDeviceName":"虚构网络来源","IP":"10.0.0.9","PcName":"10.0.0.9","RemakeName":null,"Volume":0.0,"NetworkBufferMs":80,"Index":1,"Play":false,"Hidden":false,"Policy":"All","Targets":[{"DeviceID":"{0.0.0.00000000}.{aaaaaaaa-0000-0000-0000-0000000000aa}","DeviceName":"虚构输出","Priority":0}]},
  {"ID":"22222222-2222-2222-2222-222222222222","SourceDeviceID":"default-input","SourceDeviceName":"系统默认输入设备","IP":"","PcName":null,"RemakeName":null,"Volume":0.0,"NetworkBufferMs":null,"Index":2,"Play":false,"Hidden":false,"Policy":"All","Targets":[{"DeviceID":"{0.0.0.00000000}.{aaaaaaaa-0000-0000-0000-0000000000bb}","DeviceName":"虚构输出2","Priority":0}]}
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
        '--headless=new','--disable-gpu','--remote-debugging-port=9234',
        "--user-data-dir=$profile",'--window-size=1366,1000','http://127.0.0.1:12570/'
    ) -PassThru
    $cdpOk = $false
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 250
        try { $null = Invoke-RestMethod 'http://127.0.0.1:9234/json/list' -TimeoutSec 2; $cdpOk = $true; break } catch { }
    }
    if (-not $cdpOk) { throw 'Chrome CDP 未就绪' }
    & node (Join-Path $PSScriptRoot '_ui_task_buffer.js') 'http://127.0.0.1:9234'
    $code = $LASTEXITCODE
    if ($code -ne 0) { exit $code }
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
