@echo off
setlocal
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0tools\Start-Xvpn.ps1" %*
if errorlevel 1 (
    echo XVPN could not start. Check the message above.
    if "%~1"=="" pause
    exit /b 1
)
