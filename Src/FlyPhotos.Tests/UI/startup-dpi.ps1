# Run on an interactive Windows desktop at 150% display scale.
# .\startup-dpi.ps1 -Exe C:\path\to\FlyPhotos.exe
# Checks issue #86 before any resize. Uses a temporary portable copy of the supplied build.
param(
    [Parameter(Mandatory)] [string]$Exe
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
if (-not ('StartupDpiWindow' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;

public static class StartupDpiWindow {
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr window, ref Point point);
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
}
'@
}

$source = Get-Item -LiteralPath $Exe
$work = Join-Path ([IO.Path]::GetTempPath()) ('FlyStartupDpi-' + [Guid]::NewGuid().ToString('N'))
$app = Join-Path $work 'app'
$data = Join-Path $app 'Data'
$photo = Join-Path $work 'startup.jpg'
$process = $null
$originalDpi = [StartupDpiWindow]::SetThreadDpiAwarenessContext([IntPtr](-4))
if ($originalDpi -eq [IntPtr]::Zero) { throw 'Could not enable per-monitor DPI awareness.' }
try {
    $null = New-Item -ItemType Directory -Path $data
    Get-ChildItem -LiteralPath $source.DirectoryName | Where-Object Name -ne 'Data' |
        Copy-Item -Destination $app -Recurse
    [IO.File]::WriteAllText((Join-Path $data 'usersettings.json'), @'
{"Settings":{"AllowMultiInstance":true,"WindowLaunchMode":"LastWindowState","WindowBackdrop":"None","Theme":"Dark",
"OpenExitZoom":false,"StretchSmallImages":false,"ShowThumbnails":false,"ColorManagement":false}}
'@)

    $photoWidth = 320
    $photoHeight = 160
    $image = [Drawing.Bitmap]::new($photoWidth, $photoHeight)
    try {
        $graphics = [Drawing.Graphics]::FromImage($image)
        try { $graphics.Clear([Drawing.Color]::Magenta) } finally { $graphics.Dispose() }
        $image.Save($photo, [Drawing.Imaging.ImageFormat]::Jpeg)
    } finally { $image.Dispose() }

    $process = Start-Process -FilePath (Join-Path $app $source.Name) -WorkingDirectory $app -ArgumentList ('"' + $photo + '"') -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        if ($process.HasExited) { throw "FlyPhotos exited during startup ($($process.ExitCode))." }
        $process.Refresh()
        $window = $process.MainWindowHandle
        if ($window -ne [IntPtr]::Zero -and $window -eq [StartupDpiWindow]::GetForegroundWindow()) { break }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($window -eq [IntPtr]::Zero -or $window -ne [StartupDpiWindow]::GetForegroundWindow()) {
        throw 'The FlyPhotos window did not reach the foreground.'
    }
    $dpi = [StartupDpiWindow]::GetDpiForWindow($window)
    if ($dpi -le 96) { throw 'This test requires display scaling above 100% on the monitor FlyPhotos opens on.' }

    $client = New-Object StartupDpiWindow+Rect
    $origin = New-Object StartupDpiWindow+Point
    if (-not [StartupDpiWindow]::GetClientRect($window, [ref]$client) -or
        -not [StartupDpiWindow]::ClientToScreen($window, [ref]$origin)) { throw 'Could not measure the client area.' }
    $width = $client.Right
    $height = $client.Bottom
    if ($width -le $photoWidth -or $height -le $photoHeight) { throw 'The client area is too small for the 1:1 fixture.' }

    $shot = [Drawing.Bitmap]::new($width, $height)
    try {
        $graphics = [Drawing.Graphics]::FromImage($shot)
        try {
            # Wait for the fixture to appear, then check that frame without sending input or resizing.
            $renderWait = [Diagnostics.Stopwatch]::StartNew()
            do {
                if ($process.HasExited) { throw "FlyPhotos exited before rendering the JPEG ($($process.ExitCode))." }
                if ($window -ne [StartupDpiWindow]::GetForegroundWindow()) {
                    throw 'FlyPhotos lost the foreground before capture.'
                }
                $graphics.CopyFromScreen($origin.X, $origin.Y, 0, 0, $shot.Size)
                $left = $width
                $top = $height
                $right = $bottom = -1
                for ($y = 0; $y -lt $height; $y += 4) {
                    for ($x = 0; $x -lt $width; $x += 4) {
                        $pixel = $shot.GetPixel($x, $y)
                        if ($pixel.R -lt 230 -or $pixel.B -lt 230 -or $pixel.G -gt 30) { continue }
                        $left = [Math]::Min($left, $x)
                        $top = [Math]::Min($top, $y)
                        $right = [Math]::Max($right, $x)
                        $bottom = $y
                    }
                }
                if ($right -ge 0) { break }
                Start-Sleep -Milliseconds 100
            } while ($renderWait.Elapsed.TotalSeconds -lt 15)
        } finally { $graphics.Dispose() }
    } finally { $shot.Dispose() }
    if ($right -lt 0) { throw 'The magenta JPEG did not appear within 15 seconds.' }
    $imageCenterX = ($left + $right) / 2
    $imageCenterY = ($top + $bottom) / 2
    if ([Math]::Abs($imageCenterX - $width / 2) -gt 6 -or [Math]::Abs($imageCenterY - $height / 2) -gt 6 -or
        [Math]::Abs(($right - $left + 4) - $photoWidth) -gt 6 -or [Math]::Abs(($bottom - $top + 4) - $photoHeight) -gt 6) {
        throw "Startup JPEG bounds ($left,$top)-($right,$bottom) are off-center or incorrectly sized in the ${width}x${height} client at $dpi DPI."
    }
    "PASS Startup JPEG is centered at 1:1 ($dpi DPI)."
} finally {
    if ($process -and -not $process.HasExited) {
        $null = $process.CloseMainWindow()
        if (-not $process.WaitForExit(5000)) { $process.Kill(); $process.WaitForExit() }
    }
    $null = [StartupDpiWindow]::SetThreadDpiAwarenessContext($originalDpi)
    $created = Get-Item -LiteralPath $work -ErrorAction SilentlyContinue
    if ($created -and $created.FullName -eq [IO.Path]::GetFullPath($work) -and $created.Name -like 'FlyStartupDpi-*') {
        Remove-Item -LiteralPath $created.FullName -Recurse -Force
    }
}
