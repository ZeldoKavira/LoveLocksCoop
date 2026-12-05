#!/usr/bin/env bash
# Build and copy into the local game install. Mods hot-reload; the loader needs a game restart.
#   ./deploy.sh          mod only (safe while the game runs)
#   ./deploy.sh all      loader + Harmony + mod + JSON registration (game must be closed)
set -euo pipefail
cd "$(dirname "$0")"
DOTNET="${DOTNET:-dotnet}"
GAME="${GAME:-/c/Program Files (x86)/Steam/steamapps/common/Love Locks}"
"$DOTNET" build CoopMod/CoopMod.csproj -c Release -nologo -v q | grep -E " error |Build succeeded|FAILED" || true
test -f CoopMod/bin/Release/LoveLocksCoop.dll
mkdir -p "$GAME/LoveLocksMod/mods"
if [ "${1:-}" = "all" ]; then
  cp LLLoader/bin/Release/LLLoader.dll LLLoader/bin/Release/LLLoader.pdb "$GAME/Managed/"
  cp lib/0Harmony.dll "$GAME/LoveLocksMod/"
  powershell -NoProfile -ExecutionPolicy Bypass -File install/install.ps1 -RegisterOnly -GameDir "$(cygpath -w "$GAME")"
fi
cp CoopMod/bin/Release/LoveLocksCoop.dll CoopMod/bin/Release/LoveLocksCoop.pdb "$GAME/LoveLocksMod/mods/"
echo "deployed"
