# 파란전화기 중계 서버 빌드
#   .\tools\build-relay.ps1            → dist\relay\ 에 Windows · Linux 판을 만듦
# 버전은 relay\Directory.Build.props 의 <Version> 한 곳에서만 읽는다.
# 결과물 (예전 버전은 지우지 않고 옆에 새 버전을 추가):
#   dist\relay\BluePhoneRelay v1.1.0.exe                   Windows 창 프로그램 (설치 없이 실행, .NET Framework 4.8 — Windows 10/11 기본)
#   dist\relay\BluePhoneRelay v1.1.0 linux-x64.tar.gz      Linux (install.sh · systemd 서비스 포함)
#   dist\relay\BluePhoneRelay v1.1.0 linux-x64             Linux 실행 파일만 (자동 업데이트용)
#   dist\relay\install-windows.ps1 · relay.example.json · README.md
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$icon = "$root\relay\assets\icon.ico"
if (-not (Test-Path $icon)) { Write-Host "아이콘이 없습니다: $icon  (tools\make-relay-icon.ps1 로 만들 수 있음) — 빌드를 멈춥니다." -ForegroundColor Red; exit 1 }

$ver = ([xml](Get-Content "$root\relay\Directory.Build.props" -Raw -Encoding UTF8)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $ver) { Write-Host "relay\Directory.Build.props 에서 <Version> 을 찾지 못했습니다." -ForegroundColor Red; exit 1 }
$out = "$root\dist\relay"
New-Item -ItemType Directory -Force $out | Out-Null
$tmp = "$root\relay\obj\publish"
if (Test-Path $tmp) { Remove-Item -Recurse -Force $tmp }

# ── Windows 창 프로그램 ──
dotnet build "$root\relay\win\BluePhoneRelay.Win.csproj" -c Release -nologo -v q -o "$tmp\win"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$winExe = Join-Path $out "BluePhoneRelay v$ver.exe"
Copy-Item "$tmp\win\BluePhoneRelay.exe" $winExe -Force
Write-Host "완료: $winExe"

# ── Linux (콘솔 · systemd) ──
$rid = 'linux-x64'
$pub = "$tmp\$rid"
dotnet publish "$root\relay\BluePhoneRelay.csproj" -c Release -r $rid --self-contained true -nologo -v q `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -o $pub
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$stage = "$tmp\stage-$rid\bluephone-relay"
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item "$pub\BluePhoneRelay" $stage
Copy-Item "$root\relay\packaging\install.sh", "$root\relay\packaging\bluephone-relay.service", "$root\relay\relay.example.json", "$root\relay\README.md" $stage
# 줄 끝을 LF 로 (Windows 에서 만들어도 Linux 에서 바로 실행되도록)
foreach ($f in 'install.sh', 'bluephone-relay.service') {
    $t = [IO.File]::ReadAllText("$stage\$f") -replace "`r`n", "`n"
    [IO.File]::WriteAllText("$stage\$f", $t, [Text.UTF8Encoding]::new($false))
}
$tar = Join-Path $out "BluePhoneRelay v$ver $rid.tar.gz"
tar -czf $tar -C "$tmp\stage-$rid" bluephone-relay
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Copy-Item "$pub\BluePhoneRelay" (Join-Path $out "BluePhoneRelay v$ver $rid") -Force
Write-Host "완료: $tar"

Copy-Item "$root\relay\packaging\install-windows.ps1", "$root\relay\relay.example.json", "$root\relay\README.md" $out -Force

# 빌드 중 생긴 임시 파일만 정리 (결과물 · 예전 버전은 그대로)
Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
Write-Host "버전 $ver — $out"
