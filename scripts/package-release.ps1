param(
    [switch]$SelfContained,
    [switch]$SkipMacBinary,
    [string]$MacHost = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

# Read <Version> from MacVNC.csproj
[xml]$csproj = Get-Content -LiteralPath (Join-Path $root "MacVNC.csproj")
$version = ($csproj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if (-not $version) { throw "Impossible de lire <Version> dans MacVNC.csproj." }

$releaseDir = Join-Path $root "dist\releases\v$version"
$stageDir   = Join-Path $releaseDir "_stage"
if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "  MacVNC Release Packager — v$version" -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan

# 1. Automated tests
Write-Host "`n[1/4] Exécution des tests automatisés..." -ForegroundColor Cyan
dotnet run --project (Join-Path $root "tests\MacVNC.Tests\MacVNC.Tests.csproj") -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 2. Build & package Windows 11 client
Write-Host "`n[2/4] Packaging client Windows 11 (win-x64)..." -ForegroundColor Cyan
$winStage = Join-Path $stageDir "MacVNC-v$version-win11-x64"
New-Item -ItemType Directory -Path $winStage -Force | Out-Null

$scFlag = if ($SelfContained) { "--self-contained" } else { "--no-self-contained" }
$suffix = if ($SelfContained) { "win11-x64-standalone" } else { "win11-x64" }

dotnet publish (Join-Path $root "MacVNC.csproj") -c Release -r win-x64 $scFlag -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o $winStage
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Copy-Item -LiteralPath (Join-Path $root "README.md") -Destination $winStage -Force
if (Test-Path -LiteralPath (Join-Path $root "README.fr.md")) {
    Copy-Item -LiteralPath (Join-Path $root "README.fr.md") -Destination $winStage -Force
}
Copy-Item -LiteralPath (Join-Path $root "CHANGELOG.md") -Destination $winStage -Force
if (Test-Path -LiteralPath (Join-Path $root "LICENSE")) {
    Copy-Item -LiteralPath (Join-Path $root "LICENSE") -Destination $winStage -Force
}

$winZip = Join-Path $releaseDir "MacVNC-v$version-$suffix.zip"
if (Test-Path -LiteralPath $winZip) { Remove-Item -LiteralPath $winZip -Force }
Compress-Archive -Path (Join-Path $winStage "*") -DestinationPath $winZip -CompressionLevel Optimal
Write-Host "  OK -> $winZip" -ForegroundColor Green

# Also refresh dist\MacVNC.exe
Copy-Item -LiteralPath (Join-Path $winStage "MacVNC.exe") -Destination (Join-Path $root "dist\MacVNC.exe") -Force

# 3. Package macOS server (source + scripts)
Write-Host "`n[3/4] Packaging serveur macOS (sources + scripts d'installation)..." -ForegroundColor Cyan
$macSrcStage = Join-Path $stageDir "MacVNCServer-v$version-macos-src"
New-Item -ItemType Directory -Path $macSrcStage -Force | Out-Null

$macFiles = @(
    "MacVNCServer.swift",
    "WakeHelper.swift",
    "build.sh",
    "install-launchagents.sh",
    "uninstall-launchagents.sh",
    "README.md"
)
foreach ($mf in $macFiles) {
    $srcPath = Join-Path (Join-Path $root "mac-agent") $mf
    if (Test-Path -LiteralPath $srcPath) {
        Copy-Item -LiteralPath $srcPath -Destination $macSrcStage -Force
    }
}

$macSrcZip = Join-Path $releaseDir "MacVNCServer-v$version-macos-src.zip"
if (Test-Path -LiteralPath $macSrcZip) { Remove-Item -LiteralPath $macSrcZip -Force }
Compress-Archive -Path (Join-Path $macSrcStage "*") -DestinationPath $macSrcZip -CompressionLevel Optimal
Write-Host "  OK -> $macSrcZip" -ForegroundColor Green

# 3b. Optional pre-compiled Apple Silicon bundle pulled read-only via SSH (no re-signing)
if (-not $SkipMacBinary -and -not [string]::IsNullOrWhiteSpace($MacHost)) {
    Write-Host "`n[3b/4] Packaging binaire macOS Apple Silicon (copie lecture seule depuis $MacHost)..." -ForegroundColor Cyan
    $macArmTar = Join-Path $releaseDir "MacVNCServer-v$version-macos-arm64.tar.gz"
    if (Test-Path -LiteralPath $macArmTar) { Remove-Item -LiteralPath $macArmTar -Force }
    try {
        ssh -o ConnectTimeout=5 $MacHost 'test -d "$HOME/MacVNCServer/MacVNCServer.app" && test -f "$HOME/MacVNCServer/macvnc-wake"'
        if ($LASTEXITCODE -eq 0) {
            # Create tar.gz directly on Mac from ~/MacVNCServer (preserves macOS executable bits & .app bundle) and download it
            $remoteTmp = "/tmp/MacVNCServer-v$version-macos-arm64.tar.gz"
            ssh $MacHost "tar -czf '$remoteTmp' -C `"`$HOME`" MacVNCServer/MacVNCServer.app MacVNCServer/macvnc-wake MacVNCServer/MacVNCServer.swift MacVNCServer/WakeHelper.swift MacVNCServer/build.sh"
            if ($LASTEXITCODE -eq 0) {
                scp -q "${MacHost}:${remoteTmp}" "$macArmTar"
                ssh $MacHost "rm -f '$remoteTmp'"
                Write-Host "  OK -> $macArmTar" -ForegroundColor Green
            } else {
                Write-Warning "Échec de l'archivage tar sur $MacHost (package binaire macOS ignoré)."
            }
        } else {
            Write-Warning "$MacHost injoignable ou ~/MacVNCServer absent — seul le package sources macOS a été généré."
        }
    } catch {
        Write-Warning "SSH vers $MacHost indisponible : $_"
    }
}

# 4. Generate SHA256SUMS.txt & cleanup staging
Write-Host "`n[4/4] Génération des empreintes SHA-256..." -ForegroundColor Cyan
Remove-Item -LiteralPath $stageDir -Recurse -Force

$sumFile = Join-Path $releaseDir "SHA256SUMS.txt"
$archives = Get-ChildItem -LiteralPath $releaseDir -File | Where-Object { $_.Name -ne "SHA256SUMS.txt" } | Sort-Object Name
$sumLines = foreach ($a in $archives) {
    $h = (Get-FileHash -LiteralPath $a.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$h  $($a.Name)"
}
Set-Content -LiteralPath $sumFile -Value $sumLines -Encoding UTF8

# 5. Update latest.json manifest for 1-click in-app updater
$winSha = (Get-FileHash -LiteralPath $winZip -Algorithm SHA256).Hash.ToLowerInvariant()
$manifestObj = [ordered]@{
    version    = $version
    url        = "https://github.com/CUTFORGE-VIDEO/MacVNC/releases/download/v$version/MacVNC-v$version-$suffix.zip"
    sha256     = $winSha
    releaseUrl = "https://github.com/CUTFORGE-VIDEO/MacVNC/releases/tag/v$version"
    notes      = "MacVNC v$version"
}
$manifestJson = $manifestObj | ConvertTo-Json -Depth 3
Set-Content -LiteralPath (Join-Path $root "latest.json") -Value $manifestJson -Encoding UTF8

Write-Host "`n=== PACKAGING TERMINÉ ($releaseDir) ===" -ForegroundColor Green
Get-ChildItem -LiteralPath $releaseDir -File | Select-Object Name, @{N='SizeKB';E={[math]::Round($_.Length/1KB,1)}}, LastWriteTime | Format-Table -AutoSize
