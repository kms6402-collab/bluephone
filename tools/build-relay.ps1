# 파란전화기 중계 서버 빌드
#   .\tools\build-relay.ps1            → dist\relay\ 에 Windows · Linux 판을 만듦
# 버전은 relay\BluePhoneRelay.csproj 의 <Version> 한 곳에서만 읽는다.
# 결과물 (예전 버전은 지우지 않고 옆에 새 버전을 추가):
#   dist\relay\BluePhoneRelay v1.0.0.exe                         (Windows x64, 설치 없이 실행되는 단일 파일)
#   dist\relay\BluePhoneRelay v1.0.0 linux-x64.tar.gz            (Linux x64, install.sh · systemd 서비스 포함)
#   dist\relay\install-windows.ps1 · relay.example.json · README.md
param([string[]]$Targets = @('win-x64', 'linux-x64'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$proj = "$root\relay\BluePhoneRelay.csproj"
$icon = "$root\relay\assets\icon.ico"
if (-not (Test-Path $icon)) { Write-Host "아이콘이 없습니다: $icon  (tools\make-relay-icon.ps1 로 만들 수 있음) — 빌드를 멈춥니다." -ForegroundColor Red; exit 1 }

$ver = ([xml](Get-Content $proj -Raw -Encoding UTF8)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $ver) { Write-Host "relay\BluePhoneRelay.csproj 에서 <Version> 을 찾지 못했습니다." -ForegroundColor Red; exit 1 }
$out = "$root\dist\relay"
New-Item -ItemType Directory -Force $out | Out-Null
$tmp = "$root\relay\obj\publish"

foreach ($rid in $Targets) {
    $pub = "$tmp\$rid"
    if (Test-Path $pub) { Remove-Item -Recurse -Force $pub }
    dotnet publish $proj -c Release -r $rid --self-contained true -nologo -v q `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none -o $pub
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    if ($rid -like 'win-*') {
        $dest = Join-Path $out "BluePhoneRelay v$ver.exe"
        if ($rid -ne 'win-x64') { $dest = Join-Path $out "BluePhoneRelay v$ver $rid.exe" }
        Copy-Item "$pub\BluePhoneRelay.exe" $dest -Force
        Write-Host "완료: $dest"
    }
    else {
        # Linux: 실행 파일 + 설치 스크립트 + 서비스 + 설정 예시 + 설명서를 tar.gz 로
        $stage = "$tmp\stage-$rid\bluephone-relay"
        if (Test-Path "$tmp\stage-$rid") { Remove-Item -Recurse -Force "$tmp\stage-$rid" }
        New-Item -ItemType Directory -Force $stage | Out-Null
        Copy-Item "$pub\BluePhoneRelay" $stage
        Copy-Item "$root\relay\packaging\install.sh", "$root\relay\packaging\bluephone-relay.service", "$root\relay\relay.example.json", "$root\relay\README.md" $stage
        # 줄 끝을 LF 로 (Windows 에서 만들어도 Linux 에서 바로 실행되도록)
        foreach ($f in 'install.sh', 'bluephone-relay.service') {
            $t = [IO.File]::ReadAllText("$stage\$f") -replace "`r`n", "`n"
            [IO.File]::WriteAllText("$stage\$f", $t, [Text.UTF8Encoding]::new($false))
        }
        $dest = Join-Path $out "BluePhoneRelay v$ver $rid.tar.gz"
        tar -czf $dest -C "$tmp\stage-$rid" bluephone-relay
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        Write-Host "완료: $dest"
    }
}
Copy-Item "$root\relay\packaging\install-windows.ps1", "$root\relay\relay.example.json", "$root\relay\README.md" $out -Force

# 빌드 중 생긴 임시 파일만 정리 (결과물 · 예전 버전은 그대로)
Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
Write-Host "버전 $ver — $out"
