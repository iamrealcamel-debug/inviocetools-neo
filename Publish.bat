@echo off
setlocal
cd /d "%~dp0"
set "PATH=%ProgramFiles%\dotnet;%PATH%"

rem ---- Timestamp: wmic is removed on Win11 24H2+, use PowerShell instead
for /f %%I in ('powershell -NoProfile -Command "Get-Date -Format yyyyMMdd-HHmmss"') do set "STAMP=%%I"
if not defined STAMP set "STAMP=00000000-000000"

rem ---- Output goes to .\publish\<timestamp> (no hard-coded drive letter)
set "OUT=%~dp0publish\%STAMP%"

echo.
echo ============================================
echo   InvoiceTool single-file publish
echo   Timestamp : %STAMP%
echo   Output    : %OUT%
echo ============================================
echo.

dotnet publish -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true ^
  -p:IncludeAllContentForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=false ^
  -p:DebugType=None -p:DebugSymbols=false ^
  -o "%OUT%"

if errorlevel 1 (
    echo.
    echo [ERROR] Publish failed. Check the messages above.
    pause
    exit /b 1
)

if not exist "%OUT%\InvoiceTool.exe" (
    echo.
    echo [ERROR] InvoiceTool.exe not found. Publish may be incomplete.
    echo         Note: "InvoiceTool -^> ...\InvoiceTool.dll" in the log above
    echo         is just the intermediate build output, not the final artifact.
    pause
    exit /b 1
)

echo.
echo ============================================
echo   Publish finished
echo   Folder : %OUT%
echo   File   : InvoiceTool.exe
echo ============================================
echo.

start "" explorer "%OUT%"
pause
