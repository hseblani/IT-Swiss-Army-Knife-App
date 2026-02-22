@echo off
setlocal

set "ROOT=%~dp0"
set "PROJECT=%ROOT%src\ITSwissArmyKnife.App\ITSwissArmyKnife.App.csproj"
set "APP_EXE=%ROOT%src\ITSwissArmyKnife.App\bin\Debug\net8.0-windows\ITSwissArmyKnife.App.exe"
set "MODULES_DIR=%ROOT%modules"

if exist "%MODULES_DIR%" (
    set "ITSAK_MODULES_ROOT=%MODULES_DIR%"
)

if not exist "%APP_EXE%" (
    echo Building IT Swiss-Army Knife App...
    dotnet build "%PROJECT%" -c Debug -p:UseAppHost=true
    if errorlevel 1 (
        echo.
        echo Build failed. Press any key to close.
        pause >nul
        exit /b 1
    )
)

echo Starting IT Swiss-Army Knife App...
start "" "%APP_EXE%"
exit /b 0
