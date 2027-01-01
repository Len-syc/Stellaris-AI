@echo off
setlocal EnableExtensions

rem Build a verified test release and deploy it over the existing installation.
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

echo Building and deploying the test version to:
echo %ROOT%Release
echo.

powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%BUILD_SCRIPT%" -DeployToRelease %*
set "BUILD_EXIT_CODE=%ERRORLEVEL%"

echo.
if not "%BUILD_EXIT_CODE%"=="0" (
    echo ERROR: Test build failed with exit code %BUILD_EXIT_CODE%.
    exit /b %BUILD_EXIT_CODE%
)

echo Test build deployed successfully.
exit /b 0

:usage
echo Usage: build-test.cmd [-SkipTests] [-ReusePiBuild] [-WikiSourceRoot PATH]
echo.
echo   No arguments      Run tests, rebuild Pi Web and the WPF app, then update Release.
echo   -SkipTests        Skip Pi Web and .NET tests.
echo   -WikiSourceRoot   Use a different read-only Wiki source directory.
echo   -ReusePiBuild     Reuse the existing Pi Web standalone build.
echo.
echo Close Stellaris AI Bridge before running this script.
echo The installed unins000.* files are preserved and no installer is created.
exit /b 0
