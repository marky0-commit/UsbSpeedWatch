# Compiles UsbSpeedWatch.cs into a single small x64 exe with the .NET Framework 4.8
# compiler that ships with Windows. No SDK install needed.
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }

$src = Join-Path $PSScriptRoot 'UsbSpeedWatch.cs'
$out = Join-Path $PSScriptRoot 'UsbSpeedWatch.exe'

& $csc /nologo /target:winexe /platform:x64 /optimize+ /warn:4 /utf8output "/out:$out" `
    /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
    $src
if ($LASTEXITCODE -ne 0) { throw "build failed" }
"Built: $out"
