<#
.SYNOPSIS
    编译 PeakCompanion 并打包为可直接上传 Thunderstore 或导入 r2modman / Gale 的标准 Mod 压缩包（.zip）。
.EXAMPLE
    .\scripts\pack-thunderstore.ps1
    .\scripts\pack-thunderstore.ps1 -Author "Unnori" -PeakGameDir "E:\Steam\steamapps\common\PEAK" -BepInExCoreDir "E:\Mods\PEAK\profiles\Default\BepInEx\core"
#>
param(
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",

    [string]$Author = "Unnori",

    [string]$PeakGameDir = "",

    [string]$BepInExCoreDir = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "PeakCompanion.csproj"
$tsDir = Join-Path $repoRoot "thunderstore"
$manifestPath = Join-Path $tsDir "manifest.json"

Write-Host "1/3 编译 PeakCompanion ($Configuration)..." -ForegroundColor Cyan
$buildArgs = @("build", $csproj, "-c", $Configuration, "--no-incremental")
if (-not [string]::IsNullOrWhiteSpace($PeakGameDir)) {
    $buildArgs += "-p:PeakGameDir=$PeakGameDir"
}
if (-not [string]::IsNullOrWhiteSpace($BepInExCoreDir)) {
    $buildArgs += "-p:BepInExCoreDir=$BepInExCoreDir"
}
& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build 失败（退出码 $LASTEXITCODE）"
}

$dllPath = Join-Path $repoRoot "bin\$Configuration\netstandard2.1\PeakCompanion.dll"
if (-not (Test-Path $dllPath)) {
    throw "未找到编译产物：$dllPath"
}

$manifest = Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$modName = $manifest.name
$version = $manifest.version_number

$distDir = Join-Path $repoRoot "dist"
$stageDir = Join-Path $distDir "thunderstore_stage"
$zipPath = Join-Path $distDir "$Author-$modName-$version.zip"

if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $stageDir "plugins") | Out-Null

Write-Host "2/3 组装 Thunderstore / r2modman 标准包目录..." -ForegroundColor Cyan
Copy-Item (Join-Path $tsDir "manifest.json") (Join-Path $stageDir "manifest.json") -Force
Copy-Item (Join-Path $tsDir "icon.png") (Join-Path $stageDir "icon.png") -Force
Copy-Item (Join-Path $tsDir "README.md") (Join-Path $stageDir "README.md") -Force
if (Test-Path (Join-Path $tsDir "CHANGELOG.md")) {
    Copy-Item (Join-Path $tsDir "CHANGELOG.md") (Join-Path $stageDir "CHANGELOG.md") -Force
}
if (Test-Path (Join-Path $repoRoot "LICENSE")) {
    Copy-Item (Join-Path $repoRoot "LICENSE") (Join-Path $stageDir "LICENSE") -Force
}
if (Test-Path (Join-Path $repoRoot "ASSETS_LICENSE.md")) {
    Copy-Item (Join-Path $repoRoot "ASSETS_LICENSE.md") (Join-Path $stageDir "ASSETS_LICENSE.md") -Force
}
Copy-Item $dllPath (Join-Path $stageDir "plugins\PeakCompanion.dll") -Force

Write-Host "3/3 生成压缩包：$zipPath" -ForegroundColor Cyan
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    $files = Get-ChildItem -Path $stageDir -Recurse -File
    foreach ($f in $files) {
        $rel = $f.FullName.Substring($stageDir.Length + 1).Replace('\', '/')
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $archive, $f.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
    }
} finally {
    $archive.Dispose()
}
Remove-Item $stageDir -Recurse -Force

Write-Host "`n打包完成：$zipPath" -ForegroundColor Green
Write-Host "Thunderstore 提交：直接上传此 .zip（或通过 r2modman/Gale 本地导入测试）。"
