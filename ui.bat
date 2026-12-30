@echo off
setlocal
cd /d "%~dp0"

where dotnet >nul 2>&1
if errorlevel 1 (
    echo dotnet SDK not found on PATH. Install .NET 10 SDK and try again. >&2
    pause
    exit /b 1
)

dotnet run --project src/Cli -c Release -- --ui %*
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" (
    echo.
    echo StellaSoraHeadless UI exited with code %RC%.
    pause
)
exit /b %RC%
