@echo off
setlocal
cd /d "%~dp0"
set "DOTNET_EXE=%USERPROFILE%\.dotnet\dotnet.exe"
if not exist "%DOTNET_EXE%" set "DOTNET_EXE=dotnet"
echo Starting MediaLib at http://localhost:5080 ...
"%DOTNET_EXE%" run --project "%~dp0src\MediaLib\MediaLib.csproj" --no-launch-profile
pause
