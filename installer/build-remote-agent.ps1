# 遠端協助被控端安裝程式：測試 → 發佈被控端視窗程式（自帶 .NET 的單一 exe）→ 用 Inno Setup 產生安裝檔與 SHA-256。
#   輸出 dist\PcMaintenance-RemoteAgent-Setup-<版本>.exe，版本號在 src\PcMaintenance.Remote.AgentApp 的 csproj。
# 用法：pwsh -File installer\build-remote-agent.ps1 [-Iscc "C:\Program Files\Inno Setup 7\ISCC.exe"]
param([string]$Iscc)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root 'artifacts\publish-remote-agent'
$dist = Join-Path $root 'dist'
$project = Join-Path $root 'src\PcMaintenance.Remote.AgentApp\PcMaintenance.Remote.AgentApp.csproj'
$version = @(([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ })[0]
if (-not $version) { throw '在被控端 csproj 找不到 Version' }

if (-not $Iscc) {
  $Iscc = @('Inno Setup 7', 'Inno Setup 6') |
    ForEach-Object { Join-Path $env:ProgramFiles "$_\ISCC.exe"; Join-Path ${env:ProgramFiles(x86)} "$_\ISCC.exe" } |
    Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $Iscc -or -not (Test-Path $Iscc)) { throw '找不到 Inno Setup 的 ISCC.exe，請用 -Iscc 指定' }

foreach ($tests in 'tests\PcMaintenance.Remote.Core.Tests', 'tests\PcMaintenance.Remote.Agent.Tests') {
  dotnet test (Join-Path $root $tests) -c Release --nologo
  if ($LASTEXITCODE) { throw "測試沒有全部通過（$tests），停止打包" }
}

if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=embedded -o $publish --nologo
if ($LASTEXITCODE) { throw '發佈失敗（被控端）' }

# 無人值守系統服務主機，發佈到 service\ 子資料夾（避免和被控端的原生檔混在一起）。
$svcProject = Join-Path $root 'src\PcMaintenance.Remote.AgentSvc\PcMaintenance.Remote.AgentSvc.csproj'
$svcPublish = Join-Path $publish 'service'
dotnet publish $svcProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=embedded -o $svcPublish --nologo
if ($LASTEXITCODE) { throw '發佈失敗（被控端服務）' }

& $Iscc "/DPublishDir=$publish" "/DAppVersion=$version" "/O$dist" (Join-Path $PSScriptRoot 'remote-agent.iss')
if ($LASTEXITCODE) { throw '安裝檔編譯失敗（被控端）' }

$setup = Join-Path $dist "PcMaintenance-RemoteAgent-Setup-$version.exe"
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash
"$hash  $(Split-Path -Leaf $setup)" | Set-Content "$setup.sha256" -Encoding ascii
'安裝檔：{0}（{1:N1} MB）' -f $setup, ((Get-Item $setup).Length / 1MB)
"SHA-256：$hash"
