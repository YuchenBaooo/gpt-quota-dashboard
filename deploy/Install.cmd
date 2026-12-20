@echo off
setlocal
set "PSModulePath="
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1" %*
set "setupExit=%errorlevel%"
if not "%setupExit%"=="0" (
    echo.
    echo Installation failed. See DEPLOY.md for troubleshooting.
    if "%~1"=="" pause
)
exit /b %setupExit%
