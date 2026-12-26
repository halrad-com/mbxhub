# Run after signing truedat.exe. By default only the local ZIPs and manifest are
# prepared. -DeployTo signs a changed list and publishes to a mapped folder.
# -Status previews changes without writing anything or using a private key.
param(
    [Parameter(Position = 0)]
    [string]$Folder,
    [ValidateNotNullOrEmpty()][string]$OutputFolder,
    [ValidateNotNullOrEmpty()][string]$DeployTo,
    [switch]$Status
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 can leave $PSScriptRoot empty during parameter binding.
if (-not $PSBoundParameters.ContainsKey('Folder')) {
    $Folder = Join-Path $PSScriptRoot '..\..\..\truedat\dist\truedat'
}

. (Join-Path $PSScriptRoot 'common.ps1')
Add-Type -AssemblyName System.IO.Compression
if ($PSVersionTable.PSEdition -eq 'Desktop') { Add-Type -AssemblyName System.Security }
else { Add-Type -AssemblyName System.Security.Cryptography.Pkcs }

$utf8 = [Text.UTF8Encoding]::new($false)
$pins = @(Get-MBXDistPinnedThumbprints -AppInfoPath (Join-Path $PSScriptRoot '..\src\MBXDist.App\AppInfo.cs'))
$sha256Oid = '2.16.840.1.101.3.4.2.1'

function Get-DistributionPin($Certificate) {
    # Windows PowerShell lacks the SHA-256 overload of GetCertHashString.
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($Certificate.RawData)).Replace('-', '') }
    finally { $sha.Dispose() }
}

function New-DistributionCms([string]$FileList) {
    $content = [Security.Cryptography.Pkcs.ContentInfo]::new($utf8.GetBytes($FileList))
    return [Security.Cryptography.Pkcs.SignedCms]::new($content, $true)
}

function Assert-DistributionSignature([string]$FileList, [string]$Base64) {
    $cms = New-DistributionCms $FileList
    $cms.Decode([Convert]::FromBase64String($Base64))
    if ($cms.SignerInfos.Count -ne 1 -or $cms.SignerInfos[0].DigestAlgorithm.Value -ne $sha256Oid -or
        !$cms.SignerInfos[0].Certificate -or (Get-DistributionPin ($cms.SignerInfos[0].Certificate)) -notin $pins) {
        throw 'Untrusted TrueDat list signature.'
    }
    $cms.CheckSignature($true)
}

function New-DistributionSignature([string]$FileList, $Publisher) {
    foreach ($store in 'CurrentUser', 'LocalMachine') {
        $cert = Get-Item -LiteralPath "Cert:\$store\My\$($Publisher.Thumbprint)" -ErrorAction SilentlyContinue
        if (!$cert -or !$cert.HasPrivateKey -or $cert.GetRawCertDataString() -cne $Publisher.GetRawCertDataString()) { continue }
        $cms = New-DistributionCms $FileList
        $signer = [Security.Cryptography.Pkcs.CmsSigner]::new($cert)
        $signer.IncludeOption = [Security.Cryptography.X509Certificates.X509IncludeOption]::EndCertOnly
        $signer.DigestAlgorithm = [Security.Cryptography.Oid]::new($sha256Oid)
        $cms.ComputeSignature($signer, $false)
        $encoded = [Convert]::ToBase64String($cms.Encode())
        Assert-DistributionSignature $FileList $encoded
        return $encoded
    }
    throw 'Connect the signing token for truedat.exe and try again.'
}

function Get-DistributionFile([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        $item = Get-Item -LiteralPath $Path -Force
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Expected a regular file at $Path."
        }
        return $item
    }
}

function Read-DistributionManifest([string]$Directory) {
    $path = Join-Path $Directory 'manifest.json'
    $state = @{ Text = ''; Files = @{}; SignedList = $null }
    $item = Get-DistributionFile $path
    if (!$item) { return $state }
    if ($item.Length -gt 64KB) { throw "Oversized manifest at $path." }
    $state.Text = [IO.File]::ReadAllText($path)
    try {
        $old = ConvertFrom-Json -InputObject $state.Text
        if ($old.schemaVersion -ne 1) { throw 'Unknown manifest version.' }
        foreach ($entry in $old.files) {
            if ($entry.zipSha256 -match '^[0-9a-f]{64}$') { $state.Files[$entry.fileName] = $entry }
        }
    }
    catch {
        Write-Warning "Incomplete manifest at $path. All packages will be refreshed."
        $state.Files = @{}
        return $state
    }
    if ($null -ne $old.PSObject.Properties['signature']) {
        # Preserve the exact JSON bytes signed by this script, including date formatting.
        if ($state.Text -cnotmatch '\A\{"schemaVersion":1,"files":(\[.*\]),"signature":"([A-Za-z0-9+/=]+)"\}\z') {
            throw "Invalid signed manifest at $path."
        }
        $state.SignedList = $Matches[1]
        Assert-DistributionSignature $state.SignedList $Matches[2]
    }
    return $state
}

function Write-DistributionZip($Stream, [string]$Name, [string]$Path, [datetime]$Modified) {
    $Stream.Position = 0
    $output = [IO.File]::Create($Path)
    try {
        $zip = [IO.Compression.ZipArchive]::new($output, [IO.Compression.ZipArchiveMode]::Create)
        try {
            $entry = $zip.CreateEntry($Name, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]$Modified
            $content = $entry.Open()
            try { $Stream.CopyTo($content) } finally { $content.Dispose() }
        }
        finally { $zip.Dispose() }
    }
    finally { $output.Dispose() }
}

if ($Status) { Write-Host 'Preview only. No files will be written.' }
elseif (!$DeployTo) { Write-Host 'Preparing local packages only. Upload the listed files in order.' }
$root = (Resolve-Path -LiteralPath $Folder).ProviderPath.TrimEnd('\')
if (!$OutputFolder) { $OutputFolder = Join-Path (Split-Path -Parent $root) 'mbxdist' }
$stage = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputFolder).TrimEnd('\')
if (($stage + '\').StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Keep the staged packages outside the TrueDat source folder.'
}
$local = Read-DistributionManifest $stage
$prior = $local
if ($DeployTo) {
    $target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DeployTo).TrimEnd('\')
    if ($target -in @($root, $stage) -or [IO.File]::Exists($target)) {
        throw 'Choose a separate deployment folder.'
    }
    if (![IO.Directory]::Exists($target) -and ![IO.Directory]::Exists((Split-Path -Parent $target))) {
        throw "Cannot find the deployment parent folder. Check the drive mapping for $target."
    }
    $prior = Read-DistributionManifest $target
    Write-Host "Destination  $target"
}

$layoutPath = Join-Path $PSScriptRoot '..\src\MBXDist.Core\Embedded\mbxhub.manifest.json'
$layout = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($layoutPath))
$resources = @($layout.resources | Where-Object { $_.group -ceq 'truedat' })
$program = @($resources | Where-Object { $_.role -ceq 'truedat' })
if ($program.Count -ne 1 -or !$program[0].authenticode) { throw 'The manifest must require signed TrueDat.' }
$names = @(foreach ($resource in $resources) {
    Assert-MBXDistName -Value $resource.filename -Label 'TrueDat filename'
    if ([IO.Path]::GetExtension($resource.filename) -ine '.exe') { throw 'Expected TrueDat executable names.' }
    $resource.filename
})
if (@($names | Sort-Object -Unique).Count -ne $names.Count) { throw 'Duplicate TrueDat filename.' }

$files = foreach ($name in $names) {
    $item = Get-DistributionFile (Join-Path $root $name)
    if (!$item -or $item.Length -le 0 -or $item.Length -gt 256MB) { throw "Missing or invalid $name." }
    $stream = [IO.File]::OpenRead($item.FullName)
    try {
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($item.FullName)
        if ($name -ceq $program[0].filename) {
            $signature = Get-AuthenticodeSignature -LiteralPath $item.FullName
            if ($signature.Status -ne 'Valid' -or $info.ProductName -cne 'truedat' -or
                $info.OriginalFilename -cne $name -or [string]::IsNullOrWhiteSpace($info.ProductVersion)) {
                throw 'Expected a signed TrueDat build. Run the TrueDat signing step first.'
            }
            $publisher = $signature.SignerCertificate
            if ((Get-DistributionPin $publisher) -notin $pins) { throw 'MBXDist does not trust the signer of truedat.exe.' }
        }
        $hash = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $modified = [IO.File]::GetLastWriteTimeUtc($item.FullName)
        $path = Join-Path $stage "$name.zip"
        $cached = Get-DistributionFile $path
        $old = $local.Files[$name]
        $reuse = $old -and $old.sha256 -eq $hash -and $old.size -eq $stream.Length -and
            $cached -and $cached.Length -eq $old.zipSize -and
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -eq $old.zipSha256
        $zipSize = 0
        $zipHash = ''
        if ($reuse) {
            $zipSize = $cached.Length
            $zipHash = $old.zipSha256.ToLowerInvariant()
        }
        else {
            Write-Host "Compress  $name.zip"
            if (!$Status) {
                [void][IO.Directory]::CreateDirectory($stage)
                Write-DistributionZip $stream $name $path $modified
                $zipSize = (Get-Item -LiteralPath $path).Length
                $zipHash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        }
        if ($zipSize -gt 128MB) { throw "$name.zip exceeds the MBXDist download limit." }
        [ordered]@{
            fileName = $name
            version = '{0}.{1}.{2}.{3}' -f $info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart
            productVersion = [string]$info.ProductVersion
            size = $stream.Length
            sha256 = $hash
            modifiedUtc = $modified.ToString('o')
            zipSize = $zipSize
            zipSha256 = $zipHash
        }
    }
    finally { $stream.Dispose() }
}

# A different ZIP already on the server can contain exactly the same program.
# Decide which bytes will actually be served before signing or uploading anything.
$localList = ConvertTo-Json -InputObject $files -Depth 4 -Compress
$localJson = '{"schemaVersion":1,"files":' + $localList + '}'
if ($local.SignedList -ceq $localList) { $localJson = $local.Text }

# A mapped drive can take a few seconds to show a completed write. Retry only
# the read. Never open the destination for writing again during verification.
function Test-UploadedZip([string]$Path, $Entry, $Published, [switch]$AfterUpload) {
    foreach ($delay in 0, 1, 2, 4, 8) {
        if ($delay) {
            Write-Host "Retry     $($Entry.fileName).zip verification in $delay s ($reason)"
            Start-Sleep -Seconds $delay
        }
        try {
            $there = Get-DistributionFile $Path
            # Reuse the published ZIP even if another PC compressed the same EXE differently.
            if ($Published -and $there -and $Published.sha256 -ceq $Entry.sha256 -and
                $Published.size -eq $Entry.size -and $Published.zipSize -gt 0 -and
                $Published.zipSize -le 128MB -and $there.Length -eq $Published.zipSize) {
                $Entry.zipSize = $Published.zipSize
                $Entry.zipSha256 = $Published.zipSha256.ToLowerInvariant()
                return $true
            }

            if ($there -and $Entry.zipSize -gt 0 -and $there.Length -eq $Entry.zipSize) {
                # After our own write, check the final length. On resume the writer
                # is unknown, so verify the bytes before skipping an unlisted ZIP.
                if ($AfterUpload) { return $true }
                return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Entry.zipSha256
            }
            if (!$AfterUpload) { return $false }
            $reason = if ($there) { "$($there.Length) of $($Entry.zipSize) bytes" } else { 'file not visible' }
        }
        catch [IO.IOException], [System.Management.Automation.ItemNotFoundException] {
            $reason = $_.Exception.Message
        }
    }
    throw "Could not verify $Path ($reason). The remote manifest was not changed. Rerun deploy-truedat.cmd to resume."
}

$changes = @(foreach ($entry in $files) {
    $name = $entry.fileName
    $old = $prior.Files[$name]
    $same = $old -and $old.zipSha256 -eq $entry.zipSha256 -and $old.zipSize -eq $entry.zipSize
    if ($DeployTo) {
        $path = Join-Path $target "$name.zip"
        $published = if ($prior.SignedList) { $old }
        $same = Test-UploadedZip -Path $path -Entry $entry -Published $published
        if ($same) { Write-Host "Skip      $name.zip (already uploaded)" }
    }
    if (!$same) { $entry }
})

$json = $localJson
if ($DeployTo) {
    $list = ConvertTo-Json -InputObject $files -Depth 4 -Compress
    if ($prior.SignedList -ceq $list) { $json = $prior.Text }
    elseif ($local.SignedList -ceq $list) { $json = $local.Text }
    else {
        Write-Host 'Sign      TrueDat file list'
        $json = $null
        if (!$Status) {
            $encoded = New-DistributionSignature $list $publisher
            $json = '{"schemaVersion":1,"files":' + $list + ',"signature":"' + $encoded + '"}'
            if ($utf8.GetByteCount($json) -gt 64KB) { throw 'The signed TrueDat manifest exceeds 64 KB.' }
        }
    }
    if ($json -and $list -ceq $localList) { $localJson = $json }
}

if ($local.Text -cne $localJson) {
    Write-Host "Prepare   $stage\manifest.json"
    if (!$Status) { [IO.File]::WriteAllText((Join-Path $stage 'manifest.json'), $localJson, $utf8) }
}
if ($DeployTo -and !$Status -and ![IO.Directory]::Exists($target)) {
    [void][IO.Directory]::CreateDirectory($target)
}

# The previous manifest stays in place until every changed ZIP has arrived.
foreach ($entry in $changes) {
    $name = $entry.fileName
    Write-Host "Upload    $name.zip"
    if (!$DeployTo -or $Status) { continue }
    $path = Join-Path $target "$name.zip"
    $source = [IO.File]::OpenRead((Join-Path $stage "$name.zip"))
    try {
        $output = [IO.File]::Create($path)
        try { $source.CopyTo($output) } finally { $output.Dispose() }
    }
    finally { $source.Dispose() }
    $null = Test-UploadedZip -Path $path -Entry $entry -AfterUpload
}
if ($prior.Text -cne $json) {
    Write-Host 'Upload    manifest.json (last)'
    if ($DeployTo -and !$Status) {
        $remote = Join-Path $target 'manifest.json'
        [IO.File]::WriteAllText($remote, $json, $utf8)
        if ([IO.File]::ReadAllText($remote) -cne $json) { throw 'Incomplete manifest upload.' }
    }
}
elseif (!$changes.Count) { Write-Host 'No upload needed.' }
