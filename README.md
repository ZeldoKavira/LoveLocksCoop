# Love Locks Co-op

Real co-op for [Love Locks](https://store.steampowered.com/app/5288650/): when a friend joins your game, they play in
**your** world. Same fences, same locks, shared progress. Every lock either of you opens (with a key, a tool, the
companion or drones) opens for both of you and counts towards the same kilograms.

Without the mod, players who join each other only see one another walking around while each keeps their own
randomly generated fences and their own progress.

## Install (both players)

Close the game, then run this in PowerShell:

```powershell
irm https://raw.githubusercontent.com/ZeldoKavira/LoveLocksCoop/main/install/install.ps1 | iex
```

Start the game from Steam as usual. One player clicks **Play**, the other joins through a Steam invite. The mod
updates itself while the game is running.

**After Steam updates Love Locks, run the installer again.** A game update resets the file that tells the game to
load the mod.

Uninstall:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/ZeldoKavira/LoveLocksCoop/main/install/install.ps1))) -Uninstall
```

## How it works

- **Host:** the player whose game the others join. Their world and save are the shared world.
- **Joining player:** receives the host's fence layout (about 100,000 locks, ~2 MB) and progress, and builds the
  same fences instead of generating random ones. Their own save is never written while they play in someone else's
  world, so their solo progress is exactly as they left it.
- **Lock unlocks, key pickups and returns** are mirrored between players live. The host also re-sends its progress
  every few seconds to correct any drift.
- Everything travels over the game's own connection (Steam), so there are no ports or IP addresses to set up.

## Technical notes

Love Locks runs on Unity 7 with the CoreCLR (.NET 10) scripting backend, which BepInEx doesn't support. This repo
has its own small loader:

- `LLLoader`: registered in `Love Locks_Data/ScriptingAssemblies.json` and `RuntimeInitializeOnLoads.json`, so
  Unity loads it like one of the game's own assemblies. It registers its MonoBehaviour factory with
  `TypeManagerV2` (Unity 7 creates components through registered factories). It hot-reloads mod dlls from
  `LoveLocksMod/mods` in collectible `AssemblyLoadContext`s, provides per-frame hooks, a stable PurrNet packet type
  for mods (`CoopPacket`), and the auto-updater.
- `CoopMod`: the co-op mod (Harmony 2.4, net10.0 build).

Building needs the game installed (its assemblies are referenced from `Managed/`) and the .NET SDK:
`./deploy.sh all` builds and installs into the local game. With `LoveLocksMod/dev.txt` present the mod uses a separate
local test save, turns achievements off, reads commands from `LoveLocksMod/cmd.txt`, and the updater only reports
updates without installing them.

Harmony (`lib/0Harmony.dll`) is MIT licensed, © Andreas Pardeike.
