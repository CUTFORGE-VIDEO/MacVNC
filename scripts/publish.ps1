param(
    [switch]$SkipDesktopCopy
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

Write-Host "=== 1. Running automated tests ===" -ForegroundColor Cyan
dotnet run --project (Join-Path $root "tests\MacVNC.Tests\MacVNC.Tests.csproj") -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "`n=== 2. Publishing single-file MacVNC.exe ===" -ForegroundColor Cyan
$running = Get-Process MacVNC -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Closing running MacVNC.exe..."
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 350
}

$distDir = Join-Path $root "dist"
dotnet publish (Join-Path $root "MacVNC.csproj") -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o $distDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$distExe = Join-Path $distDir "MacVNC.exe"
if (-not $SkipDesktopCopy) {
    $deskExe = Join-Path ([Environment]::GetFolderPath("Desktop")) "MacVNC.exe"
    Write-Host "`n=== 3. Updating Desktop copy ($deskExe) ===" -ForegroundColor Cyan
    Copy-Item -Path $distExe -Destination $deskExe -Force

    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class MacVncShellRefresh {
    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
"@ -ErrorAction SilentlyContinue
    [MacVncShellRefresh]::SHChangeNotify(0x08000000, 0x0000, [IntPtr]::Zero, [IntPtr]::Zero)
}

Write-Host "`n=== DONE ===" -ForegroundColor Green
Get-Item $distExe | Select-Object FullName, Length, LastWriteTime
