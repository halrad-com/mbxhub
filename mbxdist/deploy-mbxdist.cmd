@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Run after sign.cmd. Use -Status to preview without writing files.
rem Set MBXDIST_DEPLOY_TO to override the mapped site folder.
if not defined MBXDIST_DEPLOY_TO set "MBXDIST_DEPLOY_TO=Z:\mbxhub.com\downloads\mbxdist"

"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -File "%~dp0tools\publish-mbxdist.ps1" -DeployTo "%MBXDIST_DEPLOY_TO%" %*
exit /b %ERRORLEVEL%
