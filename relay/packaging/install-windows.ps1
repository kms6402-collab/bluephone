# 파란전화기 중계 서버 설치 (Windows)
#   관리자 PowerShell 에서:  .\install-windows.ps1 [-Port 9650] [-Exe "BluePhoneRelay v1.0.0.exe"]
# - C:\ProgramData\BluePhoneRelay 에 복사하고, 컴퓨터가 켜지면 자동으로 시작하는 예약 작업(SYSTEM)으로 등록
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
& $target --config $cfg --port $Port --init | Out-Null   # 설정 파일 저장 (키가 없으면 새로 만듦)
# 설정 파일은 관리자 · SYSTEM 만 읽도록
icacls $cfg /inheritance:r /grant:r "*S-1-5-32-544:F" "*S-1-5-18:F" | Out-Null

$action = New-ScheduledTaskAction -Execute $target -Argument "--config `"$cfg`"" -WorkingDirectory $dir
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
& $target --config $cfg --health
if ($LASTEXITCODE -ne 0) { Write-Host "※ 아직 시작 중이거나 문제가 있습니다. 작업 스케줄러의 'BluePhoneRelay' 를 확인해 주세요." -ForegroundColor Yellow }
if ($newKey) {
    $key = (Get-Content $cfg -Raw -Encoding UTF8 | ConvertFrom-Json).key
    Write-Host ""
    Write-Host "★ 접속 키 (파란전화기 설정 › 중계 서버에 넣으세요):" -ForegroundColor Cyan
    Write-Host "   $key"
}
Write-Host ""
Write-Host "제거: Unregister-ScheduledTask BluePhoneRelay -Confirm:`$false; Remove-NetFirewallRule -DisplayName '파란전화기 중계 서버'; Remove-Item -Recurse '$dir'"
