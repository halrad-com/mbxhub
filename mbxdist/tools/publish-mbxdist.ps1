# Publish the already signed single-file build. The public marker goes up last.
param(
    [Parameter(Mandatory = $true)][ValidateNotNullOrEmpty()][string]$DeployTo,
    [switch]$Status
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')

# The EXE has four numeric fields. The client treats omitted fields as zero.
function ConvertTo-MBXDistFileVersion([string]$Value) {
    Assert-MBXDistVersion -Value $Value
    $parts = $Value.Split('.')
    if ($parts.Count -gt 4) { throw "Invalid installer version '$Value'." }
    return [version](($parts + @('0', '0', '0'))[0..3] -join '.')
}

$appInfo = Join-Path $PSScriptRoot '..\src\MBXDist.App\AppInfo.cs'
$version = Get-MBXDistAppVersion -AppInfoPath $appInfo
$expected = ConvertTo-MBXDistFileVersion $version
$source = Join-Path $PSScriptRoot '..\bin\publish\mbxdist.exe'
if (![IO.File]::Exists($source)) { throw 'Run build-mbxdist.cmd and sign.cmd first.' }
$exe = Get-Item -LiteralPath $source
if ($exe.Length -le 0 -or $exe.Length -gt 64MB) { throw 'Invalid MBXDist download size.' }
$hash = (Get-FileHash -LiteralPath $exe.FullName -Algorithm SHA256).Hash
$info = $exe.VersionInfo
$stamp = [version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart)
if ($info.ProductName -cne 'mbxdist' -or $info.OriginalFilename -cne 'mbxdist.dll' -or $stamp -ne $expected) {
    throw "Expected MBXDist $version. Run build-mbxdist.cmd and sign.cmd first."
}

$signature = Get-AuthenticodeSignature -LiteralPath $exe.FullName
if ($signature.Status -ne 'Valid') { throw 'Run sign.cmd to sign and verify mbxdist.exe first.' }
# Windows PowerShell 5.1 lacks the SHA-256 overload of GetCertHashString.
$sha = [Security.Cryptography.SHA256]::Create()
try { $pin = [BitConverter]::ToString($sha.ComputeHash($signature.SignerCertificate.RawData)).Replace('-', '') }
finally { $sha.Dispose() }
if ($pin -notin @(Get-MBXDistPinnedThumbprints -AppInfoPath $appInfo)) {
    throw 'MBXDist does not trust the signer of mbxdist.exe.'
}

$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DeployTo)
if (![IO.Directory]::Exists($root) -and ![IO.Directory]::Exists((Split-Path -Parent $root))) {
    throw "Cannot find the downloads folder. Check the drive mapping for $root."
}
$directory = Join-Path $root $version
$destination = Join-Path $directory 'mbxdist.exe'
$marker = Join-Path $root 'latest.txt'
$current = if ([IO.File]::Exists($marker)) { [IO.File]::ReadAllText($marker).Trim() }
if ($current -and (ConvertTo-MBXDistFileVersion $current) -gt $expected) {
    throw "The site already offers MBXDist $current. Refusing to roll back to $version."
}

if ($Status) { Write-Host 'Preview only. No files will be written.' }
Write-Host "MBXDist $version  $root"
if ([IO.File]::Exists($destination)) {
    if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $hash) {
        throw "Different bytes already exist for MBXDist $version. Bump AppInfo.Version, rebuild and sign."
    }
    Write-Host 'The signed installer already matches.'
}
else {
    Write-Host "Upload    $version\mbxdist.exe"
    if (!$Status) {
        [void][IO.Directory]::CreateDirectory($directory)
        $temporary = Join-Path $directory ('.mbxdist-' + [Guid]::NewGuid().ToString('N') + '.tmp')
        try {
            [IO.File]::Copy($exe.FullName, $temporary)
            if ((Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash -ne $hash) {
                throw 'The uploaded MBXDist file failed verification. The version marker was not changed.'
            }
            [IO.File]::Move($temporary, $destination)
        }
        finally {
            if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
        }
    }
}

if ($current -cne $version) {
    Write-Host "Publish   latest.txt -> $version"
    if (!$Status) {
        [IO.File]::WriteAllText($marker, $version, [Text.Encoding]::ASCII)
        if ([IO.File]::ReadAllText($marker) -cne $version) { throw 'Could not verify latest.txt.' }
    }
}
else { Write-Host 'The version marker is current.' }
