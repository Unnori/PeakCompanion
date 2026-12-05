<#
.SYNOPSIS
    将编译好的 PeakCompanion.dll 复制到指定的 PEAK BepInEx plugins 目录，并创建 assets/ 与 models/ 文件夹。
.EXAMPLE
    .\scripts\install-mod.ps1 -BepInExDir "E:\Mods\PEAK\profiles\Default\BepInEx"
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$BepInExDir,

    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$dllPath = Join-Path $repoRoot "bin\$Configuration\netstandard2.1\PeakCompanion.dll"

if (-not (Test-Path $dllPath)) {
    Write-Error "未找到已编译的 DLL：$dllPath`n请先运行：dotnet build `"$repoRoot\PeakCompanion.csproj`" -c $Configuration"
}

$pluginsDir = Join-Path $BepInExDir "plugins"
if (-not (Test-Path $pluginsDir)) {
    Write-Error "目标 BepInEx plugins 目录不存在：$pluginsDir"
}

$targetDir = Join-Path $pluginsDir "PeakCompanion"
$assetsDir = Join-Path $targetDir "assets"
$modelsDir = Join-Path $targetDir "models"

New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null
New-Item -ItemType Directory -Force -Path $modelsDir | Out-Null

Copy-Item -Path $dllPath -Destination (Join-Path $targetDir "PeakCompanion.dll") -Force

Write-Host "已同步 PeakCompanion.dll 到：$targetDir" -ForegroundColor Green
Write-Host "  - 立绘 PNG 放置目录（billboard 模式）：$assetsDir"
Write-Host "  - 3D .glb 模型预留目录（glb 模式）：  $modelsDir"
