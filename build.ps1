<#
.SYNOPSIS
    Bouwt Yellow Spring SMTP Relay: solution, tests en MSI. De MSI komt in .\out.

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Version 1.2.0
    .\build.ps1 -SkipTests
#>
[CmdletBinding()]
param(
    [string] $Version = "1.0.0",
    [string] $Configuration = "Release",
    [switch] $SkipTests
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$root = $PSScriptRoot
$out = Join-Path $root "out"

function Invoke-Step([string] $Title, [scriptblock] $Command) {
    Write-Host ""
    Write-Host "==> $Title" -ForegroundColor Cyan
    & $Command
    if ($LASTEXITCODE -ne 0) {
        throw "$Title mislukt (exitcode $LASTEXITCODE)."
    }
}

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Versie moet de vorm x.y.z hebben (MSI-versie), bijvoorbeeld 1.2.0."
}

if (-not $IsWindows -and $PSVersionTable.PSEdition -eq "Core") {
    Write-Warning "De MSI kan alleen op Windows worden gebouwd (WiX Toolset)."
}

Push-Location $root
try {
    Invoke-Step "Restore" { dotnet restore YellowSpringSmtpRelay.sln }
    Invoke-Step "Build ($Configuration, versie $Version)" {
        dotnet build YellowSpringSmtpRelay.sln -c $Configuration --no-restore -p:Version=$Version
    }

    if (-not $SkipTests) {
        Invoke-Step "Tests" { dotnet test tests\Relay.Tests -c $Configuration --no-build }
    }

    Invoke-Step "MSI (publish service + beheertool, WiX)" {
        dotnet build installer\Relay.Installer -c $Configuration -p:ProductVersion=$Version
    }

    New-Item -ItemType Directory -Force -Path $out | Out-Null
    $msi = Get-ChildItem -Path (Join-Path $root "installer\Relay.Installer\bin") -Recurse -Filter "YellowSpringSmtpRelay-$Version.msi" |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $msi) {
        throw "MSI niet gevonden na de build."
    }

    Copy-Item $msi.FullName -Destination $out -Force
    Write-Host ""
    Write-Host "Klaar: $(Join-Path $out $msi.Name)" -ForegroundColor Green
}
finally {
    Pop-Location
}
