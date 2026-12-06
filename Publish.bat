@echo off
chcp 65001 >nul
setlocal

cd /d "%~dp0"
set "PATH=%ProgramFiles%\dotnet;%PATH%"

:: 时间戳
for /f "tokens=2 delims==" %%I in ('wmic os get localdatetime /value') do set dt=%%I
set "STAMP=%dt:~0,4%%dt:~4,2%%dt:~6,2%-%dt:~8,2%%dt:~10,2%%dt:~12,2%"

echo.
echo ============================================
echo   InvoiceTool 发布（单文件）
echo   时间戳：%STAMP%
echo ============================================
echo.

set "OUT=D:\publish-single-test\%STAMP%"

dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=false -o "%OUT%"

if errorlevel 1 (
    echo.
    echo [错误] 发布失败，请检查上面的错误信息。
    pause
    exit /b 1
)

echo.
echo ============================================
echo   发布完成！
echo   文件夹：%OUT%
echo   文件：  %OUT%\InvoiceTool.exe
echo ============================================
echo.

pause