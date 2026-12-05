# Enhanced Reactors — AI Awareness Addon

A C# addon for Barotrauma `1.15.34.1` (Steam build `27058199`, December 2, 2026). It requires Enhanced Reactors to be enabled (Workshop ID `3045796581`). Development requires an installed copy of the game and a .NET SDK that supports `net8.0`. [Enhanced Reactors on Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3045796581)

**Platform support:** Windows only for now, including the client and dedicated server.  
**Documentation language:** English.

## Build and install

Copy the configuration template and fill in the paths in the local file.

```powershell
Copy-Item Directory.Build.local.props.example Directory.Build.local.props
```

- `BarotraumaDir` is the Windows game folder containing `Barotrauma.dll` and `DedicatedServer.dll`.
- `EnhancedReactorsDir` is the installed Enhanced Reactors folder containing its `filelist.xml`. The scenario tests and release preparation require it.
- `LocalModsDir` is an optional installation path. It defaults to the `LocalMods` subfolder of `BarotraumaDir`.

The scripts and MSBuild read `Directory.Build.local.props`, including when building from an IDE. Git ignores this file. Explicit script arguments take precedence over `BAROTRAUMA_DIR`, `ENHANCED_REACTORS_DIR`, and `LOCAL_MODS_DIR`. Those environment variables take precedence over the local file. GitHub Actions supplies paths through the runner environment and workflow arguments. Store Steam login data in GitHub Actions Secrets.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build-Mod.ps1
```

The package is written to `artifacts\Release\EnhancedReactorAIMod`. Add `-Configuration Debug` to include debug symbols. To work in an IDE, open `EnhancedReactorAI.sln`.

To build and copy the package into the game, close Barotrauma and run the command with `-Install`.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build-Mod.ps1 -Install
```

The package is installed in the `EnhancedReactorAIMod` subfolder of the selected `LocalMods` directory. Use `-LocalModsDir` to override that directory.

Enable Enhanced Reactors and **Enhanced Reactors — AI Awareness Addon** in the Mods menu, allow the C# code to run, and press **F3** to open the console. A successful load prints `[Enhanced Reactor AI] Client: content loaded.` On a Windows dedicated server, the corresponding message contains `Dedicated server`.

## Publish to Steam Workshop

### GitHub Actions

Use **Actions → Workshop CI → Run workflow** to build the addon and run its server scenarios on a GitHub-hosted Windows runner. Pushes and pull requests run `actionlint`. A manual run also checks C# with the built-in .NET analyzers, treats warnings as errors, runs `Prepare-Workshop.ps1`, and preserves the verified package as an artifact.

Configure manual runs under **Settings → Secrets and variables → Actions**.

- Add the `STEAM_USERNAME` and `STEAM_CONFIG_VDF` secrets. Sign in to SteamCMD as the Workshop item's owner using an account that owns Barotrauma, and complete Steam Guard. Save the username and the Base64-encoded contents of SteamCMD's `config/config.vdf`. Run the command below from the SteamCMD directory to copy the encoded file to the clipboard. Base64 preserves the bytes during transfer, and GitHub Secrets controls access.
- Add the `STEAM_WORKSHOP_ID` variable for publishing. Use the ID from the URL of the existing addon listing.

```powershell
[Convert]::ToBase64String([IO.File]::ReadAllBytes((Resolve-Path 'config/config.vdf').ProviderPath)) | Set-Clipboard
```

For the first run, leave `publish` disabled. The runner downloads the current versions of Barotrauma and Enhanced Reactors from Steam. Checks stop if the installed game version differs from `gameversion` in the manifest. Refresh the session secret if Steam asks you to authenticate again.

To update the Workshop listing, run the workflow on a tag such as `v0.3.9` that matches `modversion`, and enable `publish`. With GitHub CLI, run `gh workflow run workshop.yml --ref v0.3.9 -f publish=true`. SteamCMD receives the verified package. [SteamCMD authentication for CI](https://partner.steamgames.com/doc/sdk/uploading#using_steampipe_in_a_cicd_environment) · [Updating Workshop items with SteamCMD](https://partner.steamgames.com/doc/features/workshop/implementation#steamcmd)

### In-game publishing

Close Barotrauma and run release preparation from the repository root.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Prepare-Workshop.ps1
```

The script builds the Release configuration, runs the server scenarios, checks both DLL versions against `mod/filelist.xml`, and copies the verified package to `LocalMods\EnhancedReactorAIMod`. Use `-GameDir`, `-EnhancedReactorsDir`, and `-LocalModsDir` for custom paths. Preparation preserves the link to the existing Workshop item and the existing preview image in the mod folder.

1. Start Barotrauma through Steam. Under **Mods → Publish**, select the local **Enhanced Reactors — AI Awareness Addon**.
2. Fill in the description, preview image, visibility, tags, and change notes. Declare Enhanced Reactors as a dependency and specify Windows support for the client and dedicated server. Confirm the upload and accept the Steam Workshop agreement if prompted.
3. Add Enhanced Reactors to the published addon's required items so subscribers can see the dependency on Steam. Barotrauma also checks the dependency in the mod manifest. [Publishing mods in Barotrauma](https://regalis11.github.io/BaroModDoc/Intro/Publishing.html) · [Enhanced Reactors on Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3045796581)

To publish an update, increment `modversion` in `mod/filelist.xml` and `Version` in `src/Directory.Build.targets`, prepare the release again, and update the same item from the publishing menu. If you recreated the local package folder, pass your existing item ID with `-WorkshopId`. The ID `3045796581` belongs to Enhanced Reactors. When testing a Workshop release, enable the Workshop copy in place of the local copy.

## Where to add code

- `src/Shared/Plugin.cs` is the shared plugin entry point. Register hooks in `Init()`, access loaded mod content in `OnContentLoaded()`, and release owned resources and subscriptions in `Dispose()`.
- `src/Client/` and `src/Server/` target the client and dedicated server. Shared code can use the `CLIENT` and `SERVER` symbols. When adding gameplay logic, account for single-player running in the client build.
- `mod/` contains the package content. Put XML and assets here and register content files in `mod/filelist.xml` using `%ModDir%`. `mod/PluginInfo.xml` declares the Windows DLLs and their load targets.

See the [implementation notes](docs/IMPLEMENTATION.md), [gameplay rules](docs/FEATURES.md), and [test guide](docs/TEST.md) for more detail.

## Outpost behavior

- Civilians move away from exposed active rods and try to stay in a safe room. They may put on a nearby usable hazmat suit with oxygen.
- An NPC warns a witnessed carrier. If exposure continues, security receives a vanilla arrest objective. A dangerous unstable fulgurium rod can prompt immediate intervention. Security can act without a hazmat suit. A confirmed incident costs outpost reputation. A witnessed carrier remains associated with the rod for a short time after dropping it.
- An engineer or mechanic looks for a suitable crate and, when available, tongs and a hazmat suit. They try to remove the rod even without a suit. If no suitable crate is available, they can use a free deconstructor.
- When an outpost loads, the plugin replenishes missing supplies if there is space in engineering cabinets or ordinary unlocked lockers. If the crate does not fit on a suitable shelf, it may be placed on the floor in a dry room with a locker. AI objectives run in single-player or on the server.

The thresholds in `OutpostResponse.cs` account for time spent near a witnessed source. Enhanced Reactors applies the radiation effects.

A confirmed campaign incident costs 5 outpost reputation points. A local NPC death from radiation sickness or contamination costs another 5 if at least 10 units of either effect remain attributable to a rod with an identified carrier. The addon checks whether another known Enhanced Reactors source could account for an increase in exposure before assigning it to the rod. A later reactor leak or rod cleanup does not erase the dose already recorded. Treatment reduces it. The penalty respects the vanilla limit of 20 points per round for harm to NPCs. A rod without an identified carrier still prompts a response from outpost staff without a reputation penalty.

## Submarine behavior

On the player's submarine, friendly NPCs of any role try to leave compartments with exposed active rods held by hand, in tongs, or in an open container. For an active rod on the floor, an engineer or mechanic tries to put it in a shielded crate or use a deconstructor. They collect a hazmat suit and tongs if available. Leaving the compartment has low priority. Rod cleanup takes precedence over routine work and orders, while firefighting and lifesaving take precedence over cleanup.

Idle NPCs try not to linger in compartments with a reactor. They can still enter on assignment or pass through to another room. If a scenario tells an NPC to remain in the reactor room, that room temporarily uses its normal behavior.

## Firefighting and carrying rods

If an outpost has no available shielded crate or deconstructor, an NPC can take the rod to a suitable airlock and release it into the ocean. They choose a disposal method before picking up the rod and switch to a reinforced hazmat suit when possible. They release the rod from inside through the open outer hatch, so they can still complete the task without a suit.

Outpost merchants temporarily leave their posts when threatened by a rod and return after the threat is resolved. If an engineer or mechanic is unavailable, another NPC can take the cleanup task at an outpost or aboard a submarine. The selection considers available gear and ongoing emergency work.

On submarines and outposts, an engineer gets priority for a fire in a compartment with an exposed active rod if they have a usable hazmat suit or can get one. The selected firefighter puts on the suit before fighting the fire. Vanilla selection takes over if the firefighter cannot get a suit. While a protected NPC is actively fighting the fire, only other protected NPCs join automatically. Cleanup starts after the fire is out. When the engineer carries an exposed rod, nearby NPCs avoid the compartment the engineer is currently in. Explicit crew orders remain in effect.

## Automated checks

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Test-Mod.ps1
```

The script builds the addon and runs the server simulation without opening the game window. It loads a real outpost using a fixed seed, runs game updates, and checks the results of NPC actions. Failures return a nonzero exit code and identify the scenario.

The first run copies about 1 GB of game resources into `artifacts\scenarios`. Later runs reuse that copy and update changed files. The game installation's mods and saves remain separate. Use `-GameDir` and `-EnhancedReactorsDir` for custom paths.

The scenarios cover emergency supplies on a generated outpost, protection against duplicate spawns, closed crates, civilian retreat, cleanup with different gear, deconstructor fallback when a crate is full, arrests, incident penalties, and attribution of radiation deaths. They use Enhanced Reactors XML effects without LuaCs. They run without Home & Harbor and leave client UI verification to manual testing.

## Manual test scenarios

1. Leave an exposed active rod on an outpost without witnesses. Civilians should move away, an engineer should try to remove it, and reputation should stay the same.
2. Carry an active rod into a crowded room. Check for a warning, an arrest attempt if exposure continues, and a single reputation penalty. Drop it in view of NPCs and check that their response to the carrier continues.
3. Repeat with a closed crate. NPCs should continue their usual behavior and reputation should stay the same.
4. Try an outpost with available gear, with a suit that is already in use or has been removed, and with a full crate. The engineer should try to work without a suit and choose a suitable container or deconstructor if available. If there is nowhere to put the rod, civilians should continue avoiding the hazard.
5. Interrupt transport by incapacitating the engineer. Check that another engineer can recover the rod. Reload an outpost that already has the equipment and check that the stock is not duplicated.
