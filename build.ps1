<#
.SYNOPSIS
  Builds LogitechBatteryMonitor.exe from source.

.DESCRIPTION
  Compiles LogitechBatteryMonitor.cs using the .NET Framework C# compiler (csc.exe)
  that ships with Windows. No additional tooling required.

  Exit code 0 on success, 1 on failure.
#>

$ErrorActionPreference = "Stop"

$src = Join-Path $PSScriptRoot "LogitechBatteryMonitor.cs"
$out = Join-Path $PSScriptRoot "LogitechBatteryMonitor.exe"

# Ensure source file exists
if (-not (Test-Path $src)) {
    Write-Host "ERROR: Source file not found at $src" -ForegroundColor Red
    exit 1
}

# Locate csc.exe — prefer 64-bit
$csc64 = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$csc32 = "C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
$csc = $null

if (Test-Path $csc64) { $csc = $csc64 }
elseif (Test-Path $csc32) { $csc = $csc32 }

if (-not $csc) {
    Write-Host "ERROR: csc.exe not found (install .NET Framework 4.x)" -ForegroundColor Red
    exit 1
}

Write-Host "Using compiler: $csc"
Write-Host "Building $out ..." -ForegroundColor Cyan

& $csc /nologo /target:winexe /out:$out `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:System.Web.Extensions.dll `
    $src

if ($LASTEXITCODE -eq 0) {
    $size = (Get-Item $out).Length
    Write-Host "✓ Build succeeded — $([math]::Round($size/1024)) KB" -ForegroundColor Green
} else {
    Write-Host "✗ Build failed" -ForegroundColor Red
    exit 1
}
