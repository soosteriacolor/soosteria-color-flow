@echo off
cd /d "%~dp0"
echo ======================================================
echo   Building SOOSTERIA Color Flow 1.0 + Windows Setup
echo ======================================================

echo [1/2] Publishing .NET 8 application...
dotnet publish src\SoosteriaColorFlow.csproj -c Release -r win-x64 -o build\publish
if %errorlevel% neq 0 (
    echo [ERROR] .NET build failed! Make sure .NET 8 SDK is installed.
    pause
    exit /b %errorlevel%
)

echo [2/2] Compiling Inno Setup installer...
set ISCC="C:\Program Files\Inno Setup 7\ISCC.exe"
if not exist %ISCC% set ISCC="C:\Program Files (x86)\Inno Setup 6\ISCC.exe"

if exist %ISCC% (
    %ISCC% installer\setup.iss
    if %errorlevel% neq 0 (
        echo [ERROR] Inno Setup build failed!
        pause
        exit /b %errorlevel%
    )
    echo.
    echo [DONE] Setup created: dist\SOOSTERIA_Color_Flow_1.0_Setup.exe
) else (
    echo [WARN] Inno Setup not found. App EXE: build\publish\SoosteriaColorFlow.exe
)
pause
