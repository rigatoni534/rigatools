$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$portable = Join-Path $env:USERPROFILE '.dotnet10\dotnet.exe'
$dotnet = if (Test-Path $portable) { $portable } else { 'dotnet' }

$env:DOTNET_ROOT = Split-Path -Parent $dotnet
$env:PATH = "$(Split-Path -Parent $dotnet);$env:PATH"

& $dotnet build (Join-Path $root 'Rigatools.Installer\Rigatools.Installer.wixproj') -c Release
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$msi = Join-Path $root 'Rigatools.Installer\bin\x64\Release\Rigatools.msi'
if (-not (Test-Path $msi)) {
    throw "The MSI was not found at $msi."
}

Get-Item $msi | Select-Object FullName, Length
