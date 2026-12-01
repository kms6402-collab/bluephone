# 파란전화기 중계 서버 — 창 없이 서비스처럼 설치 (Windows 서버용)
#   보통은 BluePhoneRelay.exe 를 실행해 창에서 쓰면 됩니다 (포트 · 키 · 허용 기능 · 자동 시작).
#   로그인하지 않아도 컴퓨터가 켜지면 돌아야 하는 서버라면 관리자 PowerShell 에서:
#     .\install-windows.ps1 [-Port 9650] [-Exe "BluePhoneRelay v1.1.0.exe"]
# - C:\ProgramData\BluePhoneRelay 에 복사하고, 컴퓨터가 켜지면 창 없이 시작하는 예약 작업(SYSTEM)으로 등록
# - 문제가 생겨 멈추면 1분마다 다시 시작
# - Windows 방화벽에서 포트를 열어 줌
# - 기록(로그)은 남기지 않음
param(
    [int]$Port = 9650,
    [string]$Exe
)
$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host "관리자 권한으로 PowerShell 을 열고 다시 실행해 주세요." -ForegroundColor Red; exit 1
}
if (-not $Exe) {
    $Exe = Get-ChildItem $PSScriptRoot -Filter "BluePhoneRelay*.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $Exe -or -not (Test-Path $Exe)) { Write-Host "BluePhoneRelay 실행 파일을 찾을 수 없습니다 (-Exe 로 지정)." -ForegroundColor Red; exit 1 }

$dir = "$env:ProgramData\BluePhoneRelay"
$target = Join-Path $dir "BluePhoneRelay.exe"
$cfg = Join-Path $dir "relay.json"
New-Item -ItemType Directory -Force $dir | Out-Null

# 실행 중이면 멈추고 교체
Stop-ScheduledTask -TaskName "BluePhoneRelay" -ErrorAction SilentlyContinue
Get-Process BluePhoneRelay -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target } | Stop-Process -Force
Start-Sleep 1
Copy-Item $Exe $target -Force

$newKey = -not (Test-Path $cfg)
# 설정 파일 저장 (키가 없으면 새로 만듦). 창 프로그램이라 끝날 때까지 기다림
Start-Process $target -ArgumentList "--config `"$cfg`" --port $Port --init" -Wait
# 설정 파일은 관리자 · SYSTEM 만 읽도록
icacls $cfg /inheritance:r /grant:r "*S-1-5-32-544:F" "*S-1-5-18:F" | Out-Null

$action = New-ScheduledTaskAction -Execute $target -Argument "--config `"$cfg`" --headless" -WorkingDirectory $dir
$trigger = New-ScheduledTaskTrigger -AtStartup
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero)
$principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName "BluePhoneRelay" -Action $action -Trigger $trigger -Settings $settings -Principal $principal `
    -Description "파란전화기 중계 서버 (포트 $Port)" -Force | Out-Null

Get-NetFirewallRule -DisplayName "파란전화기 중계 서버" -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName "파란전화기 중계 서버" -Direction Inbound -Protocol TCP -LocalPort $Port -Action Allow -Program $target | Out-Null

Start-ScheduledTask -TaskName "BluePhoneRelay"
Start-Sleep 2
Write-Host "설치 완료: $dir (포트 $Port)" -ForegroundColor Green
$ok = $false
try { $h = Invoke-WebRequest "http://127.0.0.1:$Port/health" -UseBasicParsing -TimeoutSec 5; Write-Host $h.Content; $ok = $h.StatusCode -eq 200 } catch { }
if (-not $ok) { Write-Host "※ 아직 시작 중이거나 문제가 있습니다. 작업 스케줄러의 'BluePhoneRelay' 를 확인해 주세요." -ForegroundColor Yellow }
if ($newKey) {
    $key = (Get-Content $cfg -Raw -Encoding UTF8 | ConvertFrom-Json).key
    Write-Host ""
    Write-Host "★ 접속 키 (파란전화기 설정 › 중계 서버에 넣으세요):" -ForegroundColor Cyan
    Write-Host "   $key"
}
Write-Host ""
Write-Host "허용할 기능 (쪽지 · 대화 · 파일 전송) · 자동 업데이트는 $cfg 의 allowNotes · allowChat · allowFiles · autoUpdate 로 바꿀 수 있습니다 (바꾼 뒤 작업 다시 시작)."
Write-Host "제거: Unregister-ScheduledTask BluePhoneRelay -Confirm:`$false; Remove-NetFirewallRule -DisplayName '파란전화기 중계 서버'; Remove-Item -Recurse '$dir'"
