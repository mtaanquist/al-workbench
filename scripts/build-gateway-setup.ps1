# Builds the on-premises gateway's setup program (#1778) from a published gateway,
# for release.yml and staging.yml alike. Inno Setup is installed at a pinned version
# so two runs of the same commit build the same setup program; bump the version here
# on purpose, and try the result on a test server, rather than taking whatever
# Chocolatey serves that day.
#
#   pwsh scripts/build-gateway-setup.ps1 -Version 12.6.0 -SourceDir out -OutputDir setup-out
#
# release.yml installs first (-InstallOnly) and builds later (-NoInstall), so no third-party
# installer runs while the job is signed in for code signing.
#
# Writes <OutputDir>\ALWorkbench.Gateway.Setup.exe and prints its full path last.
# Signing and hashing are the caller's: release.yml signs the file before hashing it.
[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Build')] [string] $Version,
    [Parameter(Mandatory, ParameterSetName = 'Build')] [string] $SourceDir,
    [Parameter(Mandatory, ParameterSetName = 'Build')] [string] $OutputDir,
    [Parameter(ParameterSetName = 'Build')] [switch] $NoInstall,
    [Parameter(Mandatory, ParameterSetName = 'Install')] [switch] $InstallOnly
)

$ErrorActionPreference = 'Stop'
$InnoSetupVersion = '6.7.1'

if (-not $NoInstall) {
    choco install innosetup --version $InnoSetupVersion --allow-downgrade -y --no-progress
    if ($LASTEXITCODE -ne 0) { throw "Installing Inno Setup $InnoSetupVersion failed (exit code $LASTEXITCODE)." }
}
if ($InstallOnly) { return }

# Inno Setup's own uninstall entry says which version is installed and where. ISCC.exe carries
# no usable version resource (it reads 0.0.0.0), so its file version can't be the check.
$inno = Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup *_is1',
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup *_is1' -ErrorAction SilentlyContinue |
    Select-Object -First 1
if (-not $inno) { throw "Inno Setup was not found after installing it." }
# A runner image can carry another Inno Setup; refuse it rather than build with a version
# nobody pinned.
if ($inno.DisplayVersion -notlike "$InnoSetupVersion*") {
    throw "Expected Inno Setup $InnoSetupVersion, found $($inno.DisplayVersion) at $($inno.InstallLocation)."
}
$iscc = Get-Item (Join-Path $inno.InstallLocation 'ISCC.exe') -ErrorAction SilentlyContinue
if (-not $iscc) { throw "Inno Setup's compiler (ISCC.exe) was not found in $($inno.InstallLocation)." }
Write-Host "Using $($iscc.FullName) (Inno Setup $($inno.DisplayVersion))"

$source = (Resolve-Path $SourceDir).Path
New-Item -ItemType Directory -Force $OutputDir | Out-Null
$output = (Resolve-Path $OutputDir).Path
$script = Join-Path $PSScriptRoot '..\ALWorkbench.Gateway\setup\gateway.iss'

& $iscc.FullName /Qp "/DAppVersion=$Version" "/DSourceDir=$source" "/DOutputDir=$output" $script
if ($LASTEXITCODE -ne 0) { throw "Building the setup program failed (exit code $LASTEXITCODE)." }

$setup = Join-Path $output 'ALWorkbench.Gateway.Setup.exe'
if (-not (Test-Path $setup)) { throw "The setup program was not written to $setup." }
$setup
