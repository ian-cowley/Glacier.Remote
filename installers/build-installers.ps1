#!/usr/bin/env pwsh
$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $PSScriptRoot
$DistDir = Join-Path $Root "dist"
$WinStage = Join-Path $Root "obj-installer\win-x64"
$LinStage = Join-Path $Root "obj-installer\linux-x64"
$Version = "2.0.0"

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Glacier.Remote v$Version - Pro Installer Builder" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
if (Test-Path $WinStage) { Remove-Item -Recurse -Force $WinStage }
if (Test-Path $LinStage) { Remove-Item -Recurse -Force $LinStage }
New-Item -ItemType Directory -Force -Path $WinStage, $LinStage | Out-Null

# ------------------------------------------------------------------
# 0. Ensure Local Private Code-Signing Certificate (Windows Cert Store)
#    Private key NEVER leaves Cert:\CurrentUser\My; only public .cer is exported.
# ------------------------------------------------------------------
$CertSubject = "CN=Glacier Software"
$SignCert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
    Where-Object { $_.Subject -eq $CertSubject -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if (-not $SignCert) {
    Write-Host "`n[0/4] Creating local Authenticode Code-Signing certificate ($CertSubject) in CurrentUser\My..." -ForegroundColor Yellow
    $SignCert = New-SelfSignedCertificate `
        -Type CodeSigningCert `
        -Subject $CertSubject `
        -FriendlyName "Glacier Software Code Signing" `
        -KeyAlgorithm RSA `
        -KeyLength 2048 `
        -HashAlgorithm SHA256 `
        -NotAfter (Get-Date).AddYears(5) `
        -CertStoreLocation Cert:\CurrentUser\My
}

$PublicCerOut = Join-Path $DistDir "GlacierSoftware.cer"
Export-Certificate -Cert $SignCert -FilePath $PublicCerOut -Type CERT | Out-Null

$TrustCmdOut = Join-Path $DistDir "trust-glacier-cert.cmd"
@"
@echo off
echo Installing Glacier Software public certificate into Trusted Root and Trusted Publishers...
certutil -addstore Root "%~dp0GlacierSoftware.cer"
certutil -addstore TrustedPublisher "%~dp0GlacierSoftware.cer"
echo Done! Future Glacier.Remote MSI and EXE files will be trusted on this PC.
pause
"@ | Set-Content -Path $TrustCmdOut -Encoding ASCII

Write-Host "      Signing cert : $($SignCert.Subject) (Thumbprint: $($SignCert.Thumbprint))" -ForegroundColor Cyan
Write-Host "      Public .cer  : $PublicCerOut" -ForegroundColor Cyan

function Sign-Artifact([string]$FilePath) {
    $sig = Set-AuthenticodeSignature -FilePath $FilePath -Certificate $SignCert `
        -HashAlgorithm SHA256 -TimestampServer "http://timestamp.digicert.com"
    if ($sig.Status -eq "HashMismatch" -or -not $sig.SignerCertificate) {
        throw "Failed to sign $FilePath ($($sig.StatusMessage))"
    }
}

# ------------------------------------------------------------------
# 1. Windows x64 Self-Contained MSI Installer (WiX v6)
# ------------------------------------------------------------------
Write-Host "`n[1/4] Publishing & signing Windows x64 self-contained binaries (App + Client + Host)..." -ForegroundColor Yellow

$WinProjects = @(
    "src\Glacier.Remote.App\Glacier.Remote.App.csproj",
    "src\Glacier.Remote.Client\Glacier.Remote.Client.csproj",
    "src\Glacier.Remote.Host\Glacier.Remote.Host.csproj"
)

foreach ($proj in $WinProjects) {
    $projPath = Join-Path $Root $proj
    dotnet publish $projPath -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none -p:DebugSymbols=false `
        -o $WinStage | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $proj" }
}

foreach ($exe in (Get-ChildItem $WinStage -Filter "*.exe")) {
    Sign-Artifact $exe.FullName
}

Write-Host "[2/4] Building & signing Windows MSI Installer via WiX v6..." -ForegroundColor Yellow
$WxsPath = Join-Path $PSScriptRoot "windows\GlacierRemote.wxs"
$MsiOut = Join-Path $DistDir "Glacier.Remote-$Version-win-x64.msi"
if (Test-Path $MsiOut) { Remove-Item -Force $MsiOut }

$AssetsDir = Join-Path $Root "assets"
& wix build $WxsPath -arch x64 -b "Payload=$WinStage" -b "Assets=$AssetsDir" -o $MsiOut
if ($LASTEXITCODE -ne 0) { throw "wix build failed!" }

Sign-Artifact $MsiOut

$MsiMb = [Math]::Round((Get-Item $MsiOut).Length / 1MB, 1)
Write-Host "      Created & signed: $MsiOut ($($MsiMb) MB)" -ForegroundColor Green

# ------------------------------------------------------------------
# 2. Linux x64 Self-Contained Single-File .run Installer
# ------------------------------------------------------------------
Write-Host "`n[3/4] Publishing Linux x64 self-contained binaries (App + Host)..." -ForegroundColor Yellow

$LinProjects = @(
    "src\Glacier.Remote.App\Glacier.Remote.App.csproj",
    "src\Glacier.Remote.Host\Glacier.Remote.Host.csproj"
)

foreach ($proj in $LinProjects) {
    $projPath = Join-Path $Root $proj
    dotnet publish $projPath -c Release -r linux-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none -p:DebugSymbols=false `
        -o $LinStage | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $proj" }
}

Copy-Item (Join-Path $Root "assets\glacier-remote.png") (Join-Path $LinStage "glacier-remote.png") -Force

Write-Host "[4/4] Packaging Linux self-extracting .run installer..." -ForegroundColor Yellow
$TarGzPath = Join-Path $Root "obj-installer\glacier-remote-linux-x64.tar.gz"
if (Test-Path $TarGzPath) { Remove-Item -Force $TarGzPath }

Push-Location $LinStage
& tar -czf $TarGzPath .
Pop-Location
if ($LASTEXITCODE -ne 0) { throw "tar packaging failed!" }

$StubPath = Join-Path $PSScriptRoot "linux\install-stub.sh"
$RunOut = Join-Path $DistDir "Glacier.Remote-$Version-linux-x64.run"
if (Test-Path $RunOut) { Remove-Item -Force $RunOut }

# Ensure LF-only line endings on the bash stub before appending binary tar.gz payload
$stubText = (Get-Content -Raw $StubPath) -replace "`r`n", "`n"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$stubBytes = $utf8NoBom.GetBytes($stubText)
$tarBytes = [System.IO.File]::ReadAllBytes($TarGzPath)

$outStream = [System.IO.File]::Create($RunOut)
try {
    $outStream.Write($stubBytes, 0, $stubBytes.Length)
    $outStream.Write($tarBytes, 0, $tarBytes.Length)
}
finally {
    $outStream.Dispose()
}

$RunMb = [Math]::Round((Get-Item $RunOut).Length / 1MB, 1)
Write-Host "      Created: $RunOut ($($RunMb) MB)" -ForegroundColor Green

Write-Host "`n============================================================" -ForegroundColor Cyan
Write-Host "  ALL INSTALLERS BUILT SUCCESSFULLY!" -ForegroundColor Green
Write-Host "  Windows : $MsiOut" -ForegroundColor White
Write-Host "  Linux   : $RunOut" -ForegroundColor White
Write-Host "============================================================" -ForegroundColor Cyan
