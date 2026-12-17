@echo off
setlocal
pushd "%~dp0" || exit /b 1
where dotnet >nul 2>nul
if errorlevel 1 (
    echo TinyVolume requires the .NET 10 SDK. Install it from https://dotnet.microsoft.com/download/dotnet/10.0 and reopen your terminal.
    popd
    exit /b 1
)
dotnet --version >nul 2>nul
if errorlevel 1 (
    echo A compatible .NET 10 SDK could not be found. Install it from https://dotnet.microsoft.com/download/dotnet/10.0 and reopen your terminal.
    popd
    exit /b 1
)
dotnet run --project "src\TinyVolume\TinyVolume.csproj" --configuration Release
set "tinyvolume_result=%ERRORLEVEL%"
popd
exit /b %tinyvolume_result%
