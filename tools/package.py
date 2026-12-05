"""Write manifest.json + LoveLocksCoop.zip into a release folder that already holds the built files.
usage: python tools/package.py <out dir> <mod version> <loader version>"""
import hashlib, json, os, sys, zipfile

out, ver, lver = sys.argv[1:4]
files = [  # asset, path in the game folder, loader file (replaced only when loaderVersion is newer)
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
with open(os.path.join(out, "manifest.json"), "w") as f:
    json.dump(manifest, f, indent=2)
print(f"packaged {ver} (loader {lver}) in {out}")
