@echo off
setlocal
cd /d "%~dp0"

if exist "%~dp0dist" rmdir /s /q "%~dp0dist"

echo Compiling FileShareServer.csproj...
dotnet publish FileShareServer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o "%~dp0dist"
if errorlevel 1 (
    echo.
    echo Publish failed. Make sure the .NET 10 SDK is installed.
    pause
    exit /b 1
)

echo.
echo Done: "%~dp0dist\FileShareServer.exe"
echo Run it to open the FileShareServer window and choose a file or folder.
pause
