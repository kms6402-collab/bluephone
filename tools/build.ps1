# 파란전화기 빌드: src 를 Release 로 빌드한 뒤 dist\파란전화기 v버전.exe 로 복사
# 버전은 src\BluePhone.csproj 의 <Version> 한 곳에서만 읽는다. 예전 버전 exe 는 지우지 않고 옆에 새 버전을 추가한다.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$proj = "$root\src\BluePhone.csproj"
if (-not (Test-Path "$root\src\app.ico")) { Write-Host "아이콘이 없습니다: src\app.ico  (tools\make-icon.ps1 로 만들 수 있음) — 빌드를 멈춥니다." -ForegroundColor Red; exit 1 }
$ver = ([xml](Get-Content $proj -Raw -Encoding UTF8)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $ver) { Write-Host "src\BluePhone.csproj 에서 <Version> 을 찾지 못했습니다." -ForegroundColor Red; exit 1 }

dotnet build $proj -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
New-Item -ItemType Directory -Force "$root\dist" | Out-Null
$dest = "$root\dist\파란전화기 v$ver.exe"
Copy-Item "$root\src\bin\Release\net48\BluePhone.exe" $dest -Force
Write-Host "완료: $dest"
