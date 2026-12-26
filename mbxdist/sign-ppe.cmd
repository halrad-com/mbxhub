@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Optional: -Folder C:\test\MBXDist-PPE -MusicBeeRoot C:\test\MB3 -Port 8765 -Hours 24
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -File "%~dp0tools\sign-ppe.ps1" %*
exit /b %ERRORLEVEL%
