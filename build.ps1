# Compiles UsbSpeedWatch.cs into a single small exe with the .NET Framework 4.8
# compiler that ships with Windows. No SDK install needed.
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }

& $csc /nologo /target:winexe /optimize+ /out:UsbSpeedWatch.exe `
    /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
    UsbSpeedWatch.cs
if ($LASTEXITCODE -ne 0) { throw "build failed" }
"Built: $PWD\UsbSpeedWatch.exe"
