# Sign a local test authorization. This does not build, sign or deploy an executable.
[CmdletBinding()]
param(
    [string]$Folder = 'C:\test\MBXDist-PPE',
    [string]$MusicBeeRoot = 'C:\test\MB3',
    [ValidateRange(1024, 65535)][int]$Port = 8765,
    [ValidateRange(1, 168)][int]$Hours = 24
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
if ($PSVersionTable.PSEdition -eq 'Desktop') { Add-Type -AssemblyName System.Security }
else { Add-Type -AssemblyName System.Security.Cryptography.Pkcs }

function Resolve-PpeDirectory([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    if (!$item.PSIsContainer -or $item.FullName -notmatch '^[A-Za-z]:\\.' -or
        [IO.DriveInfo]::new($item.Root.FullName).DriveType -ne [IO.DriveType]::Fixed) {
        throw "Choose a dedicated local folder for PPE: $Path"
    }
    for ($parent = $item; $parent; $parent = $parent.Parent) {
        if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "PPE cannot use a linked folder: $($parent.FullName)"
        }
    }
    return $item.FullName.TrimEnd('\')
}

$client = Resolve-PpeDirectory $Folder
$musicBee = Resolve-PpeDirectory $MusicBeeRoot
if (![IO.File]::Exists((Join-Path $musicBee 'MusicBee.exe')) -or
    ![IO.Directory]::Exists((Join-Path $musicBee 'Plugins'))) {
    throw "Choose the test MusicBee installation containing MusicBee.exe and Plugins: $musicBee"
}
[void](Resolve-PpeDirectory (Join-Path $musicBee 'Plugins'))
$path = Join-Path $client 'mbxdist.ppe.json'
$pins = @(Get-MBXDistPinnedThumbprints -AppInfoPath (Join-Path $PSScriptRoot '..\src\MBXDist.App\AppInfo.cs'))
$issued = [DateTime]::UtcNow
$expires = $issued.AddHours($Hours)
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $publisher = Get-ChildItem -LiteralPath 'Cert:\CurrentUser\My', 'Cert:\LocalMachine\My' |
        Where-Object {
            $_.HasPrivateKey -and $_.NotBefore.ToUniversalTime() -le $issued -and
            $_.NotAfter.ToUniversalTime() -ge $expires -and
            [BitConverter]::ToString($sha.ComputeHash($_.RawData)).Replace('-', '') -in $pins
        } | Select-Object -First 1
}
finally { $sha.Dispose() }
if (!$publisher) { throw 'Connect the MBXDist signing token. Its pinned certificate must be valid for the full PPE session.' }

$settings = [ordered]@{
    schemaVersion = 1
    purpose = 'MBXDist.PPE'
    issuedUtc = $issued.ToString('o')
    expiresUtc = $expires.ToString('o')
    clientDirectory = $client
    musicBeeRoot = $musicBee
    port = $Port
} | ConvertTo-Json -Compress

Write-Host "PPE server    http://127.0.0.1:$Port/"
Write-Host "Test client   $client"
Write-Host "MusicBee      $musicBee"
Write-Host "Expires UTC   $($expires.ToString('u'))"
Write-Host "Signer        $($publisher.Subject)"

# Sign the exact JSON bytes that will be embedded in the envelope.
$utf8 = [Text.UTF8Encoding]::new($false)
$content = [Security.Cryptography.Pkcs.ContentInfo]::new($utf8.GetBytes($settings))
$cms = [Security.Cryptography.Pkcs.SignedCms]::new($content, $true)
$signer = [Security.Cryptography.Pkcs.CmsSigner]::new($publisher)
$signer.IncludeOption = [Security.Cryptography.X509Certificates.X509IncludeOption]::EndCertOnly
$signer.DigestAlgorithm = [Security.Cryptography.Oid]::new('2.16.840.1.101.3.4.2.1')
$cms.ComputeSignature($signer, $false)
$bytes = $cms.Encode()
$verified = [Security.Cryptography.Pkcs.SignedCms]::new($content, $true)
$verified.Decode($bytes)
$verified.CheckSignature($true)
$json = '{"settings":' + $settings + ',"signature":"' + [Convert]::ToBase64String($bytes) + '"}'
if ($utf8.GetByteCount($json) -gt 65536) { throw 'The PPE configuration is too large.' }
$temp = Join-Path $client ('.ppe-' + [Guid]::NewGuid().ToString('N') + '.tmp')
try {
    [IO.File]::WriteAllText($temp, $json, $utf8)
    if ([IO.File]::Exists($path)) { [IO.File]::Replace($temp, $path, [System.Management.Automation.Language.NullString]::Value) }
    else { [IO.File]::Move($temp, $path) }
}
finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
Write-Host "Signed        $path"
if ([IO.File]::Exists((Join-Path $client 'mbxdist.exe'))) {
    Write-Host "Launch        ""$client\mbxdist.exe"" gui --ppe"
}
