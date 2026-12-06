# Enhanced Reactors — NPC Awareness Addon

A C# addon for Barotrauma that makes NPCs respond to radiation from Enhanced Reactors. Crew and outpost residents move away from the hazard, NPCs try to contain or dispose of loose rods, and outpost security can warn and arrest a witnessed carrier.

**Windows only for now** for both the client and dedicated server. English is the primary language for project documentation.

[Get the addon on Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3850605209) · [Required mod: Enhanced Reactors](https://steamcommunity.com/sharedfiles/filedetails/?id=3045796581)

## Build and develop locally

You'll need the Windows version of [Barotrauma](https://store.steampowered.com/app/602960/Barotrauma/) that matches `gameversion` in [the mod manifest](mod/filelist.xml), an installed copy of Enhanced Reactors, PowerShell, and a .NET SDK that can target `net8.0`.

From the repository root, copy the configuration template.

```powershell
Copy-Item Directory.Build.local.props.example Directory.Build.local.props
```

Fill in the paths in `Directory.Build.local.props`. Git ignores this file.

- `BarotraumaDir` points to the game folder containing `Barotrauma.dll` and `DedicatedServer.dll`.
- `EnhancedReactorsDir` points to the installed Enhanced Reactors folder containing its `filelist.xml`. The server scenarios use this copy.
- `LocalModsDir` is optional. By default, the installer uses `LocalMods` inside the game folder.

Build the addon from the repository root.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build-Mod.ps1
```

The package is written to `artifacts\Release\EnhancedReactorAIMod`. Add `-Configuration Debug` for debug symbols, or open [EnhancedReactorAI.sln](EnhancedReactorAI.sln) in your IDE.

For in-game testing, close Barotrauma and build with `-Install` to copy the package into `LocalMods`.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Build-Mod.ps1 -Install
```

In the Mods menu, enable Enhanced Reactors and the local addon, then approve the C# code when prompted. If you also subscribe to the Workshop version of the addon, disable that copy while testing. Press **F3** to check for `[Enhanced Reactor AI] Client: content loaded.`

Run the server scenarios from the repository root.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-Mod.ps1
```

Most gameplay code lives in [`src/Shared/`](src/Shared), and package content lives in [`mod/`](mod). See the [implementation notes](docs/IMPLEMENTATION.md) for code entry points and the [test guide](docs/TEST.md) for coverage and troubleshooting.

## Pull requests

All kinds of pull requests are welcome. I'm glad to review bug fixes, gameplay changes, tests, docs, and refactors. A small fix is just as welcome as a larger contribution.

Tell me what changed, why, and how you checked it. For gameplay changes, describe what you saw in the server scenarios or in-game testing. If you couldn't run a check, mention that in the PR.

## AI-assisted contributions

This project started as a heavily vibe-coded mod, so I'm okay to review AI-written code. However, I will only consider contributions from people who understand the code they submit, what it does, why it is needed, and why it was implemented that way

If you're working with an AI coding agent, start with [AGENTS.md](AGENTS.md). It points to the [implementation notes](docs/IMPLEMENTATION.md), [gameplay rules](docs/FEATURES.md), and [test guide](docs/TEST.md) for project context.

## License

This addon is [MIT-licensed](LICENSE). Use it, modify it, and share it with the license notice intact.
