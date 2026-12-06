@echo off
rem ============================================================
rem  InvoiceTool release script (wrapper)
rem  Usage:  build.bat        full self-contained win-x64 publish + zip
rem          build.bat fast   small publish, requires .NET 8 Desktop Runtime
rem  Logic lives in build.ps1 (UTF-8); this wrapper stays ASCII on purpose.
rem ============================================================
setlocal
cd /d "%~dp0"

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" %*
set "ERR=%ERRORLEVEL%"

echo.
pause
exit /b %ERR%
