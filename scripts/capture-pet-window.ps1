# SPDX-License-Identifier: GPL-3.0-or-later
# Copyright (C) 2026 Shasnow
<#
.SYNOPSIS
    捕获 SoufflePet 桌宠窗口的渲染结果。

.DESCRIPTION
    桌宠窗口是透明/分层窗口，直接截屏容易受遮挡或抓不到 OpenGL 内容。
    本脚本默认使用 PrintWindow(PW_RENDERFULLCONTENT) 抓取窗口自身内容，
    必要时（-Method Screen）改为按窗口矩形截取屏幕。

.PARAMETER ProcessId
    目标进程 ID。与 -ProcessName 二选一。

.PARAMETER ProcessName
    目标进程名，默认 SoufflePet。多个同名进程时取启动时间最新的一个。

.PARAMETER OutputPath
    输出 PNG 路径。相对路径按当前工作目录解析。

.PARAMETER TitleLike
    可选，按窗口标题过滤（支持通配符）。

.PARAMETER Method
    捕获方式：PrintWindow（默认，抗遮挡）或 Screen（截取屏幕区域）。
    PrintWindow 结果若全为空白像素，会自动回退到 Screen。

.PARAMETER BringToFront
    捕获前把目标窗口置顶。Screen 方式下通常需要。

.PARAMETER Scale
    输出缩放系数。默认自动处理 DPI；如仍出现裁切，可手动指定（例如 1.25、1.5）。

.EXAMPLE
    pwsh -File scripts/capture-pet-window.ps1 -OutputPath .screenshots/pet.png

.EXAMPLE
    pwsh -File scripts/capture-pet-window.ps1 -ProcessId 1234 -OutputPath C:\tmp\pet.png -Method Screen -BringToFront
#>
[CmdletBinding(DefaultParameterSetName = 'ByName')]
param(
    [Parameter(ParameterSetName = 'ByPid', Mandatory = $true)]
    [int]$ProcessId,

    [Parameter(ParameterSetName = 'ByName')]
    [string]$ProcessName = 'SoufflePet',

    [Parameter(Mandatory = $true)]
    [string]$OutputPath,

    [string]$TitleLike,

    [ValidateSet('PrintWindow', 'Screen')]
    [string]$Method = 'PrintWindow',

    [switch]$BringToFront,

    [double]$Scale = 0
)

$ErrorActionPreference = 'Stop'
$useProcessId = $PSCmdlet.ParameterSetName -eq 'ByPid'

if (-not ('PetCaptureNative' -as [type])) {
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class PetCaptureNative
{
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);

    // DPI 相关
    [DllImport("user32.dll")]
    public static extern bool SetProcessDpiAwarenessContext(IntPtr awarenessContext);

    [DllImport("shcore.dll")]
    public static extern int SetProcessDpiAwareness(int awareness);

    [DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("shcore.dll")]
    public static extern int GetProcessDpiAwareness(IntPtr process, out int awareness);

    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
"@
}

# 优先让当前 PowerShell 进程具备 Per-Monitor V2 DPI 感知，
# 否则 GetWindowRect 返回的是被 DPI 虚拟化后的逻辑坐标，截图会被裁切。
function Initialize-DpiAwareness {
    $DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = [IntPtr](-4)
    try {
        if ([PetCaptureNative]::SetProcessDpiAwarenessContext($DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)) {
            return
        }
    }
    catch { }

    try {
        # PROCESS_PER_MONITOR_DPI_AWARE = 2
        [void][PetCaptureNative]::SetProcessDpiAwareness(2)
        return
    }
    catch { }

    try {
        [void][PetCaptureNative]::SetProcessDPIAware()
    }
    catch { }
}

Initialize-DpiAwareness

Add-Type -AssemblyName System.Drawing

function Resolve-TargetProcess {
    param([bool]$UseProcessId)

    if ($UseProcessId) {
        return Get-Process -Id $ProcessId -ErrorAction Stop
    }

    $candidates = Get-Process -Name $ProcessName -ErrorAction SilentlyContinue |
        Sort-Object StartTime -Descending
    if (-not $candidates) {
        throw "未找到进程 '$ProcessName'，请先启动 SoufflePet。"
    }
    return $candidates[0]
}

function Find-CaptureWindow {
    param([int]$TargetProcessId, [string]$TitlePattern)

    $found = New-Object System.Collections.ArrayList
    $callback = [PetCaptureNative+EnumWindowsProc] {
        param($hWnd, $lParam)

        $windowPid = 0
        [void][PetCaptureNative]::GetWindowThreadProcessId($hWnd, [ref]$windowPid)
        if ($windowPid -ne $TargetProcessId -or -not [PetCaptureNative]::IsWindowVisible($hWnd)) {
            return $true
        }

        $rect = New-Object PetCaptureNative+RECT
        [void][PetCaptureNative]::GetWindowRect($hWnd, [ref]$rect)
        $width = $rect.Right - $rect.Left
        $height = $rect.Bottom - $rect.Top
        if ($width -lt 100 -or $height -lt 100) {
            return $true
        }

        $titleBuilder = New-Object System.Text.StringBuilder 512
        [void][PetCaptureNative]::GetWindowText($hWnd, $titleBuilder, 512)
        $title = $titleBuilder.ToString()

        if ($TitlePattern -and $title -notlike $TitlePattern) {
            return $true
        }

        [void]$found.Add([pscustomobject]@{
            Handle = $hWnd
            Left   = $rect.Left
            Top    = $rect.Top
            Width  = $width
            Height = $height
            Title  = $title
        })
        return $true
    }

    [void][PetCaptureNative]::EnumWindows($callback, [IntPtr]::Zero)
    if ($found.Count -eq 0) {
        return $null
    }

    return $found | Sort-Object { -($_.Width * $_.Height) } | Select-Object -First 1
}

function Test-BitmapHasContent {
    param([System.Drawing.Bitmap]$Bitmap)

    $stepX = [Math]::Max(1, [int]($Bitmap.Width / 64))
    $stepY = [Math]::Max(1, [int]($Bitmap.Height / 64))
    for ($y = 0; $y -lt $Bitmap.Height; $y += $stepY) {
        for ($x = 0; $x -lt $Bitmap.Width; $x += $stepX) {
            $pixel = $Bitmap.GetPixel($x, $y)
            if ($pixel.A -gt 8 -and ($pixel.R -gt 8 -or $pixel.G -gt 8 -or $pixel.B -gt 8)) {
                return $true
            }
        }
    }
    return $false
}

function Capture-WithPrintWindow {
    param([IntPtr]$WindowHandle, [int]$Width, [int]$Height)

    $bitmap = New-Object System.Drawing.Bitmap $Width, $Height, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $hdc = $graphics.GetHdc()
        try {
            # PW_RENDERFULLCONTENT = 0x2，可抓取部分 OpenGL / DWM 内容
            $ok = [PetCaptureNative]::PrintWindow($WindowHandle, $hdc, 2)
        }
        finally {
            $graphics.ReleaseHdc($hdc)
        }
    }
    finally {
        $graphics.Dispose()
    }

    if (-not $ok) {
        $bitmap.Dispose()
        return $null
    }
    return $bitmap
}

function Capture-WithScreen {
    param([int]$Left, [int]$Top, [int]$Width, [int]$Height)

    $bitmap = New-Object System.Drawing.Bitmap $Width, $Height
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen($Left, $Top, 0, 0, (New-Object System.Drawing.Size($Width, $Height)))
    }
    finally {
        $graphics.Dispose()
    }
    return $bitmap
}

$process = Resolve-TargetProcess -UseProcessId $useProcessId
$window = Find-CaptureWindow -TargetProcessId $process.Id -TitlePattern $TitleLike
if ($null -eq $window) {
    throw "进程 $($process.Id) 没有找到可截图的可见窗口。"
}

if ($BringToFront) {
    $HWND_TOPMOST = [IntPtr](-1)
    $SWP_NOSIZE = 0x0001
    $SWP_NOMOVE = 0x0002
    $SWP_SHOWWINDOW = 0x0040
    [void][PetCaptureNative]::SetWindowPos(
        $window.Handle, $HWND_TOPMOST, 0, 0, 0, 0,
        ($SWP_NOSIZE -bor $SWP_NOMOVE -bor $SWP_SHOWWINDOW))
    Start-Sleep -Milliseconds 300
}

# DPI 处理：窗口坐标可能是逻辑像素，需要换算成物理像素后再截图，
# 否则高缩放下会只截到窗口的一部分。
$dpi = 0
try { $dpi = [PetCaptureNative]::GetDpiForWindow($window.Handle) } catch { }
if ($dpi -eq 0) { $dpi = 96 }

$awareness = -1
try {
    [void][PetCaptureNative]::GetProcessDpiAwareness([IntPtr]::Zero, [ref]$awareness)
}
catch { }

if ($Scale -gt 0) {
    $dpiScale = $Scale
}
elseif ($awareness -eq 0) {
    # 进程仍是 DPI 不感知，窗口坐标是虚拟化后的逻辑像素
    $dpiScale = $dpi / 96.0
}
else {
    $dpiScale = 1.0
}
if ($dpiScale -le 0) { $dpiScale = 1.0 }

$captureWidth = [int][Math]::Ceiling($window.Width * $dpiScale)
$captureHeight = [int][Math]::Ceiling($window.Height * $dpiScale)
$captureLeft = [int][Math]::Round($window.Left * $dpiScale)
$captureTop = [int][Math]::Round($window.Top * $dpiScale)

$bitmap = $null
if ($Method -eq 'PrintWindow') {
    $bitmap = Capture-WithPrintWindow -WindowHandle $window.Handle -Width $captureWidth -Height $captureHeight
    if ($null -eq $bitmap -or -not (Test-BitmapHasContent -Bitmap $bitmap)) {
        if ($null -ne $bitmap) {
            $bitmap.Dispose()
        }
        Write-Warning 'PrintWindow 未得到有效内容，回退到屏幕截取。'
        $bitmap = Capture-WithScreen -Left $captureLeft -Top $captureTop -Width $captureWidth -Height $captureHeight
    }
}
else {
    $bitmap = Capture-WithScreen -Left $captureLeft -Top $captureTop -Width $captureWidth -Height $captureHeight
}

$outputFullPath = [System.IO.Path]::GetFullPath($OutputPath)
$outputDir = [System.IO.Path]::GetDirectoryName($outputFullPath)
if ($outputDir -and -not (Test-Path $outputDir)) {
    New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
}

try {
    $bitmap.Save($outputFullPath, [System.Drawing.Imaging.ImageFormat]::Png)
}
finally {
    $bitmap.Dispose()
}

Write-Output ("已保存: {0} (窗口 {1}x{2} @ {3},{4}, 输出 {5}x{6}, DPI {7}, 缩放 {8}, PID {9}, 方式 {10})" -f `
    $outputFullPath, $window.Width, $window.Height, $window.Left, $window.Top,
    $captureWidth, $captureHeight, $dpi, $dpiScale, $process.Id, $Method)
