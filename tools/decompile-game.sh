#!/usr/bin/env bash
# Decompiles the game's main code library into a local reference folder, for reading
# only. The output is the game's copyrighted code: keep it out of this repository.
#
#   tools/decompile-game.sh <folder holding the game's Managed dlls> <output folder>
#
# The dlls are in "Cities Skylines II/Cities2_Data/Managed" of an installed game; copy
# the whole folder so the decompiler can resolve the game's references. Needs the
# .NET SDK; installs the ILSpy command-line decompiler into a local tools folder.
set -euo pipefail
managed=${1:?folder with the game's Managed dlls}
out=${2:?output folder}
tools=${TOOLS_DIR:-"$(dirname "$0")/../artifacts/tools"}
mkdir -p "$tools" "$out"
if [[ ! -x "$tools/ilspycmd" ]]; then
  DOTNET_CLI_TELEMETRY_OPTOUT=1 dotnet tool install ilspycmd --tool-path "$tools"
fi
# The decompiler targets an older runtime than the installed SDK may carry.
export DOTNET_ROLL_FORWARD=LatestMajor
if [[ -z "${DOTNET_ROOT:-}" ]]; then
  export DOTNET_ROOT="$(dirname "$(dotnet --list-runtimes | awk '/Microsoft.NETCore.App/ {print $NF; exit}' | tr -d '[]')")/.."
fi
"$tools/ilspycmd" -p -o "$out" -r "$managed" --nested-directories "$managed/Game.dll"
echo "$(find "$out" -name '*.cs' | wc -l | tr -d ' ') files in $out"
