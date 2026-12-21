# SPDX-License-Identifier: GPL-3.0-or-later
# Copyright (C) 2026 Shasnow
<#
.SYNOPSIS
    打包 SoufflePet 发布产物与内置插件。

.DESCRIPTION
    分别发布自包含与依赖运行时两个 win-x64 版本，构建 Plugins 下的全部插件，
    把插件（dll + plugin.json）放入应用目录的 plugins/<id>/ 后压缩为 ZIP。
    中间产物放在 .verifybuild/package，最终压缩包输出到 release/。

.PARAMETER Version
    发布版本号，可带 v 前缀，例如 1.2.0。

.PARAMETER OutputDirectory
    ZIP 输出目录，相对路径按仓库根目录解析，默认 release。

.EXAMPLE
    pwsh -File scripts/package.ps1 -Version 1.2.0
#>
[CmdletBinding()]
param(
    [string]$Version = '1.0.0',
    [string]$OutputDirectory = 'release'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$Version = $Version.Trim() -replace '^[vV]', ''
if ($Version -notmatch '^\d+\.\d+\.\d+') {
    throw "版本号格式不正确：$Version（应形如 1.2.0）"
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw '未找到 dotnet 命令，请先安装 .NET 10 SDK'
}
if (-not (Test-Path -LiteralPath (Join-Path $root 'SoufflePet\web\node_modules'))) {
    throw '前端依赖未安装：请先运行 pnpm --dir SoufflePet/web install'
}

$workRoot = Join-Path $root '.verifybuild\package'
if (Test-Path -LiteralPath $workRoot) { Remove-Item -LiteralPath $workRoot -Recurse -Force }
$publishRoot = Join-Path $workRoot 'publish'
New-Item -ItemType Directory -Path $publishRoot -Force | Out-Null

$releaseDir = if ([System.IO.Path]::IsPathRooted($OutputDirectory)) {
    $OutputDirectory
} else {
    Join-Path $root $OutputDirectory
}
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null

function Invoke-DotNet {
    param([string[]]$Arguments)
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet 命令失败：dotnet $($Arguments -join ' ')"
    }
}

Write-Host "==> 构建内置插件（版本 $Version）"
$solutionPath = Join-Path $root 'SoufflePet.sln'
$solutionText = Get-Content -LiteralPath $solutionPath -Raw
$pluginProjects = @(
    [regex]::Matches($solutionText, 'Project\("\{[^}]+\}"\)\s*=\s*"[^"]+",\s*"(Plugins\\[^"]+\.csproj)"') |
        ForEach-Object {
            Join-Path $root ($_.Groups[1].Value -replace '\\', [System.IO.Path]::DirectorySeparatorChar)
        } |
        Sort-Object
)
if ($pluginProjects.Count -eq 0) { throw '解决方案中没有内置插件工程' }

$plugins = @()
foreach ($project in $pluginProjects) {
    Write-Host "    $project"
    Invoke-DotNet @('build', $project, '-c', 'Release', '--nologo',
        '-p:DeployToHost=false', '-p:DebugType=none', '-p:DebugSymbols=false')

    $outputDir = Join-Path (Split-Path -Parent $project) 'bin\Release\net10.0'
    $manifestPath = Join-Path $outputDir 'plugin.json'
    if (-not (Test-Path -LiteralPath $manifestPath)) {
        throw "插件输出缺少 plugin.json：$project"
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $id = [string]$manifest.id
    $assembly = [string]$manifest.assembly
    if ([string]::IsNullOrWhiteSpace($id) -or $id -notmatch '^[A-Za-z0-9_-]+$') {
        throw "插件清单 id 不合法：$manifestPath"
    }
    if ([string]::IsNullOrWhiteSpace($assembly)) {
        throw "插件清单缺少 assembly：$manifestPath"
    }
    $assemblyPath = Join-Path $outputDir $assembly
    if (-not (Test-Path -LiteralPath $assemblyPath)) {
        throw "插件程序集不存在：$assemblyPath"
    }

    $plugins += [pscustomobject]@{
        Id = $id
        AssemblyPath = $assemblyPath
        ManifestPath = $manifestPath
    }
}

$duplicateIds = $plugins | Group-Object Id | Where-Object Count -gt 1
if ($duplicateIds) {
    throw "插件 id 重复：$($duplicateIds.Name -join ', ')"
}

$flavors = @(
    @{ Name = 'self-contained'; Suffix = 'win-x64-self-contained'; SelfContained = 'true' },
    @{ Name = 'framework-dependent'; Suffix = 'win-x64-framework-dependent'; SelfContained = 'false' }
)

$zips = @()
foreach ($flavor in $flavors) {
    Write-Host "==> 发布主程序（$($flavor.Name)）"
    $publishDir = Join-Path $publishRoot $flavor.Name
    Invoke-DotNet @(
        'publish', (Join-Path $root 'SoufflePet\SoufflePet.csproj'),
        '-c', 'Release', '-r', 'win-x64',
        "--self-contained=$($flavor.SelfContained)",
        "-p:SelfContained=$($flavor.SelfContained)",
        "-p:Version=$Version",
        '-p:DebugType=none', '-p:DebugSymbols=false',
        '-o', $publishDir,
        '--nologo'
    )

    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $publishDir
    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $publishDir
    Get-ChildItem -Path $publishDir -Filter *.pdb -File -Recurse | Remove-Item -Force

    # 宿主发布目标可能带来本机调试插件；发布包只放本次构建的内置插件。
    $pluginsDir = Join-Path $publishDir 'plugins'
    if (Test-Path -LiteralPath $pluginsDir) { Remove-Item -LiteralPath $pluginsDir -Recurse -Force }

    foreach ($plugin in $plugins) {
        $targetDir = Join-Path $publishDir "plugins\$($plugin.Id)"
        New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
        Copy-Item -LiteralPath $plugin.AssemblyPath -Destination $targetDir
        Copy-Item -LiteralPath $plugin.ManifestPath -Destination $targetDir
    }

    $zipPath = Join-Path $releaseDir "SoufflePet-$Version-$($flavor.Suffix).zip"
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath -CompressionLevel Optimal
    $zips += $zipPath
    Write-Host "    已生成 $zipPath"
}

Write-Host "==> 打包完成（内置插件 $($plugins.Count) 个）"
foreach ($zip in $zips) { Write-Host "    $zip" }
