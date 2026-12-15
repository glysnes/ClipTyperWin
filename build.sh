#!/bin/bash
# Bygger dist/ClipTyper.exe (Windows, x64, én selvstendig fil – .NET trengs ikke på Windows-maskinen).
# Krever .NET SDK 10 på Mac-en, f.eks. i ~/.dotnet.
set -e
cd "$(dirname "$0")"

DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
[ -x "$DOTNET" ] || { echo "Fant ikke dotnet – installer .NET SDK 10 (f.eks. i ~/.dotnet)." >&2; exit 1; }
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

# Bygges utenfor iCloud Drive, så bin/ og obj/ ikke synkroniseres
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
cp -R ClipTyper.csproj VERSION src "$WORK/"

# x64 kjører også på ARM-baserte Windows-maskiner (via emulering)
"$DOTNET" publish "$WORK/ClipTyper.csproj" -c Release -r win-x64 --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -o "$WORK/out" -warnaserror

mkdir -p dist
cp "$WORK/out/ClipTyper.exe" dist/ClipTyper.exe
echo "Ferdig: dist/ClipTyper.exe (versjon $(tr -d '[:space:]' < VERSION), $(du -h dist/ClipTyper.exe | cut -f1))"
