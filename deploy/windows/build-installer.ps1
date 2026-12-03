# Builds the Lonnii Desktop test installer: artifacts\installer\LonniiBusiness-Setup-<version>.exe
#
#   powershell -File deploy\windows\build-installer.ps1 [-Version 1.0.0]
#
# Publishes self-contained win-x64, so test machines need no .NET runtime.
#
# Configuration "DebugInstaller" rather than Release: SixLabors.ImageSharp 4.x fails any build whose
# configuration does not start with "Debug" until a licence key is added. Only the name is "Debug":
# Optimize is forced on, no symbols ship and no code depends on DEBUG, so the output is what Release
# would give. (Downgrading to ImageSharp 3.1 to escape the check was tried 2026-12-01 and undone:
# 3.1.12 has unfixed high-severity decoder flaws.) Add SixLaborsLicenseKey to switch to Release.
#
# ReadyToRun: machine code precompiled next to the IL, so the app and API start faster on shop PCs.
param(
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path "$PSScriptRoot\..\.."
$publish = Join-Path $root "artifacts\publish"
$config = "DebugInstaller"

if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }

$common = @("-c", $config, "-r", "win-x64", "--self-contained", "true",
            "-p:Optimize=true", "-p:DebugType=none", "-p:Version=$Version", "-p:PublishReadyToRun=true",
            # Shop computers' licence rules (ShippedHost): keep it when this script moves to Release.
            "-p:LonniiShippedHost=true")

dotnet publish "$root\src\Lonnii.Api\Lonnii.Api.csproj" @common -o "$publish\Api"
if ($LASTEXITCODE -ne 0) { throw "API publish failed" }

# The till updater first, into the client's folder: same runtime, so only its own few files are added,
# and the client's publish then wins any file both share.
dotnet publish "$root\src\Lonnii.Updater\Lonnii.Updater.csproj" @common -o "$publish\Client"
if ($LASTEXITCODE -ne 0) { throw "Updater publish failed" }

dotnet publish "$root\src\Lonnii.Client\Lonnii.Client.csproj" @common -o "$publish\Client"
if ($LASTEXITCODE -ne 0) { throw "Client publish failed" }

# A publish once produced an empty compiled-XAML resource (12 bytes) and the app died at startup;
# refuse to package that. Checked by a small .NET script: this PowerShell cannot load a ReadyToRun DLL.
dotnet run "$PSScriptRoot\check-client-xaml.cs" -- "$publish\Client\Lonnii.Client.dll"
if ($LASTEXITCODE -ne 0) { throw "Client XAML resources are missing or empty - rebuild" }

# Refuse to package an API built without the shop licence rules: it would trust lonnii.db and
# appsettings.json again. The project stamps a "LonniiShippedHost" assembly attribute only in that
# build; searched as bytes because Windows PowerShell cannot load a .NET 10 assembly's types.
$apiBytes = [IO.File]::ReadAllBytes("$publish\Api\Lonnii.Api.dll")
$apiText = [Text.Encoding]::ASCII.GetString($apiBytes)
if (-not $apiText.Contains("LonniiShippedHost")) {
    throw "Lonnii.Api was built without LONNII_SHIPPED_HOST - refusing to package it"
}

# Remote assistance: RustDesk's own signed Windows build, unmodified, pinned by SHA-256 (anything else is
# refused). Downloaded once into artifacts\vendor and reused. The client points it at our server itself
# (Services/RemoteAssistance.cs). Check a new version's digest on its GitHub release before changing these.
# 1.4.9, not 1.5.x: the version tested end to end with our server (2026-12-03).
$rustdeskVersion = "1.4.9"
$rustdeskSha256 = "eaedeb0088e687bf46f7c46a9c6ea5493ce51f3134dfd6acbedb47b5b9136274"
$vendor = Join-Path $root "artifacts\vendor"
New-Item -ItemType Directory -Force $vendor | Out-Null
$rustdesk = Join-Path $vendor "rustdesk-$rustdeskVersion-x86_64.exe"
if (-not (Test-Path $rustdesk) -or (Get-FileHash $rustdesk -Algorithm SHA256).Hash.ToLower() -ne $rustdeskSha256) {
    Invoke-WebRequest -UseBasicParsing -OutFile $rustdesk `
        "https://github.com/rustdesk/rustdesk/releases/download/$rustdeskVersion/rustdesk-$rustdeskVersion-x86_64.exe"
}
if ((Get-FileHash $rustdesk -Algorithm SHA256).Hash.ToLower() -ne $rustdeskSha256) {
    Remove-Item -Force $rustdesk
    throw "RustDesk download does not match its pinned SHA-256 - refusing to package it"
}
New-Item -ItemType Directory -Force "$publish\Assistance" | Out-Null
# Its own versioned name: an update never has to overwrite a copy that may be running, and a pinned older
# version still replaces a newer one (the installer refuses to overwrite a file with an older version).
Copy-Item $rustdesk "$publish\Assistance\rustdesk-$rustdeskVersion-x86_64.exe"
(Get-Content -Raw "$PSScriptRoot\assistance\LISEZ-MOI.txt" -Encoding UTF8).
    Replace("__RUSTDESK_VERSION__", $rustdeskVersion).Replace("__RUSTDESK_SHA256__", $rustdeskSha256) |
    Out-File "$publish\Assistance\LISEZ-MOI.txt" -Encoding utf8

# Never ship development settings.
Remove-Item -Force -ErrorAction SilentlyContinue "$publish\Api\appsettings.Development.json"

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
          "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
          "$env:ProgramFiles\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 not found: winget install JRSoftware.InnoSetup" }

& $iscc "/DAppVersion=$Version" "/DPublishDir=$publish" "$PSScriptRoot\lonnii.iss"
if ($LASTEXITCODE -ne 0) { throw "Installer compile failed" }

# The throwaway configuration's intermediate folders are not needed afterwards.
Get-ChildItem "$root\src" -Directory -Recurse -Filter $config | Where-Object { $_.Parent.Name -in "bin", "obj" } |
    Remove-Item -Recurse -Force

Write-Host "`nInstaller: $root\artifacts\installer\LonniiBusiness-Setup-$Version.exe"
