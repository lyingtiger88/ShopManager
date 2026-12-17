$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $repoRoot "artifacts\ShopManager"

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

dotnet publish (Join-Path $PSScriptRoot "ShopManager.Desktop\ShopManager.Desktop.csproj") --configuration Release --runtime win-x64 --self-contained true -p:PublishSingleFile=false -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "WPF desktop publish failed." }

$serverDir = Join-Path $publishDir "server"
New-Item -ItemType Directory -Path $serverDir -Force | Out-Null
dotnet publish (Join-Path $PSScriptRoot "ShopManager.Server\ShopManager.Server.csproj") --configuration Release --runtime win-x64 --self-contained true -p:PublishSingleFile=false -o $serverDir
if ($LASTEXITCODE -ne 0) { throw ".NET server publish failed." }

$desktopExe = Join-Path $publishDir "ShopManager.exe"
$serverExe = Join-Path $serverDir "ShopManager.Server.exe"
$catalog = Join-Path $publishDir "device_catalog.json"
if (!(Test-Path $desktopExe)) { throw "Published ShopManager.exe was not found." }
if (!(Test-Path $serverExe)) { throw "Published ShopManager.Server.exe was not found." }
if (!(Test-Path $catalog)) { throw "Device model catalog was not included in the Windows package." }
Write-Host "Self-contained x64 package is ready: $publishDir"
