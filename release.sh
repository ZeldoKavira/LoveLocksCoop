#!/usr/bin/env bash
# Build and publish a GitHub release that the in-game updater and the installer pick up.
#   DOTNET=/path/to/dotnet GH=/path/to/gh ./release.sh "release notes"
# Versions: CoopMod/Coop.cs (Version) for the mod, LLLoader/Entry.cs (Version) for the loader.
# Builds locally: the game's assemblies are needed as references and can't be public.
set -euo pipefail
cd "$(dirname "$0")"
DOTNET="${DOTNET:-dotnet}"
GH="${GH:-gh}"
NOTES="${1:-}"
VER=$(grep -oP 'public const string Version = "\K[^"]+' CoopMod/Coop.cs)
LVER=$(grep -oP 'public const string Version = "\K[^"]+' LLLoader/Entry.cs)
[ -n "$VER" ] && [ -n "$LVER" ] || { echo "version not found"; exit 1; }
if [ -n "$(git status --porcelain)" ]; then echo "commit your changes first"; exit 1; fi
if "$GH" release view "v$VER" >/dev/null 2>&1; then echo "v$VER already released - bump CoopMod/Coop.cs Version"; exit 1; fi

"$DOTNET" build LLLoader/LLLoader.csproj -c Release -nologo -v q -p:Version="$LVER"
"$DOTNET" build CoopMod/CoopMod.csproj -c Release -nologo -v q -p:Version="$VER"

OUT="dist/v$VER"
rm -rf "$OUT" && mkdir -p "$OUT"
cp LLLoader/bin/Release/LLLoader.dll lib/0Harmony.dll CoopMod/bin/Release/LoveLocksCoop.dll CoopMod/bin/Release/LoveLocksCoop.pdb "$OUT/"
python - "$OUT" "$VER" "$LVER" <<'PY'
import hashlib, json, os, sys, zipfile
out, ver, lver = sys.argv[1:4]
files = [  # asset, path in the game folder, loader file?
    ("LoveLocksCoop.pdb", "LoveLocksMod/mods/LoveLocksCoop.pdb", False),
    ("LoveLocksCoop.dll", "LoveLocksMod/mods/LoveLocksCoop.dll", False),
    ("LLLoader.dll", "Managed/LLLoader.dll", True),
    ("0Harmony.dll", "LoveLocksMod/0Harmony.dll", True),
]
manifest = {"version": ver, "loaderVersion": lver, "files": []}
with zipfile.ZipFile(os.path.join(out, "LoveLocksCoop.zip"), "w", zipfile.ZIP_DEFLATED) as z:
    for asset, path, loader in files:
        data = open(os.path.join(out, asset), "rb").read()
        manifest["files"].append({"asset": asset, "path": path, "sha256": hashlib.sha256(data).hexdigest().upper(), "loader": loader})
        z.writestr(path, data)
json.dump(manifest, open(os.path.join(out, "manifest.json"), "w"), indent=2)
print("manifest + zip written")
PY
git tag "v$VER"
git push -q origin main "v$VER"
"$GH" release create "v$VER" --title "Love Locks Co-op $VER" --notes "${NOTES:-Love Locks Co-op $VER}" \
  "$OUT/manifest.json" "$OUT/LoveLocksCoop.zip" "$OUT/LoveLocksCoop.dll" "$OUT/LoveLocksCoop.pdb" "$OUT/LLLoader.dll" "$OUT/0Harmony.dll"
echo "released v$VER (loader $LVER)"
