# 產出電腦維護工具 Mac 版：Apple 晶片（arm64）與 Intel（x64）各一個 zip（內含 .app），附 SHA-256。
# 輸出：dist\mac\PcMaintenance-Mac-<版本>-arm64.zip / -x64.zip
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$project = Join-Path $PSScriptRoot 'PcMaintenance.Mac\PcMaintenance.Mac.csproj'
$version = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.MacVersion | Where-Object { $_ } | Select-Object -First 1
$dist = Join-Path $root 'dist\mac'
$python = (Get-Command python -ErrorAction Stop).Source

dotnet test (Join-Path $root 'tests\PcMaintenance.Mac.Tests\PcMaintenance.Mac.Tests.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw "Mac 版測試沒有全過（$LASTEXITCODE）" }

foreach ($arch in 'arm64', 'x64') {
    $publish = Join-Path $root "artifacts\publish-mac-$arch"
    if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
    dotnet publish $project -c Release -r "osx-$arch" --self-contained true -p:UseAppHost=true -p:DebugType=none -o $publish
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish osx-$arch 失敗（$LASTEXITCODE）" }
    & $python -I (Join-Path $PSScriptRoot 'package_mac.py') $publish $arch $version $dist $root
    if ($LASTEXITCODE -ne 0) { throw "打包 osx-$arch 失敗（$LASTEXITCODE）" }
}
