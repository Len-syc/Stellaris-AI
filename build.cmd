@echo off
setlocal EnableExtensions

rem One-command entry point for the complete Stellaris AI Bridge release build.
set "ROOT=%~dp0"
set "BUILD_SCRIPT=%ROOT%scripts\build-release.ps1"

if /I "%~1"=="/?" goto :usage
if /I "%~1"=="-h" goto :usage
if /I "%~1"=="--help" goto :usage

if not exist "%BUILD_SCRIPT%" (
    echo ERROR: Release build script was not found:
    echo %BUILD_SCRIPT%
    exit /b 1
)

where powershell.exe >nul 2>nul
if errorlevel 1 (
    echo ERROR: Windows PowerShell was not found in PATH.
    exit /b 1
)

echo Building Stellaris AI Bridge...
echo.

powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%BUILD_SCRIPT%" %*
set "BUILD_EXIT_CODE=%ERRORLEVEL%"

echo.
if not "%BUILD_EXIT_CODE%"=="0" (
    echo ERROR: Build failed with exit code %BUILD_EXIT_CODE%.
    exit /b %BUILD_EXIT_CODE%
)

echo Build completed successfully.
exit /b 0

:usage
echo Usage: build.cmd [-SkipTests] [-SkipInstaller] [-ReusePiBuild] [-WikiSourceRoot PATH]
echo.
echo   No arguments      Run tests, build Pi Web and the WPF app, then create the installer.
echo   -SkipTests        Skip Pi Web and .NET tests.
echo   -SkipInstaller    Publish to artifacts\staging without creating the installer.
echo   -WikiSourceRoot   Use a different read-only Wiki source directory.
echo   -ReusePiBuild     Reuse pi-web-0.7.16\.next\standalone instead of rebuilding Pi Web.
exit /b 0
