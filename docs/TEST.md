# Testing

## Local runs and CI

Install native Barotrauma `1.15.38.1`, Enhanced Reactors, and a .NET SDK that can target `net8.0`. Use the game directory with its bundled managed assemblies. Run the command for your OS from the repository root. [Contributor setup](../README.md)

| Task | Windows (PowerShell) | Linux (Bash) |
| --- | --- | --- |
| Test with the full game | `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Test-Mod.ps1` | `bash scripts/test-mod.sh` |
| Test with the standalone dedicated server | Add `-ServerOnly` | Add `--server-only` |
| Override the game folder | `-GameDir <path>` | `--game-dir <path>` |
| Override the Enhanced Reactors folder | `-EnhancedReactorsDir <path>` | `--enhanced-reactors-dir <path>` |

[Test-Mod.ps1](../scripts/Test-Mod.ps1) and [test-mod.sh](../scripts/test-mod.sh) read paths from explicit arguments, environment variables (`BAROTRAUMA_DIR`, `ENHANCED_REACTORS_DIR`), or local configuration. The game folder must contain the native `DedicatedServer.dll` installation and the dependency folder must contain `filelist.xml`. Both scripts build the scenario runner and the addon, stage the game resources and mod packages, write the server configuration, and run the checks there. Server-only mode builds and stages only the server DLL.

Test mods and saves stay under `artifacts/scenarios/`: Windows uses `<game-version>/` or `server-only/<game-version>/`; Linux uses `Linux/full/<game-version>/` or `Linux/server-only/<game-version>/`. Subsequent runs update the resource copy. Run tests targeting the same directory sequentially.

For pull requests targeting `main` and pushes to `main`, GitHub Actions runs `actionlint`, builds the server DLL with C# analyzers, and runs all server scenarios on Windows and Linux. CI can restore the dedicated servers and Enhanced Reactors from cache or download them anonymously. These checks need no Steam credentials from contributors.

If you change packaging or release scripts, run [WorkshopRelease.Tests.ps1](../tests/WorkshopRelease.Tests.ps1) from the repository root with `pwsh -NoProfile -File tests/WorkshopRelease.Tests.ps1`. These CI checks use local fixtures and require no game installation or GitHub or Steam access.

The change note tests use PowerShell 7's built-in Markdown parser and excerpts from v0.5.0. They check plain-text headings, list indentation, paragraph spacing, links, emphasis, quotes, code, Unicode, VDF escaping and the fallback for empty notes.

Set `ENHANCED_REACTOR_RADIATION_BENCHMARK=1` and run the same script to time the seeded outpost fixture with six counters switched off and then switched on. It reports mean and 95th-percentile post-update hook time, Geiger sampling passes, source scans, and refuge searches. For before-and-after comparisons, run the same scenario runner and staged fixture with each server DLL in a separate process. The timings cover the addon hook on this fixture and vary with the machine and station.

## How the simulation works

[Program.cs](../tests/OutpostScenarios/Program.cs) starts a dedicated server, approves and loads the staged C# package, and creates a campaign using the `Dugong` and the seed `reactor-ai-test`. [OutpostScenarios.cs](../tests/OutpostScenarios/OutpostScenarios.cs) verifies that the addon registered its update hook and spawns the characters and items the tests need. Scenarios advance the game in 1/60-second steps and wait for observable results within a time limit. Some checks control the order of operations through the update hook or inspect the NPC's current objective directly.

Each scenario resets reputation before it starts. Cleanup removes temporary characters, items, and fires and gives the game time to update. All scenarios in a run share one round. The fixed seed establishes the starting level, and individual scenarios control additional conditions. For example, priority tests use active spent rods and disable some incidental damage so exposure or fire does not interrupt the behavior under test.

## Manual tests in Barotrauma

Install a [local Debug build](DEBUG.md), then enable Enhanced Reactors and the local addon. Open the console with **F3** in the main menu. These commands are available in the Debug client for single-player sessions.

### Visual diagnostics checks

The server suite exercises simulation behavior. Verify the [overlay](DEBUG.md#visual-ai-diagnostics) in a running Debug client.

1. At 1280×720 and 1920×1080, start `erai_debug` in an ordinary single-player round. Check single-line NPC labels and a short panel with zero tasks. Accumulate events with history collapsed, then Alt-click the history footer and scroll back to the earlier events. Toggle `erai_debug full` and each layer. Check that the panel shrinks again, leaves the inventory clear and allows cards below it. Verify hover, Alt-click pinning and focus by ID. Zoom and pan in a busy outpost. Cards should stay on screen and paths should follow the moving submarine.
2. Load the submarine sandbox and enable the overlay before starting `rod-floor`. Compare the physical marker with the known-by list. Stay in the room, leave, then return before pickup. Check the waiting reason, worker and rejection details, path and cancellation. Repeat with a **Wait** order after pickup and check resource release.
3. Block the selected destination during delivery. Check the revised stops, cost, exposure and history. Compare solid native waypoints with the approved dashed route. Check vanilla reactor operation in the selected engineer's objective chain.
4. Use the Geiger character scene and add another source. Compare the witnesses, patient, supply reservations and treatment steps. Move a source out of view and compare its actual location with the selected worker's memory. Clear a source and verify that unrelated knowledge remains.
5. Reset the scene and check that the previous pin and history disappear. End the round and verify that diagnostics are off. Verify that the command is unavailable in Release and refuses multiplayer use in Debug.
6. Record more than 200 events with history collapsed. Pin one worker and run `erai_debug save`. Check the F3 path and verify chronological events for multiple workers, repeated refusals and readable non-ASCII names. Reset the scene, generate more events and Alt-click **[Save]**. Verify that the new file retains the first recording, a reset marker and the new events. Check that the first file is unchanged. After `erai_debug off`, save again before starting a fresh recording. Confirm that the fresh recording excludes the previous events.

### Scene commands

| Command | What to try |
| --- | --- |
| `erai_test list` | List the commands. |
| `erai_test load submarine` | Open the Dugong sandbox. Walk between compartments and decks. |
| `erai_test load outpost` | Start a disposable campaign and open the seeded outpost. Choose a dry compartment on the station. |
| `erai_test start rod-floor [gear\|none] [spawn-npcs\|no-npcs]` | Check the rod ID and initial position in F3. By default the scene adds a test engineer and civilian. `gear` requires a wide room and places the charged suit, tongs and crate away from the rod. `none` uses the gear already on the level. |
| `erai_test start rod-carry [spawn-npcs\|no-npcs]` | Free both hands. The scene equips a charged hazmat suit and puts an exposed rod in the tongs. By default it uses existing NPCs. `spawn-npcs` adds a witness and, on an outpost, a guard. |
| `erai_test start geiger <item\|character\|area> [spawn-npcs\|no-npcs]` | Use a charged counter near radioactive waste, a contaminated NPC or a fixed radiation zone. By default the scene adds a witness. The contaminated source in `geiger character` also spawns with `no-npcs`. |
| `erai_test add-source <item\|character\|area>` | Add a source in the current compartment. Place sources in different rooms or on different decks to test independent reports. |
| `erai_test sources` and `erai_test stop-source <id\|all>` | Get source IDs and stop one or all. Stay near a stopped source with the counter active and verify the all-clear once readings go quiet. |
| `erai_test reset` and `erai_test clear` | Both end the current scene, remove its equipment, reset threat responses and reputation, and fully heal the player and NPC participants, including radiation burns. Reset also returns the player to the scene's starting room. Use `start` again to repeat a scene. |

Use `erai_test start rod-floor none no-npcs` aboard Dugong to test the existing engineer with the supplies already on board. After `reset`, run `erai_test start rod-floor none spawn-npcs` to compare with the scenario engineer.

On Barsuk, leave a radioactive empty fuel rod on the floor with a fuel rod crate available. Try a crate on the floor and a crate stowed on a shelf. Have all conscious players leave the rod's compartment. The NPC should take the rod, load it, release the crate, and announce completion once it has closed and stopped the radiation. To check reassignment, have a player open the reserved crate in a neighboring compartment before the NPC reaches it and leave another crate available.

Use `rod-carry` on Dugong and `rod-floor` at both locations to verify chat reports. A witness should report a floor rod once, and a successful pickup and disposal should produce the responder's start and finish reports. Check submarine reception with and without a matching headset.

For automatic counters, give a bot a switched-off counter in an ordinary inventory slot and use `geiger character no-npcs` to place a contaminated test source. Keep the player's counter switched off while checking detection by the bot. Watch for the idle bot to hold the device, then give it a work order while it is scanning and check that the hand is freed. After a report, use `stop-source all` and keep the bot close enough to measure until the all-clear. In multiplayer, check the replicated switch state and sound on a connected client.

Use the main menu to switch test locations. If a native character has despawned or the original compartment has become unsafe, reload the test round. Run the same install command without the Debug option when returning to regular play.

For a reset or movement issue, capture the full console message and stack. The Debug client labels addon update failures and includes the step that failed during a scene reset. Record which scene was active, the compartment, and whether another mod also reproduces the message during normal play.

## Coverage

`OutpostScenarios.Run` lists all **98 scenarios** by name. Set `ENHANCED_REACTOR_SCENARIO_FILTER` to run matching scenarios during local debugging. Use `response refactor` to select the eight scenarios for shared responses.

Use `player presence` to check submarine cleanup with multiple players, death, loss of consciousness and recovery. The second case moves a player between compartments before and after pickup. It checks immediate reassignment on departure and delivery in tongs after re-entry. The outpost order handoff case still requires pickup beside a conscious player.

Two submarine fixtures originally placed a conscious captain in the loose rod's hull, as confirmed by the server dumps. With the presence rule, `CrewRetriesCrate` failed before the first reservation and `PlayerOrderHandsOffRod(false)` timed out before pickup with the tongs still equipped. The captain now stands in a neighboring compartment in both cases. In the crate scenario both crates are there too, so the captain can occupy the reserved crate while the rod's compartment remains clear. The original assertions and time limits still apply.

Set `ENHANCED_REACTOR_RESPONSE_TRACE=1` for a diagnostic run. The trace is off by default. It prints scenario boundaries, game time, entity IDs, threat updates, candidate scores, route costs and exposure limits, task changes, reservations, pickup methods, and spray samples. Match the IDs to the failure dump. Use the filters `reroutes shower`, `carried outpost rod`, and `compartment with a known carried rod` in separate processes to compare isolated cases with a full run.

The filtered passenger shower case can start before the Dugong has a usable path through a mandatory intermediate compartment. Three isolated runs failed during route selection before the hazard appeared. The fixture now waits up to five seconds for the original path predicate, before placing supplies or starting the treatment timers. A missing route still fails the case.

In the corpse decontamination scenario, the observer originally stood 185 units from the subject. As the body fell, the distance reached 223–226 units in failed Linux and Windows runs, beyond the emitter's 200-unit detection range. The observer now starts 100 units away on the far side of the subject, clear of the spray path. A detection timeout reports the final distance. The five-second detection and twenty-second treatment limits are unchanged.

In a grouped handoff run the engineer lost the equipped tongs before assignment. The trace showed a score of 2.8 for the engineer versus 2.4 for the assistant, who completed cleanup before the order. The tongs were in a cabinet. Both handoff fixtures disable automatic unequipping of the initial tongs until pickup and restore the original setting before the player order. Selection, pickup, interruption and transfer still run through the game.

In a full outpost run the worker picked up the rod and transferred it to a deconstructor in the same update. The deconstructor route cost 5.39 versus 7.26 for fetching the crate. The outpost handoff fixture now puts the crate beside the rod so it can be used in place. The deconstructor and airlock remain available. The test still requires an observable carry, the wait order, release of the rod and confirmed disposal by the backup.

| Group | Behavior under test |
| --- | --- |
| Geiger alerts | Real ER effects verify held and inventoried counters, silence on the floor and in a nested bag, depletion, and one isolated signal. Separate scenarios cover station-wide warnings, independent all-clears, and re-alerting from the same source. On the submarine they cover local speech, matching and mismatched radio channels, source movement, and work and fire priorities. |
| NPC counter use | Check outpost stock with available and full cabinets and personal slots, partially charged submarine pickup, exclusive reservations, and precedence for orders. Check shortened cooldowns, immediate scans after personal nausea or visible vomiting, cleanup of a dropped switch, and automatic detection and clearance using actual ER effects without draining a bot's counter. |
| NPC counter presentation | A guard holds the counter in one free hand through a complete scan with native AI updates running. The guard leaves occupied hands alone and stows the counter at the end of the scan or on a new order, restoring its automatic unequip setting. A full inventory makes it switch off and drop the counter. Pickup requires an ordinary slot and releases the reservation if that slot is filled. |
| Shared threats | Two reactions each receive the same rod detection, movement, and resolution events. Observation without a confirmed violation leaves reputation intact. At an outpost and on a submarine, an NPC retreating from a rod picks a single objective whose destination avoids a known Geiger hazard. |
| Navigation and waiting | A crew member who makes no progress switches refuges. Removing that NPC discards the movement assignment safely. Brief movements of a portable source leave the planned danger compartment in place, while sustained crossings update it. A refuge becomes invalid when flooded, burning, or occupied by a visible hostile. A contaminated resident follows an order when one arrives and resumes ordinary movement after an all-clear. |
| Decontamination | An NPC fetches a separate tank from a cabinet in another compartment to load an empty shower. A sprayer replaces an incompatible cartridge and drops depleted tanks. Both jobs pause when Deconsol runs out and finish after restocking below the Geiger alert threshold. Scenarios also cover mutual treatment, priority and handoff, a radioactive corpse, and independent stocking of the device and tank. |
| Radiation planning | The subjective-threat example evaluates to 75, including separate contributions from the task and the environment. A protected passenger who knows about a contaminated NPC can take the spray assignment ahead of an informed, unprotected engineer. Treatment can proceed in a compartment with a known carried rod. A worker carrying a rod in tongs can keep the same assignment and grip when a reserved reactor fills and the planner selects a crate. |
| Witnesses and passengers | A floor rod is learned after a sighting or a received warning. The submarine scenario checks speech range and radio channels. A seeded native ER counter pulse identifies a hidden rod, which keeps the same knowledge record when seen later. An informed escorted passenger can collect and shield a loose rod or spray another passenger while crew are under orders. A passenger's shower assignment releases a tank made unsafe by a new report and resumes using a tank with a safe route. |
| Returning from a refuge | The test applies an idle route with safe endpoints and a known emitter between them. The witness takes a detour, a safe route and an uninformed NPC's route stay intact, and an order or all-clear releases the detour. |
| Repeated Geiger readings | A fresh pulse just after returning to the emission boundary keeps the contaminated character's identity without making them flee themselves. An independent emitter still prompts avoidance. A separate check confirms that identifying the character replaces a provisional location alert from the same counter. |
| Borrowed protection | An active rod and the five-second safe interval keep an equipped suit in place. The NPC then returns it to the original reachable cabinet or drops it if storage is unavailable. The addon leaves independently equipped suits alone. |
| Outpost supplies | The scenario clears existing supplies from a generated outpost. The plugin adds one suit, one set of tongs, and one crate. The suit has oxygen, the items end up in suitable locations, and further updates leave the stock unchanged. |
| Shielding and cleanup | A closed crate triggers neither a penalty nor an arrest. Fixtures offer both protective items, only tongs, or neither. At pickup the assigned worker must follow the selected grip and suit plan within the cleanup exposure limit. Cleanup continues by hand if the reserved tongs become full or release the rod during transport. A full crate remains untouched, and the deconstructor processes the rod. |
| Crate interaction | The crew opens and loads a crate from a shelf, waits for shielding before reporting success, and resumes the previous task. A crate held open past the deadline releases the assignment without a finish report. If a player occupies the first reserved crate, the crew switches to the second. |
| Reactor cleanup | The scenarios check the destination reserved before pickup. With both destinations available, reversing which one is closer to the rod switches the selection between a safe reactor and a crate. Existing spent rods keep their slots. Existing usable fuel, damage that would cause a leak, or a spent rod on the floor selects the crate. If the reactor becomes occupied after selection, the same objective and job switch to the crate, preserving the pickup state. |
| Rod reports and handoffs | Floor and carried sightings are deduplicated and the outpost warning remains separate. A replacement takes over cleanup after loss of consciousness or paralysis, and only the successful worker reports completion. Preferred firefighting passes to a backup after death or arrest and releases the assignment if nobody can take over. |
| Witnesses and reputation | Carrying a rod in sight of residents and then dropping it leads to a single incident penalty and an arrest objective. The scenarios also check deaths from rod exposure, deaths from other damage, deaths without an identified carrier, the vanilla reputation cap, and reactor leaks that start before or after an attributable dose. |
| Submarines and priorities | Crew members and mechanics react to rods carried by hand or with tongs, as well as rods in an open crate. An NPC can move to a neighboring compartment, and shielding ends avoidance. Floor cleanup interrupts routine work, follows its equipment plan, and allows previous work to resume. Firefighting takes priority over both avoidance and cleanup. |
| Reactor room | Idle NPCs avoid selecting the reactor room as a place to stay. Explicit objectives and scripted `StayInHull` behavior remain available. |
| Firefighter selection | The scenarios cover an engineer without protection, a suited crew member, and vanilla firefighting when no specialist is available or the rod is shielded. Both settings test that unprotected help is deferred and that the vanilla target is restored. The engineer equips a suit before firefighting and can deal with the rod after the fire. |
| Moving hazards and merchants | On a submarine and at an outpost, NPCs respond to the engineer's current compartment while the engineer carries a rod. A merchant leaves the hazard and returns to their original order. At both locations, another NPC can clean up when engineers and mechanics are unavailable. |
| Airlocks | The scenarios remove the options for disposal inside the outpost. The engineer releases the rod through an airlock without a suit or keeps the standard suit with higher radiation protection when a pressure suit is also available. The checks confirm the rod is outside, the engineer stays inside the outpost, and the outer hatch closes. |
| Shared response tasks | Inspecting a cabinet reveals a hidden rod and closing it preserves the observations already made. A silent report updates a distant NPC. Explicit player orders hand off a rod carried in tongs on an outpost and submarine, release the preferred firefighter, and pause guard enforcement without charging again afterward. A stopped deconstructor preserves its rod alert until it processes the rod, then leaves an independent alert in memory. A scene reset releases the rod, clears knowledge, and allows the same crew to start a fresh assignment. |

## Reading the results

- A successful full run prints `PASS` for each scenario and ends with `Outpost scenarios: 96/96 passed.` A failure returns a nonzero exit code so the CI check fails.
- If the run fails before the first `PASS`, check the resolved paths, the game version, the dependency manifest, and the `Enabled packages` line. When package loading fails, the runner reports available manifest errors and plugin messages.
- If a scenario fails, start with the `FAIL` line. The following output includes NPC compartments, coordinates, current objectives, condition, and inventory, as well as item owners and shielding. Compare this information with the setup in the scenario. Run it again if the game simulation may have affected the setup.
- Add checks to the group whose behavior changes. When changing scenario setup, keep the assertion about the observable result. Update the table when coverage changes.

In the cleanup and spray handoff cases the assistant has a lower subjective threat multiplier (0.6) than the engineer (0.7). The assistant accepts the job first. Incapacitation or a forced order transfers it to the engineer. Fire still interrupts treatment.

The suite checks server behavior at one generated outpost and on one submarine with Enhanced Reactors installed. Use in-game sessions to verify the client interface, multiplayer connections, and other outpost configurations. The scenarios use Enhanced Reactors XML effects without LuaCs and do not require the Home & Harbor DLC.
