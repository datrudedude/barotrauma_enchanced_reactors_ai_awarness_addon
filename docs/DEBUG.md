# Debugging and manual testing

After implementing a feature or fixing a bug, close Barotrauma and build and install the Debug package into `LocalMods`. Run the command for your OS from the repository root.

| OS | Command |
| --- | --- |
| Windows (PowerShell) | `powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-Mod.ps1 -Configuration Debug -Install` |
| Linux (Bash) | `bash scripts/build-mod.sh --configuration Debug --install` |

For the in-game commands and scenarios, see the [manual test guide](TEST.md#manual-tests-in-barotrauma).

## Round reports

The single-player client and dedicated server record independently. Multiplayer clients do not record server decisions. Use F3 locally, the server console or a server owner/admin account with console access and ManagePermissions. Server command permissions still apply. Remote commands return status only. Ask the operator for the archive.

| Command | Effect |
| --- | --- |
| `erai_debug stats` | Check level, queue losses, rotation, IO errors and save status. |
| `erai_debug off` | Stop collection and hide the overlay. The disabled marker persists in local application data under EnhancedReactorAI and the runtime role. |
| `erai_debug on` | Remove the marker and restore Basic in Release or Diagnostic in Debug. |
| `erai_debug level basic` | Record threats, assignments, stages, handoffs, treatment and outcomes. |
| `erai_debug level detailed` | Add worker comparisons, risk, routes, detector matches, reservations and interactions. |
| `erai_debug level diagnostic` | Also sample participants at up to 10 Hz and capture automatic snapshots. |
| `erai_debug snapshot` | Capture current state and queue a save at any enabled level. |
| `erai_debug save` | Queue the full round report, including hidden events. |
| `erai_debug path` | Locate the archive on this machine. |

Level changes last for the session. Use `on` first if collection is disabled. Campaign saves, round end and manual saves update one ZIP per round. The writer keeps temporary files between exports. Wait for **saved** in stats before copying the file or exiting the process. A failed export leaves the previous ZIP intact. If the primary directory cannot be opened, check the local application data fallback.

Single-player files live in `<mod>/Logs`. Server files live in `EnhancedReactorAI/Logs` under the server working directory. The fallback is `EnhancedReactorAI/<role>/Logs` under local application data. Startup cleanup removes owned files older than 72 hours. Save a separate copy of any report you need to keep. A game that distributes the entire mod directory can include local reports.

## Visual AI diagnostics

In any single-player round with a Debug build, open F3 and enter `erai_debug`. Close the console to inspect the world. The command works independently of `erai_test`. The recorder runs independently of the overlay.

| Command | Result |
| --- | --- |
| `erai_debug` | Toggle the overlay. Each fresh start opens the compact view with history collapsed. |
| `erai_debug full` | Switch between compact and detailed labels and task lists. History visibility stays independent. |
| `erai_debug npc` or `erai_debug paths` | Toggle NPC cards or routes. |
| `erai_debug threats` | Toggle source markers, ranges and remembered locations. |
| `erai_debug tasks` or `erai_debug history` | Toggle the assignment list or recent decisions. |
| `erai_debug focus 184` | Pin an NPC or physical source by entity ID. Replace 184 with the displayed ID. |
| `erai_debug focus clear` | Clear the pin. |
| `erai_debug help` | Show command syntax. |

Hover over a world label for details. **Alt + left click** pins a label or a task, candidate or witness in the panel. Repeat on the same object or click empty space with Alt held to clear. Alt-click **[+] History** to show earlier decisions or **[-] History** to collapse them. Recording continues while collapsed. Scroll over the panel with the mouse wheel. If a contaminated NPC has both a character and a source card, select the source card to see who knows about them. Numeric focus prefers the NPC.

Compact NPC labels show the worker and current addon task, falling back to the native objective. Detailed labels include native objective priority and the addon step when applicable. Pin a worker to see the full native objective chain, order, gear, reservations and route. The priority index within the addon is separate from native objective priority. Larger indices can displace smaller ones.

For player treatment, compare the patient team with the worker's. A friendly visitor from another crew should produce `player outside crew`. Spray entries include patient state, aim point, worker position, the first obstruction or predicted contact, and sampled changes in charge and contamination. Check `progress` to distinguish actual treatment from an attempt. Try a prone patient beside a ladder with a bystander between the worker and the patient. The charge should stay steady while the line is blocked.

During spray treatment, `Move off ladder` shows the trip to a landing. Check that the tank stays reserved and its charge remains steady while the worker climbs. `No reachable spray position` indicates a five-second delay for this worker and patient. The supplies should be free for other assignments.

For an equipment handoff, pin the replacement worker. Look for `Reserved equipment` and the original holder ID. With no usable alternative, a friendly bot can drop idle equipment after assignment. On a voluntary handoff or when that NPC wakes, `Awake NPC dropped reserved equipment` should keep the reservation on the same item. `Collected equipment` records a direct transfer and `Equipment access changed` indicates a change of holder or loss of access, including a player waking up.

| Mark | Meaning |
| --- | --- |
| Solid cyan line, yellow point, white diamond | Remaining native path, next waypoint and end. Orange and red segments enter rooms with known radiation. |
| Dashed green line | Approved route for the highlighted worker. Numbered stops show planned exposure per leg. |
| Red cross | Unreachable native path or rejected planning target when one was recorded. |
| Gray, yellow, orange or red marker | Unreported physical source, unidentified signal, detected threat or high severity. A resolved marker lasts up to three seconds. |
| Amber memory marker and dashed connector | The selected bot plans around a different location from the physical source. |

The circle shows the source range. Actual detection also depends on the sensing rules. Knowledge counts use living human bots in the round. A report records its broadcast channel. A recipient may also have heard it locally. The risk value for a single source is a baseline before any route-specific gear changes or combined exposure.

The task panel lists active assignments and recent requests still waiting for a worker or resources. Pin a worker or source for the last candidate comparison. Cleanup and treatment try lower ranks first, breaking ties by entity ID. A ranked candidate whose route was never tested is marked `ranked, not tried`. Route cost and exposure are separate checks. An otherwise cheap plan can exceed the exposure limit.

The panel keeps up to 200 entries, groups repeated refusals and filters by the pinned worker or source. Enabling diagnostics mid-task shows current state immediately. Earlier decisions and observation times may be unavailable. Resetting a test scene clears the panel and keeps diagnostics enabled. Ending the round closes the overlay.

### Save a recording for analysis

Switch to Diagnostic before reproducing a failure. Use **Alt + left click [Save]** or the console save command. Include the approximate time, expected action and observed behavior with the ZIP. Review it before sharing. Character records use Player #ID for players, retain NPC names, roles and game IDs, and omit account, network and machine identifiers. The report includes the level seed and enabled content package names.

Start with `summary.txt` for frequent retries and end reasons. Check `session.json` for the build and mods. Search `events.txt` by NPC or target, then join `events.jsonl` by round, event, task, attempt, threat and plan IDs. Follow the previous threat ID when a provisional signal is identified. A repeat row counts consecutive identical observations. Missing values may mean that a check never ran. Calculated risk and spray projections describe predictions. A returned use call or a decrease in tank charge alone cannot confirm a hit.

The `snapshots` folder contains state JSON and, in Diagnostic, timeline JSONL. Repeated attempts, stalls, a failed transfer, spending charge without improvement and a missing assignment can trigger captures. The timeline retains up to ten preceding seconds and adds up to three seconds afterward while recording continues. Save again after that interval to include the tail.

## Manual scenarios

Use the Debug package for Barotrauma `1.15.38.1`. In a `rod-floor` scene aboard a submarine, stay in the compartment and verify that NPCs report the rod but leave it on the floor. Step into the next compartment to allow cleanup. Return before pickup to interrupt it, then leave again. Returning after pickup should allow delivery to continue.

To test order priority, issue **Wait** once the responder has the rod in hand or in tongs. Verify they release the rod and follow the order. Leave the dropped rod's compartment so another informed crew member can take over if a suitable destination is available.

To check route exposure, use `geiger character` to create a patient and let a worker hear the alert. Place a charged sprayer nearby. Repeat with a reported source in a room on the way and compare where the worker goes. Record the rooms the worker actually enters, the worker's gear, and which reports they heard. Character sources contribute 5% of their strongest reported level per compartment during treatment. Rods and unidentified readings retain their full contribution. A short crossing can still fit the task's exposure limit. For cleanup, make the current destination unavailable while the worker is carrying the rod and watch for a new delivery destination.
