@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "MBXDIST_ROOT=%~dp0"
if not defined MBXDIST_STAGE_ROOT set "MBXDIST_STAGE_ROOT=S:\"

"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command ^
  "$ErrorActionPreference = 'Stop';" ^
  "$files = 'bin\publish\mbxdist.exe', 'README.txt', 'packaging\package.cmd', 'packaging\MBXDIST.lst', 'packaging\MBXDIST.sfx.txt';" ^
  "$sources = foreach ($file in $files) { Get-Item -LiteralPath (Join-Path $env:MBXDIST_ROOT $file) };" ^
  "$month = (Get-Date).ToString('yyMM', [Globalization.CultureInfo]::InvariantCulture);" ^
  "$folder = Join-Path $env:MBXDIST_STAGE_ROOT $month;" ^
  "[void][IO.Directory]::CreateDirectory($folder);" ^
  "foreach ($source in $sources) {" ^
  "  $target = Join-Path $folder $source.Name;" ^
  "  [IO.File]::Copy($source.FullName, $target, $true);" ^
  "  Write-Host ('Copied ' + $target);" ^
  "}"
exit /b %errorlevel%
