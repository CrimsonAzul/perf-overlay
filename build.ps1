# Builds PerfOverlay.exe from PerfOverlay.cs with the C# compiler that ships with Windows.
#   -Out  : where to put the program (default: next to this script)
#   -Extra: extra source file, used for the self-test build
param([string]$Out = (Join-Path $PSScriptRoot 'PerfOverlay.exe'), [string]$Extra = '', [string]$Define = '')

$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'

# program icon: three bars, stored as a PNG inside an .ico
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap 256, 256
$g = [System.Drawing.Graphics]::FromImage($bmp); $g.SmoothingMode = 'AntiAlias'
$g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(23, 27, 33))), 8, 8, 240, 240)
$g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(76, 195, 94))), 44, 128, 44, 84)
$g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(236, 185, 63))), 106, 84, 44, 128)
$g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(90, 170, 255))), 168, 44, 44, 168)
$g.Dispose()
$ms = New-Object System.IO.MemoryStream; $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose(); $png = $ms.ToArray()
$ico = Join-Path ([System.IO.Path]::GetTempPath()) "perf-overlay-$PID.ico"
$bw = New-Object System.IO.BinaryWriter ([System.IO.File]::Create($ico))
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]1)
$bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$png.Length); $bw.Write([uint32]22)
$bw.Write($png); $bw.Close()

$refs = 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms', 'System.Web.Extensions' | ForEach-Object { "/r:$fw\$_.dll" }
$opts = @('/nologo', '/target:winexe', '/optimize+', '/platform:x64', "/win32icon:$ico", "/out:$Out")
if ($Extra) { $opts += '/define:SELFTEST' }; if ($Define) { $opts += "/define:$Define" }
$src = @((Join-Path $PSScriptRoot 'PerfOverlay.cs'), (Join-Path $PSScriptRoot 'Updater.cs')); if ($Extra) { $src += $Extra }
& "$fw\csc.exe" $opts $refs $src
$code = $LASTEXITCODE
Remove-Item $ico
if ($code -eq 0) { "Built $Out" } else { "Build failed ($code)" }
exit $code
