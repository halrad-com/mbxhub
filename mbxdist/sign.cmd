set 
pause
@echo off
REM Sign \mbxhub\mbxdist\bin\publish\mbxdist.exe with the Halrad LLC certificate.

setlocal
set "EXE=%~dp0bin\publish\mbxdist.exe"

call "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\Common7\Tools\VsDevCmd.bat" >nul || (
  echo VsDevCmd not found - signtool needs it. & exit /b 1
)

if not exist "%EXE%" (
  echo Nothing to sign: "%EXE%" does not exist.
  echo Run build-mbxdist.cmd first.
  exit /b 1
)

echo.
echo Version:
"%EXE%" --version

echo.
echo Signing %EXE% ...
signtool.exe sign /a /d "mbxdist - Setup for MBXHub" /n "Halrad LLC" /du "https://mbxhub.com/" /fd sha256 /tr "http://timestamp.sectigo.com" /td sha256 "%EXE%" || (
  echo. & echo SIGNING FAILED. & exit /b 1
)

echo.
echo Verifying ...
signtool.exe verify /pa /v "%EXE%" || (echo. & echo VERIFY FAILED. & exit /b 1)

echo.
echo Hashing the signed bytes ...
certutil -hashfile "%EXE%" SHA256 || (echo. & echo HASHING FAILED. & exit /b 1)

for /f "usebackq delims=" %%t in (`powershell -NoProfile -Command "(Get-AuthenticodeSignature '%EXE%').SignerCertificate.Thumbprint"`) do echo signer:  %%t

echo.
exit /b 0
