#!/usr/bin/env sh
set -eu

case "$(uname -s)" in
    MINGW*|MSYS*|CYGWIN*) ;;
    *)
        printf '%s\n' 'TinyVolume needs a Windows desktop session. Run run.bat on Windows.' >&2
        exit 1
        ;;
esac

cd -- "$(dirname -- "$0")"
if ! command -v dotnet >/dev/null 2>&1 || ! dotnet --version >/dev/null 2>&1; then
    printf '%s\n' 'Install the .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0 and reopen your terminal.' >&2
    exit 1
fi

exec dotnet run --project src/TinyVolume/TinyVolume.csproj --configuration Release
