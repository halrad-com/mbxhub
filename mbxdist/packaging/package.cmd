@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Use this folder for inputs and output. Name the package for the local month and staged Hub build.

rem Use the same SignTool environment and hardware token as sign.cmd.
call "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\Common7\Tools\VsDevCmd.bat" >nul || (
  echo Cannot load the Visual Studio tools for signing.
  pause
  exit /b 1
)

pushd "%~dp0" || exit /b 1
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command ^
  "$ErrorActionPreference = 'Stop';" ^
  "$rar = Join-Path $env:ProgramFiles 'WinRAR\Rar.exe';" ^
  "if (!(Test-Path -LiteralPath $rar -PathType Leaf)) { throw 'WinRAR is required.' };" ^
  "$signTool = (Get-Command signtool.exe -CommandType Application -ErrorAction Stop).Source;" ^
  "$hub = Get-Item -LiteralPath 'publish\mb_MBXHub.dll';" ^
  "$version = ([string]$hub.VersionInfo.ProductVersion).Split('+')[0];" ^
  "if ($version -notmatch '^[0-9]+(?:\.[0-9]+){3}(?:-[A-Za-z0-9._-]+)?$') { throw 'Invalid Hub product version in publish\mb_MBXHub.dll.' };" ^
  "$month = (Get-Date).ToString('yyMM', [Globalization.CultureInfo]::InvariantCulture);" ^
  "$sfx = Get-Content -LiteralPath 'MBXDIST.sfx.txt' -Raw;" ^
  "$title = [regex]::Match($sfx, '(?m)^Title=(?<name>MBXDIST_[^\r\n]+)');" ^
  "if (!$title.Success) { throw 'Expected a Title=MBXDIST_ entry in MBXDIST.sfx.txt.' };" ^
  "$name = 'MBXDIST_' + $month + '_' + $version;" ^
  "$output = Join-Path $PWD ($name + '.exe');" ^
  "if (Test-Path -LiteralPath $output) { throw ($output + ' already exists. Move or rename the existing package first.') };" ^
  "$inputs = Get-Content -LiteralPath 'MBXDIST.lst' | ForEach-Object { ($_ -replace '//.*','').Trim() } | Where-Object { $_ };" ^
  "if (!$inputs) { throw 'MBXDIST.lst is empty.' };" ^
  "foreach ($item in $inputs) { if (!(Test-Path -LiteralPath $item)) { throw ('Missing input: ' + $item) } };" ^
  "$id = 'MBXDIST-' + [guid]::NewGuid().ToString('N');" ^
  "$stage = Join-Path ([IO.Path]::GetTempPath()) ($id + '.exe');" ^
  "$partial = Join-Path $PWD ($id + '.partial');" ^
  "function Invoke-MbxFileStep([scriptblock]$work) {" ^
  "  for ($attempt = 0; ; $attempt++) {" ^
  "    try { & $work; return } catch {" ^
  "      if (($_.Exception.GetBaseException().HResult -band 0xffff) -notin 32,33 -or $attempt -ge 60) { throw };" ^
  "      if ($attempt -eq 0) { Write-Host 'Waiting up to 15 seconds for a file lock to clear...' };" ^
  "      Start-Sleep -Milliseconds 250;" ^
  "    }" ^
  "  }" ^
  "};" ^
  "$comment = [IO.Path]::GetTempFileName();" ^
  "try {" ^
  "  [IO.File]::WriteAllText($comment, $sfx.Replace($title.Groups['name'].Value, $name), [Text.Encoding]::ASCII);" ^
  "  Write-Host ('Packaging ' + $name + '.exe');" ^
  "  & $rar a -cfg- -sfx -s -m3 -md32m -rr3 -k ('-z' + $comment) $stage '@MBXDIST.lst';" ^
  "  if ($LASTEXITCODE -ne 0) { throw ('WinRAR failed with exit code ' + $LASTEXITCODE) };" ^
  "  Invoke-MbxFileStep { [IO.File]::Open($stage, 'Open', 'ReadWrite', 'None').Dispose() };" ^
  "  Write-Host ('Signing ' + $name + '.exe with HALRAD LLC...');" ^
  "  & $signTool sign /a /n 'Halrad LLC' /d 'MBXHub All-in-One Installer' /du 'https://mbxhub.com/' /fd sha256 /tr 'http://timestamp.sectigo.com' /td sha256 $stage;" ^
  "  if ($LASTEXITCODE -ne 0) { throw ('Package signing or timestamping failed with exit code ' + $LASTEXITCODE) };" ^
  "  Invoke-MbxFileStep { [IO.File]::Open($stage, 'Open', 'Read', 'Read').Dispose() };" ^
  "  & $signTool verify /pa /v /tw $stage;" ^
  "  if ($LASTEXITCODE -ne 0) { throw ('Package signature verification failed with exit code ' + $LASTEXITCODE) };" ^
  "  $hash = (Get-FileHash -LiteralPath $stage -Algorithm SHA256).Hash;" ^
  "  Write-Host ('Copying signed package to ' + $PWD);" ^
  "  Invoke-MbxFileStep { [IO.File]::Copy($stage, $partial) };" ^
  "  $copied = Invoke-MbxFileStep { (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash };" ^
  "  if ($copied -ne $hash) { throw 'Copied package failed SHA-256 verification.' };" ^
  "  Invoke-MbxFileStep { [IO.File]::Move($partial, $output) };" ^
  "  Write-Host ('Created ' + $output);" ^
  "  Write-Host ('SHA-256  ' + $hash);" ^
  "} finally {" ^
  "  foreach ($file in $comment, $stage, $partial) {" ^
  "    try { [IO.File]::Delete($file) } catch { Write-Warning ('Could not remove temporary file: ' + $file) }" ^
  "  }" ^
  "}"
set "rc=%errorlevel%"
popd
pause
exit /b %rc%
