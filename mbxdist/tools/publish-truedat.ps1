# Run after signing truedat.exe. By default only the local ZIPs and manifest are
# prepared. Use -DeployTo for a mapped folder or -Status to preview without writing.
param(
    [Parameter(Position = 0)]
    [string]$Folder = (Join-Path $PSScriptRoot '..\..\..\truedat\dist\truedat'),
    [ValidateNotNullOrEmpty()][string]$OutputFolder,
    [ValidateNotNullOrEmpty()][string]$DeployTo,
    [switch]$Status
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
Add-Type -AssemblyName System.IO.Compression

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
    $state = @{ Text = ''; Files = @{} }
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
        Write-Warning "Incomplete manifest at $path. All five packages will be refreshed."
        $state.Files = @{}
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

$names = @('truedat.exe', 'essentia_streaming_extractor_music.exe', 'ffmpeg.exe', 'ffprobe.exe', 'fpcalc.exe')
$files = foreach ($name in $names) {
    $item = Get-DistributionFile (Join-Path $root $name)
    if (!$item -or $item.Length -le 0 -or $item.Length -gt 256MB) { throw "Missing or invalid $name." }
    $stream = [IO.File]::OpenRead($item.FullName)
    try {
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($item.FullName)
        if ($name -eq 'truedat.exe') {
            $signature = Get-AuthenticodeSignature -LiteralPath $item.FullName
            if ($signature.Status -ne 'Valid' -or $info.ProductName -cne 'truedat' -or
                $info.OriginalFilename -cne $name -or [string]::IsNullOrWhiteSpace($info.ProductVersion)) {
                throw 'Expected a signed TrueDat build. Run the TrueDat signing step first.'
            }
            # Windows PowerShell lacks the SHA-256 overload of GetCertHashString.
            $pins = @(Get-MBXDistPinnedThumbprints -AppInfoPath (Join-Path $PSScriptRoot '..\src\MBXDist.App\AppInfo.cs'))
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $pin = [BitConverter]::ToString($sha.ComputeHash($signature.SignerCertificate.RawData)).Replace('-', '') }
            finally { $sha.Dispose() }
            if ($pin -notin $pins) { throw 'MBXDist does not trust the signer of truedat.exe.' }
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

$json = [ordered]@{ schemaVersion = 1; files = $files } | ConvertTo-Json -Depth 4 -Compress
$utf8 = [Text.UTF8Encoding]::new($false)
if ($local.Text -cne $json) {
    Write-Host "Prepare   $stage\manifest.json"
    if (!$Status) { [IO.File]::WriteAllText((Join-Path $stage 'manifest.json'), $json, $utf8) }
}

# Trust the recorded ZIP hash and check its length without reading large files back.
# The old manifest stays in place until every changed ZIP has reached its destination.
if ($DeployTo -and !$Status -and ![IO.Directory]::Exists($target)) {
    [void][IO.Directory]::CreateDirectory($target)
}
$changed = $false
foreach ($entry in $files) {
    $name = $entry.fileName
    $old = $prior.Files[$name]
    $same = $old -and $old.zipSha256 -eq $entry.zipSha256 -and $old.zipSize -eq $entry.zipSize
    if ($DeployTo) {
        $path = Join-Path $target "$name.zip"
        $there = Get-DistributionFile $path
        # Compare the executable, so rebuilding the ZIP on another PC never
        # forces an upload of an unchanged helper. Retain the server ZIP's digest.
        $same = $old -and $there -and $old.sha256 -ceq $entry.sha256 -and $old.size -eq $entry.size -and
            $old.zipSize -gt 0 -and $old.zipSize -le 128MB -and $there.Length -eq $old.zipSize
        if ($same) {
            $entry.zipSize = $old.zipSize
            $entry.zipSha256 = $old.zipSha256.ToLowerInvariant()
        }
    }
    if ($same) { continue }
    $changed = $true
    Write-Host "Upload    $name.zip"
    if (!$DeployTo -or $Status) { continue }
    $source = [IO.File]::OpenRead((Join-Path $stage "$name.zip"))
    try {
        $output = [IO.File]::Create($path)
        try { $source.CopyTo($output) } finally { $output.Dispose() }
    }
    finally { $source.Dispose() }
    if ((Get-Item -LiteralPath $path -Force).Length -ne $entry.zipSize) { throw "Incomplete upload of $name.zip." }
}
if ($DeployTo) {
    $json = [ordered]@{ schemaVersion = 1; files = $files } | ConvertTo-Json -Depth 4 -Compress
}
if ($prior.Text -cne $json) {
    Write-Host 'Upload    manifest.json (last)'
    if ($DeployTo -and !$Status) {
        $remote = Join-Path $target 'manifest.json'
        [IO.File]::WriteAllText($remote, $json, $utf8)
        if ([IO.File]::ReadAllText($remote) -cne $json) { throw 'Incomplete manifest upload.' }
    }
}
elseif (!$changed) { Write-Host 'No upload needed.' }
