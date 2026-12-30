@echo off
setlocal EnableExtensions
set "HERE=%~dp0"
if "%HERE:~-1%"=="\" set "HERE=%HERE:~0,-1%"
set "CONFIG=%HERE%\config.json"

if not exist "%CONFIG%" (
    > "%CONFIG%" echo {
    >> "%CONFIG%" echo   "gameDir": "",
    >> "%CONFIG%" echo   "logViewerExe": ""
    >> "%CONFIG%" echo }
    echo Created %CONFIG%. Set "logViewerExe" and re-run. >&2
    pause
    exit /b 1
)

set "VIEWER_EXE="
for /f "usebackq delims=" %%I in (`powershell -NoProfile -Command "$ErrorActionPreference='SilentlyContinue'; $c = Get-Content -Raw -LiteralPath $env:CONFIG | ConvertFrom-Json; if ($c.logViewerExe) { $c.logViewerExe }"`) do set "VIEWER_EXE=%%I"

if not defined VIEWER_EXE (
    echo logViewerExe is not set in %CONFIG% >&2
    pause
    exit /b 1
)

if not exist "%VIEWER_EXE%" (
    echo Log Viewer executable not found: %VIEWER_EXE% >&2
    pause
    exit /b 1
)

set "OUT_DIR=%HERE%\outputs"
if not exist "%OUT_DIR%" mkdir "%OUT_DIR%"
if not exist "%OUT_DIR%\ss_jsonlog.txt" type nul > "%OUT_DIR%\ss_jsonlog.txt"

for %%F in ("%VIEWER_EXE%") do set "VIEWER_DIR=%%~dpF"
pushd "%VIEWER_DIR%"
"%VIEWER_EXE%" "%OUT_DIR%\ss_jsonlog.txt" -local %*
set "RC=%ERRORLEVEL%"
popd
if not "%RC%"=="0" (
    echo.
    echo Log Viewer exited with code %RC%.
    pause
)
exit /b %RC%
