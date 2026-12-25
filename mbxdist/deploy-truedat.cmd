@echo off
setlocal EnableExtensions DisableDelayedExpansion
rem Run after signing TrueDat. Use -Status to preview the upload.
rem To deploy to another mapped folder, set TRUEDAT_DEPLOY_TO before running.
if not defined TRUEDAT_DEPLOY_TO set "TRUEDAT_DEPLOY_TO=Z:\halrad.com\truedat\dist"

"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -File "%~dp0tools\publish-truedat.ps1" -DeployTo "%TRUEDAT_DEPLOY_TO%" %*
exit /b %ERRORLEVEL%
