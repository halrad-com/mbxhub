#Requires -Version 7.0
<#
.SYNOPSIS
Build the internal MBXDist client for Peer and Folder installs.
.EXAMPLE
.\build.ps1 -Test
#>
[CmdletBinding()]
param(
    [switch]$Test,
    [string]$OfflineRestoreSource
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'tools/common.ps1')

# Resolve global.json from the solution directory even when called from elsewhere.
Push-Location -LiteralPath $PSScriptRoot
try {
    $restore = @()
    if ($OfflineRestoreSource) {
        $source = Resolve-MBXDistAbsoluteRoot -Path $OfflineRestoreSource -Label 'Offline restore source'
        if (-not (Test-Path -LiteralPath $source -PathType Container)) {
            throw "Offline restore source does not exist: $source"
        }
        $restore = @("-p:RestoreSources=$source", '-p:NuGetAudit=false')
    }

    # The solution tests exercise published channels as well as local sources.
    # Keep their catalog-bearing assemblies separate from the internal client.
    if ($Test) {
        Write-Host 'Testing MBXDist in Release...'
        & dotnet test MBXDist.sln -c Release --nologo --artifacts-path bin/tests @restore
        if ($LASTEXITCODE -ne 0) { throw "MBXDist tests failed (exit $LASTEXITCODE)." }
    }

    Write-Host 'Publishing the internal Windows x64 client...'
    $stage = Join-Path $PSScriptRoot 'bin/internal/stage'
    $publish = @(
        'publish', 'src/MBXDist.App/MBXDist.App.csproj',
        '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
        '-p:MBXDistPublish=true', '-p:MBXDistInternal=true',
        '--artifacts-path', 'bin/internal/artifacts', '--output', $stage, '--nologo'
    )
    & dotnet @publish @restore
    if ($LASTEXITCODE -ne 0) { throw "MBXDist publish failed (exit $LASTEXITCODE)." }

    $candidate = Join-Path $stage 'mbxdist.exe'
    $expected = Get-MBXDistAppVersion -AppInfoPath 'src/MBXDist.App/AppInfo.cs'
    $output = & $candidate version --json | Out-String
    if ($LASTEXITCODE -ne 0 -or ($output | ConvertFrom-Json).version -ne $expected) {
        throw "The published client failed its version check. Expected $expected. Got $output"
    }

    # Replace only the internal EXE, and only after the candidate launches.
    $target = Join-Path $PSScriptRoot 'bin/publish/mbxdist.exe'
    [void][System.IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    [System.IO.File]::Move($candidate, $target, $true)
    Write-Host "MBXDist $expected (internal, requires .NET 10 Desktop Runtime x64)"
    Write-Host $target
}
finally {
    Pop-Location
}
