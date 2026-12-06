@echo off
rem ============================================================
rem  check-label.bat - check a file/folder for integrity labels
rem  Usage: drag and drop any file or folder onto this script.
rem  Verdict:
rem    "Mandatory Label\Low Mandatory Level"  = BAD: double-clicking
rem       this file will run it at LOW integrity, and it will NOT
rem       be able to write to normal folders (invoices, LOCALAPPDATA...)
rem    no Mandatory Label line                = GOOD: runs at Medium
rem ============================================================
setlocal

if "%~1"=="" (
    echo.
    echo Usage: drag a file or folder onto this script.
    echo.
    pause
    exit /b 1
)

echo.
echo ============================================================
echo  File: %~1
echo ============================================================
echo.
icacls "%~1"
echo.
icacls "%~1" | findstr /i /c:"Mandatory Label" >nul
if errorlevel 1 (
    echo [GOOD] No explicit integrity label - runs at normal Medium level.
) else (
    echo [BAD]  This object HAS an integrity label - see "Mandatory Label" above.
    echo        If it says "Low Mandatory Level", the program will run at
    echo        LOW integrity when double-clicked and CANNOT write to
    echo        normal folders such as your invoice directory.
)
echo.
pause
exit /b 0
