$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$SrcDir = Join-Path $Root "src"
$IconPath = Join-Path $SrcDir "app.ico"
$ManifestPath = Join-Path $SrcDir "app.manifest"
$OutExe = Join-Path $Root "MonitorBrightness.exe"
$Csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $Csc)) {
    throw "C# compiler not found at $Csc"
}

if (-not (Test-Path $IconPath)) {
    Add-Type -AssemblyName System.Drawing
    $sizes = @(16, 32, 48, 256)
    $pngBlobs = New-Object System.Collections.Generic.List[byte[]]

    foreach ($sz in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap($sz, $sz)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.Clear([System.Drawing.Color]::Transparent)

        $bgBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 28, 30, 38))
        $g.FillEllipse($bgBrush, 1, 1, $sz - 2, $sz - 2)
        $bgBrush.Dispose()

        $sunColor = [System.Drawing.Color]::FromArgb(255, 255, 206, 84)
        $brush = New-Object System.Drawing.SolidBrush($sunColor)
        $penWidth = [Math]::Max(1.4, $sz * 0.08)
        $pen = New-Object System.Drawing.Pen($sunColor, [float]$penWidth)
        $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

        $cx = $sz / 2.0
        $cy = $sz / 2.0
        $r = $sz * 0.19
        $g.FillEllipse($brush, [float]($cx - $r), [float]($cy - $r), [float]($r * 2), [float]($r * 2))

        $inner = $sz * 0.28
        $outer = $sz * 0.39
        for ($i = 0; $i -lt 8; $i++) {
            $angle = $i * [Math]::PI / 4.0
            $cos = [Math]::Cos($angle)
            $sin = [Math]::Sin($angle)
            $g.DrawLine($pen, [float]($cx + $cos * $inner), [float]($cy + $sin * $inner), [float]($cx + $cos * $outer), [float]($cy + $sin * $outer))
        }

        $pen.Dispose()
        $brush.Dispose()
        $g.Dispose()

        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngBlobs.Add($ms.ToArray())
        $ms.Dispose()
        $bmp.Dispose()
    }

    $fs = [System.IO.File]::Create($IconPath)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([uint16]0) # Reserved
    $bw.Write([uint16]1) # Type: Icon
    $bw.Write([uint16]$sizes.Count)

    $offset = 6 + (16 * $sizes.Count)
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $sz = $sizes[$i]
        $len = $pngBlobs[$i].Length
        $dim = if ($sz -ge 256) { [byte]0 } else { [byte]$sz }
        $bw.Write($dim)
        $bw.Write($dim)
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([uint16]1)
        $bw.Write([uint16]32)
        $bw.Write([uint32]$len)
        $bw.Write([uint32]$offset)
        $offset += $len
    }
    foreach ($blob in $pngBlobs) {
        $bw.Write($blob)
    }
    $bw.Flush()
    $bw.Dispose()
    $fs.Dispose()
}

$Sources = Get-ChildItem -Path $SrcDir -Filter "*.cs" | ForEach-Object { $_.FullName }

& $Csc `
    /nologo `
    /target:winexe `
    /optimize+ `
    /warn:4 `
    /out:$OutExe `
    /win32manifest:$ManifestPath `
    /win32icon:$IconPath `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Drawing.dll `
    /reference:System.Management.dll `
    /reference:System.Windows.Forms.dll `
    $Sources

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

$info = Get-Item $OutExe
Write-Host ("Built {0} ({1:N1} KB)" -f $info.FullName, ($info.Length / 1KB))
