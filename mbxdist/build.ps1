#Requires -Version 5.1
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
        # Windows PowerShell 5.1 lacks Path.IsPathFullyQualified.
        if ($OfflineRestoreSource -notmatch '^(?:[A-Za-z]:[\\/]|[\\/]{2}[^\\/]+[\\/][^\\/]+)') {
            throw 'Offline restore source must be an absolute path.'
        }
        $source = [System.IO.Path]::GetFullPath($OfflineRestoreSource)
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
    if ([System.IO.File]::Exists($target)) {
        [System.IO.File]::Replace($candidate, $target, [System.Management.Automation.Language.NullString]::Value)
    }
    else {
        [System.IO.File]::Move($candidate, $target)
    }
    Write-Host "MBXDist $expected (internal, requires .NET 10 Desktop Runtime x64)"
    Write-Host $target
}
finally {
    Pop-Location
}
