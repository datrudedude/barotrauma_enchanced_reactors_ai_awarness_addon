# Enhanced Reactors — NPC Awareness Addon

A C# addon for Barotrauma that makes NPCs respond to radiation from Enhanced Reactors. Crew and outpost residents move away from the hazard, NPCs try to contain or dispose of loose rods, and outpost security can warn and arrest a witnessed carrier.

The addon targets the native Windows and Linux client and dedicated server. English is the primary language for project documentation.

[Get the addon on Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3850605209) · [Required mod: Enhanced Reactors](https://steamcommunity.com/sharedfiles/filedetails/?id=3045796581)

For a manual install, download `EnhancedReactorAIMod-<version>-Windows-Linux.zip` from the **Assets** section of a [GitHub Release](https://github.com/datrudedude/barotrauma_enchanced_reactors_ai_awarness_addon/releases) that provides it. The ZIP contains both platforms. Extract the `EnhancedReactorAIMod` folder into the game's `LocalMods` directory, then enable it and Enhanced Reactors in the Mods menu. Disable the Workshop copy of the addon if you have one. GitHub's automatic **Source code** archives are not installable mods.

## Build and develop locally

You'll need a native Barotrauma installation that matches `gameversion` in the mod manifest, an installed copy of Enhanced Reactors, and a .NET SDK that can target `net8.0`. Build against the assemblies in that game installation, including its copy of `System.Collections.Immutable.dll`. Use PowerShell on Windows, or Bash and Python 3.9+ on Linux. Linux development does not require PowerShell or Proton. [Barotrauma](https://store.steampowered.com/app/602960/Barotrauma/) · [Mod manifest](mod/filelist.xml)

From the repository root, copy the configuration template:

| Windows (PowerShell) | Linux (Bash) |
| --- | --- |
| `Copy-Item Directory.Build.local.props.example Directory.Build.local.props` | `cp Directory.Build.local.props.example Directory.Build.local.props` |

Fill in the paths in `Directory.Build.local.props`. Git ignores this file.

- `BarotraumaDir` points to the native game folder containing `Barotrauma.dll` and `DedicatedServer.dll`. In Steam, use **Manage → Browse local files** to find it.
- `EnhancedReactorsDir` points to the installed Enhanced Reactors folder containing its `filelist.xml`. The server scenarios use this copy.
- `LocalModsDir` is optional. By default, the installer uses `LocalMods` inside the game folder.

Run these commands from the repository root:

| Task | Windows (PowerShell) | Linux (Bash) |
| --- | --- | --- |
| Build the package | `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-Mod.ps1` | `bash scripts/build-mod.sh` |
| Build and install into `LocalMods` | `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-Mod.ps1 -Install` | `bash scripts/build-mod.sh --install` |
| Run the server scenarios | `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Test-Mod.ps1` | `bash scripts/test-mod.sh` |

The package is written to `artifacts/Release/EnhancedReactorAIMod`. By default it contains the client and server for the host OS. For mixed Windows/Linux multiplayer testing, use the same dual-platform package on both systems: pass the other native game installation with `-LinuxGameDir` on Windows or `--windows-game-dir` on Linux. For debug symbols and manual test commands, use `-Configuration Debug` on Windows or `--configuration Debug` on Linux. You can also open [EnhancedReactorAI.sln](EnhancedReactorAI.sln) in your IDE.

Close Barotrauma before installing a local build.

In the Mods menu, enable Enhanced Reactors and the local addon, then approve the C# code when prompted. If you also subscribe to the Workshop version of the addon, disable that copy while testing. Press **F3** to check for `[Enhanced Reactor AI] Client: content loaded.`

Most gameplay code lives in [`src/Shared/`](src/Shared), and package content lives in [`mod/`](mod). See the [implementation notes](docs/IMPLEMENTATION.md) for code entry points and the [test guide](docs/TEST.md) for coverage and troubleshooting. For an opt-in [crew drill](docs/TEST.md#end-to-end-crew-drills), set `ENHANCED_REACTOR_SCENARIO_FILTER=e2e:` before running the test script. Trials run in parallel by default and produce one offline timeline with a paired combat comparison. Set `ENHANCED_REACTOR_DRILL_WORKERS=1` to run them sequentially.

## Pull requests

All kinds of pull requests are welcome. I'm glad to review bug fixes, gameplay changes, tests, docs, and refactors. A small fix is just as welcome as a larger contribution.

Tell me what changed, why, and how you checked it. For gameplay changes, describe what you saw in the server scenarios or in-game testing. If you couldn't run a check, mention that in the PR.

## AI-assisted contributions

This project started as a heavily vibe-coded mod, so I'm okay to review AI-written code. However, I will only consider contributions from people who understand the code they submit, what it does, why it is needed, and why it was implemented that way

If you're working with an AI coding agent, start with [AGENTS.md](AGENTS.md). It points to the [implementation notes](docs/IMPLEMENTATION.md), [gameplay rules](docs/FEATURES.md), and [test guide](docs/TEST.md) for project context.

## License

This addon is [MIT-licensed](LICENSE). Use it, modify it, and share it with the license notice intact.

## Reporting NPC problems

Release builds record a basic round history. To help diagnose a problem, enter `erai_debug level diagnostic` in F3 before reproducing it, then `erai_debug save`. Check `erai_debug stats` and `erai_debug path` before sharing the ZIP. In multiplayer the server operator retrieves the file. Use `erai_debug off` to stop recording across restarts. See [diagnostics and privacy](docs/DEBUG.md#round-reports).
