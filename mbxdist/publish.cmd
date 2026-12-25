@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "MBXDIST_SOURCE=%~dp0bin\publish\mbxdist.exe"
if not defined MBXDIST_STAGE_ROOT set "MBXDIST_STAGE_ROOT=S:\"

"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command ^
  "$ErrorActionPreference = 'Stop';" ^
  "$source = Get-Item -LiteralPath $env:MBXDIST_SOURCE;" ^
  "$month = (Get-Date).ToString('yyMM', [Globalization.CultureInfo]::InvariantCulture);" ^
  "$folder = Join-Path $env:MBXDIST_STAGE_ROOT $month;" ^
  "[void][IO.Directory]::CreateDirectory($folder);" ^
  "$target = Join-Path $folder 'mbxdist.exe';" ^
  "[IO.File]::Copy($source.FullName, $target, $true);" ^
  "Write-Host ('Copied ' + $target)"
exit /b %errorlevel%
