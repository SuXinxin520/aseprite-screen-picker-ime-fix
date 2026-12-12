$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$src = Join-Path $root "src\AsepriteHelper.cs"
$out = Join-Path $root "AsepriteHelper.exe"

& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    /out:$out `
    /r:System.dll `
    /r:System.Drawing.dll `
    /r:System.Windows.Forms.dll `
    $src

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

$info = Get-Item $out
Write-Output ("Built {0} ({1} bytes)" -f $info.FullName, $info.Length)
