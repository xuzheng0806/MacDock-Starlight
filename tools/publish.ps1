# 发布 MacDock Phase 1 到 dist\（框架依赖，需要系统已装 .NET 8 Desktop Runtime + WebView2 Runtime）
param(
    [string]$Dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe",
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Dotnet)) { $Dotnet = 'dotnet' }
$root = Split-Path -Parent $PSScriptRoot

& $Dotnet publish (Join-Path $root 'MacDock.csproj') -c $Configuration -o (Join-Path $root 'dist') --nologo -v minimal
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 可选：一并发布测试底窗（仅测试用，不进入运行时依赖）
$testProj = Join-Path $root 'tools\MacDockClickTarget\MacDockClickTarget.csproj'
if (Test-Path $testProj) {
    & $Dotnet publish $testProj -c $Configuration -o (Join-Path $root 'tools\MacDockClickTarget\dist') --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
Write-Output 'publish done.'
