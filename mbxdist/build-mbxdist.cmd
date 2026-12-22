@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Build the internal Windows x64 client in Release.
rem Usage: build-mbxdist.cmd [-Test] [-OfflineRestoreSource "C:\Packages"]
rem Output: bin\publish\mbxdist.exe

"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -File "%~dp0build.ps1" %*
exit /b %ERRORLEVEL%
