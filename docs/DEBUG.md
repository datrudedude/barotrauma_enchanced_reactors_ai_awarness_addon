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

Single-player files live in `<mod>/Logs`. Server files live in `EnhancedReactorAI/Logs` under the server working directory. The fallback is `EnhancedReactorAI/<role>/Logs` under local application data. At startup, even with recording off, the mod cleans both log directories in the background. It removes inactive ERAI round folders (`.tmp`) and unfinished exports (`.partial`) regardless of age. There is no recovery of unsaved rounds. Completed ZIPs expire after 72 hours. Copy any report you want to keep outside `Logs`.

Cleanup skips active recordings, redirected directories, links and temporary folders with unfamiliar contents. A locked or inaccessible entry can remain until a later startup. A game that distributes the entire mod directory can include local reports.

## Visual AI diagnostics

In any single-player round with a Debug build, open F3 and enter `erai_debug`. Close the console to inspect the world. The command works independently of `erai_test`. The recorder runs independently of the overlay.

| Command | Result |
| --- | --- |
| `erai_debug` | Toggle the overlay. Each fresh start opens the compact view with history collapsed. |
| `erai_debug full` | Switch between compact and detailed labels and task lists. History visibility stays independent. |
| `erai_debug npc` or `erai_debug paths` | Toggle NPC cards or routes. |
| `erai_debug nodes` | Toggle the focused NPC’s personal radiation field (off initially). Pin a bot or hover its card. |
| `erai_debug threats` | Toggle source markers, ranges and remembered locations. |
| `erai_debug tasks` or `erai_debug history` | Toggle the assignment list or recent decisions. |
| `erai_debug focus 184` | Pin an NPC or physical source by entity ID. Replace 184 with the displayed ID. |
| `erai_debug focus clear` | Clear the pin. |
| `erai_debug help` | Show command syntax. |

Hover over a world label for details. **Alt + left click** pins a label or a task, candidate or witness in the panel. Repeat on the same object or click empty space with Alt held to clear. Alt-click **[+] History** to show earlier decisions or **[-] History** to collapse them. Recording continues while collapsed. Scroll over the panel with the mouse wheel. If a contaminated NPC has both a character and a source card, select the source card to see who knows about them. Numeric focus prefers the NPC.

Compact labels show the NPC and current task. Pin the NPC to compare the selected objective chain with the priorities of competing roots. The panel shows assignment IDs, state, staffing, target, current reservations and known threats.

For player treatment, compare the patient team with the worker's. A friendly visitor from another crew should produce `player outside crew`. Spray entries include patient state, aim point, worker position, the first obstruction or predicted contact, and sampled changes in charge and contamination. Check `progress` to distinguish actual treatment from an attempt. Try a prone patient beside a ladder with a bystander between the worker and the patient. The charge should stay steady while the line is blocked.

During spray treatment, `Move off ladder` shows the trip to a landing. Check that the tank stays reserved and its charge remains steady while the worker climbs. `No reachable spray position` indicates a five-second delay for this worker and patient. The supplies should be free for other assignments.

For equipment access, compare active claims with the worker’s inventory. Waiting assignments do not hold future resources. An item on another character is not a supply, even when that character is unconscious or dead.

| Mark | Meaning |
| --- | --- |
| Solid cyan line, yellow point, white diamond | Remaining native path, next waypoint and end. Segment colors show the personal risk at the next path point. |
| Red cross | Unreachable native path or rejected planning target when one was recorded. |
| Gray, yellow, orange or red marker | Unreported physical source, legacy unidentified signal, detected threat or high severity. A resolved marker lasts up to three seconds. |
| Amber memory marker and dashed connector | The selected bot plans around a different location from the physical source. |

The circle shows the source range. Living emitters have a physical circle starting at 10 units. When treatment takes the dose below 10, a retained patient record has no emission circle. Actual detection also depends on the sensing rules. Knowledge counts use living human bots in the round. A report records its broadcast channel. A recipient may also have heard it locally. The base value on each known source excludes attenuation, gear and other emitters. Check the actor’s current equipment and the personal decision events for the combined result.

The candidate list shows local decisions. Compare the calculated risk, avoidance priority and work priority with the actual selection. The overlay draws the remaining native path, not predicted supply stops.

The panel keeps up to 200 entries, groups repeated refusals and filters by the pinned worker or source. Enabling diagnostics mid-task shows current state immediately. Earlier decisions and observation times may be unavailable. Resetting a test scene clears the panel and keeps diagnostics enabled. Ending the round closes the overlay.

### Save a recording for analysis

Switch to Diagnostic before reproducing a failure. Use **Alt + left click [Save]** or the console save command. Include the approximate time, expected action and observed behavior with the ZIP. Review it before sharing. Character records use Player #ID for players, retain NPC names, roles and game IDs, and omit account, network and machine identifiers. The report includes the level seed and enabled content package names.

Start with `summary.txt` for frequent retries and end reasons. Check `session.json` for the build and mods. Search `events.txt` by NPC or target, then join `events.jsonl` by round, event, task, attempt and threat IDs. A repeat row counts consecutive identical observations. Missing values may mean that a check never ran. Calculated risk and spray projections describe predictions. A returned use call or a decrease in tank charge alone cannot confirm a hit.

The `snapshots` folder contains state JSON and, in Diagnostic, timeline JSONL. Repeated attempts, a failed transfer, spending charge without improvement and a missing assignment can trigger captures. The timeline retains up to ten preceding seconds and adds up to three seconds afterward while recording continues. Save again after that interval to include the tail.

### Radiation nodes

Pin an informed NPC and enable `erai_debug nodes`. Gray means no known contribution, not proof of safety. Green means priority up to 3, yellow below 45, orange below 60, red below 81 and violet at the cap. Cyan marks the current node; white marks the withdrawal goal. In full mode inspect the node ID, summed intensity and personal priority near the pointer. The threat layer shows physical radii separately. A closed door changes the field, not the circle. Visual previews use separate storage and never populate gameplay caches.

- **Basic:** follow `refuge.selected` and `refuge.end` by actor, task and node. A null node on a hold means no sufficiently better point was found.
- **Detailed:** compare `radiation.node` (threat ID, radius, base intensity, distance, propagation, cover and contribution), `avoidance.priority`, `path.radiation` (peak node), and `target.blocked` / `target.unblocked`. An out-of-range sample has zero contribution and no distance or cover measurement. Uniform effects and carried rods need no cover check.
- **Diagnostic:** timeline actors include the last evaluated exposure and planned refuge when available. `nodeCache` holds cumulative hits, evaluations and physical rays for the round. An absent exposure means no current sample, not zero radiation.

For a repeated hold, inspect `refuge.selected.search` (Detailed or higher). `currentNode` is the worker's local sample, not the destination. Compare rooms visited (`rooms`) with those admitted (`allowedRooms`), then indexed points visited (`indexed`) with points scored (`evaluated`). Points skipped before scoring include unsuitable anchors, retries and points farther than the best choice. `insufficient` counts scores that failed both safety and improvement thresholds. Zero evaluations do not establish that every destination was dangerous.

In Diagnostic, a hold with no current node includes `search.startIndex`. Compare the global waypoint count at indexing (`indexedCount`) with `liveCount`, then the starting room's indexed and live path counts (`indexed`, `live`) and their overlap (`matched`). Equal global counts can hide missing room bindings. `disabled` and `removed` count flags on live list entries and can overlap. A mismatch is evidence about the index, not proof that a ladder was traversable.

### Diagnosing an exposed rod

Follow the same rod and task IDs. A `fire in room` or `player present` wait can occur before a worker considers equipment. In Detailed, `cleanup.destination` identifies the candidate, condition, container, access point, effective room, capacity and rejection. For a stowed crate, compare `storageType`, `access` and `itemRoom`. A null rejection means the candidate passed those checks, not that it was reserved. Compare `assignment.candidate` and `assignment.change` to see who actually started. A rejected reactor does not imply that a crate is missing.

`lastResort` marks the separate temporary-placement pass. Basic records the predicted peak before and after in `cleanup.relocation`; `cleanup.transfer` with action `relocate` or `return` records the actual floor release. Neither is a containment confirmation. Compare `target.blocked` with `target.unblocked` for the same worker, job and target. Both identify the blocking node; the latter includes the original and reviewed required priorities. A changing node under the worker should not by itself reopen a dangerous route.

### Crew drill timelines

For a multi-incident server exercise, see [End-to-end crew drills](TEST.md#end-to-end-crew-drills). Select a trial in the generated timeline and click an event or scrub through the duties. Use the worker and target IDs within the **same** round. The timeline starts after a four-second setup; ZIP timestamps start with the recorder. Align them using the same detection or transfer event. Each trial links its own verified ZIP when recording is enabled. ZIP retention is independent of the batch; copy logs you want to keep before they expire.

A selected task is not proof of action. Compare clearance times with charge consumption, wall opening, actual hostile hits and transfer confirmations. For a burst of short returns, use Detailed and trace `objective.selection`, `attempt.ended`, `target.blocked` and `path.radiation` for that worker. An injured combatant may briefly disengage; the same person can resume combat without a new source. The plain control is useful for identifying switches that also occur without radiation.

### Fire, air and merchants

- **Detailed:** `fire.priority` records the native bid and the new value when the addon raises it to 85. It applies even without a radiation report. This is not a firefighter assignment. Compare the selected native objective and the `fire in room` cleanup wait. Stronger life-saving work can still win.
- **Basic:** `travel.gear` observes the game's mask or suit search on an addon trip. Follow `started`, `completed` and `abandoned` for the same attempt. A start alone does not prove that the bot obtained anything: the parent can be interrupted. The oxygen and pressure fields describe the destination, not every reason the game might want gear. `protection.request` and `protection.result` describe ER protection instead. Here `air=true` means a mandatory radiation suit must also supply air. For ordinary repair and firefighting, inspect `target.evaluation` and `path.radiation`.
- **Basic:** `travel.abandoned` snapshots the current step, destination, rooms, path state, cached target flags and child **before** native steering resets. Compare the destination with the rod and the last successful `pickup.result`: `worker approach failed` and `crate trip to rod failed` are different legs. A deselection alone is neither. **Detailed** adds the distinct rooms on the existing path and the worker's cached unsafe/unreachable flags. An unsafe room on that path is evidence about this attempt, not proof that no route exists.
- **Detailed:** follow `protection.candidate` by worker, target and suit. `air` and `pressure` describe the requirements. `rejection` distinguishes an air trip cooldown, insufficient tank oxygen, inadequate pressure protection, a pickup requiring diving gear, unsafe pickup exposure and insufficient radiation protection. A null `predicted` means the suit was rejected before calculating protected risk. Repeated checks are expected; repeated `target.unblocked` followed immediately by `target.blocked` for unchanged conditions are not.
- **Basic:** `merchant.trade` records closure and reopening, with `danger` at the worker and `unsafePost` at the wait destination. Verify in single-player and with a connected client that the shop closes during exposure and reopens at the original store when safe. The addon must not restore a wait order replaced by the game.

### Outpost stock

Basic `outpost.stock` records the prefab, count before stocking, round (1–3) and result (`queued`, `no slot` or `missing prefab`) for each missing unit. A queued item is not a confirmed delivery: a cabinet can fill or disappear before the game processes it. `outpost.stockFailed` records the stage (`queue`, deferred `placement`, or initial suit `contents`) and exception type. A failure stops only the affected pass or callback, not the round. The `outpost stock:` scenario group deliberately injects one inventory enumeration error.

Detailed `outpost.ownership` records the new item's target ID, its immediate owner ID (null for a floor crate), `allowStealing` and the game's `illegitimate` result. Look for the suit ID as the initial oxygen tank's owner. A free cabinet should produce `illegitimate: false`. Player outposts and unrelated items bypass this callback's marking step and produce no ownership event.

### Reactor operation

Use the `fuel work:` server filter with Detailed or Diagnostic recording. In Basic, follow `reactor.unload` (the exact rod and whether the slot is needed for refuelling), `reactor.warning` (storage, access, risk, full reactor or overheating), task stages, `pickup.result` and `cleanup.transfer`. A clear-slot transfer concerns the **safe spare**, not the rod being disposed of. Check the actual parent and subsequent shielding or processing. `reactor.reserve` describes personal gear collection, including the stock check and the bag result.

For a leaking reactor, follow a single worker and reactor ID. Basic `reactor.repairReport` means a native repair loop **accepted a new report**, not that work started. It can recur when the game replaces an autonomous loop. Already reported targets do not produce a new acceptance. In Detailed, compare `knowledge.learn`, the reported electrical skill (`electrical`), `reactor.repairSkill` (selection cutoff changed from 0.4 to 0), and `reactor.priority` (positive child or loop score raised to 78). A zero cutoff is not a zero priority. Check the selected objective, actual condition increase and all-clear separately. If a report is missing, check the worker's specialty, room fire, other repairers and native eligibility before attributing the delay to avoidance.

In Detailed, `reactor.forecast` records the known background, proposed carried contribution, tongs, personal risk, avoidance priority and decision at pickup. Look for a second calculation without tongs after a rejected grip. An allowed forecast is not proof of a successful pickup or a safe journey. Use the Diagnostic movement and equipment snapshots to investigate interruptions.

### Equipment pickup

Basic `equipment.return` reports whether the item was released, stowed or a crate. Check who actually acquired the item; a reservation is not a pickup. Basic `pickup.hands` records the requested item, previous item, resulting left and right hand IDs and outcome (`stowed`, `dropped`, `blocked` or `no usable hand`). A two-handed tool should move only once. Follow it with `pickup.result` or a manual `cleanup.transfer`; making room is not proof that pickup succeeded.

Follow a `CounterPickup` task across attempts. Basic records `pickup.stopped` or an attempt end reason. Native abandonment can end travel; the addon does not impose its own trip deadline.

In Detailed, check the observations in order.

1. `equipment.considered` reports access and ownership. `pickup.route` can explain rejection by a local room or worker check; it is not proof of reachability.
2. `pickup.travel` shows the counter target, completion, abandonment and current selection. Compare the access point after a counter moves.
3. `pickup.reach` covers world items and personal inventory. Compare the worker's room with the access point and read `before` for the item's state. A null `interact` means that check was skipped. Distance alone cannot establish access.
4. Basic `pickup.result` distinguishes the return value of a counter transfer, cleanup equip, tank insertion or sprayer equip call from observed ownership and equipment. Detailed adds `after` with the container and slot. A tank can be loaded while the sprayer is still in a cabinet. Check treatment progress separately.

For a rod, compare `pickup.result` with `cleanup.transfer` to see whether the worker used tongs, picked the rod up directly or failed. A transfer to a crate is not a confirmed cleanup until the lid closes and shielding returns.

Detailed distinguishes a possible source from a rejected destination. In `reactor.leak`, `targetId` is the reactor. Compare its condition, current available fuel and calculated level with `geiger.match` to see whether a pulse was actually matched. In `cleanup.reactorRejected`, `targetId` is the rod and `data.reactor` identifies the proposed destination. A projected leak can exclude an empty reactor before a transfer. Neither event proves that anyone received a dose.

### Checking a trip through radiation

1. In Detailed, inspect `target.evaluation` and `path.radiation` for the same worker. The latter describes the accepted path from the current index, the controlling hazard, the local subjective threat and the two priorities. Kv = 0 removes the extra edge cost, not the corridor check.
2. In Detailed, `avoidance.priority` gives the summed intensity, node and personal priority. `protection.candidate` compares a considered suit against the work priority. Basic links a `protection.request` to its `protection.result`. An optional pickup must be in reach. For a required pickup, check that the actor wears the item before reaching the hazardous node and that the original job resumes from the new position.
3. `target.blocked` and `target.unblocked` identify the worker, target and reason. A failed protective trip and a native movement failure are not the same thing. `avoidance.preempted` means the manager actually selected a withdrawal, not merely that it had a high bid.
4. Reproduce with the `hybrid:` filter. Contrast an uninformed actor with an informed one. Check personal reports and the decision at that time, not just the current physical source marker.

In Diagnostic, compare `tasks[].pickupLocations` for reserved items with the actor's objective, subobjective, path and room. A native goal can finish and idle work resume between counter checks. Leave the result of an unsampled interaction unknown.

### Treatment transitions

Basic records `treatment.posture` with the old and new state and `threat.corpse` with the original threat ID and the state of the emitter handoff. Follow the same attempt ID across a collapse or recovery. Detailed adds `spray.position` on changes of approach, with both rooms, distance and reach. Diagnostic adds the door ID and gap opening when available. Compare `AcrossOpening` and `Blocked` with `spray.projection` and `treatment.result` to check actual progress.

### Geiger readings

Basic shows confirmed threat outcomes. Detailed adds one `geiger.match` per measurement and records rejected startup pulses. Use `npcId` for the carrier and `data.counter` for the device. `StartupStabilization` skips source checks. `NoMatchingSource` means no eligible source in the response area and `OutsideEmissionRange` means all checked sources were too far away. Neither creates an alert. `SourceIdentified` lists the source and threat IDs in matching order. `RememberedEmitter` marks an inference from recent contact. The nearest candidate's distance and range explain misses. The check count includes live rechecks between scans.

Diagnostic adds `geiger.state` transitions (Started, Ready, Stopped) and pulse timing and positions at sampling. Compare the estimated onset with Started plus 0.6 seconds. A pulse that began earlier can still be playing at Ready. Routine misses do not trigger snapshots.

### Personal exposure

Use the `personal exposure` server filter. For a manual check, keep counters off, conceal an active rod in an ordinary cabinet and watch a nearby bot. The overlay shows `symptoms` for direct recognition and `known exposure` for the patient's own discovery. Other bots can learn from local or radio reports.

For the `player exposure` cases, look for `player symptoms` on the source and `player exposure` on the patient in the overlay. In the report, `npcId` identifies the witness. Symptom, window, match and contact events include `data.patientId`. A contamination event targets the player and links to the source via `data.causeThreatId`. For a late discovery, compare `data.delayed` and `data.room` with the last visible player position. Check the next sighting and the treatment attempt after confirmation.

- **Basic** records `exposure.symptoms` for the inferred source and `exposure.contamination` when a patient recognizes the cause, changes emission band or completes the episode. Use `speech.allowed` and `speech.dropped` to distinguish addon speech decisions from delivery of knowledge. The game can still suppress an allowed line. Follow `data.causeThreatId` back to the source and `threatId` forward to the patient's `task.created` and treatment attempt. An inference can have several plausible causes. The selected key explains which known source was sufficient.
- **Detailed** adds `exposure.window` with the sampled strength, baseline, elapsed seconds and growth. `exposure.match` counts matches, candidates outside range and candidates in other response areas. It lists qualified contamination causes separately. Follow `exposure.contact` by NPC and target ID for contact start, interruption and qualification. The duration uses unpaused seconds. A qualified contact requires Medium or higher for at least three seconds and a dose increase. Qualification may precede both source identification and the 10-unit alert threshold. Compare `knowledge.learn`, `risk.source` and assignment events to see how the observation affected a decision. A `assignment.orderReleased` event identifies the worker whose order ended and the treatment task due for reconsideration.
- **Diagnostic** captures a rate-limited `radiation symptoms` snapshot and follows the bot in the existing timeline for three seconds. Check health, position and the selected objective. The window event supplies the earlier sickness baseline even if the bot was idle before detection.

### Checking assignments and native selection

- **Basic:** follow `assignment.change` by assignment ID, target and worker. Compare assigned, started, deselected, reviewed and removal reasons. A pause can end an attempt without ending the assignment. For a transfer caused by stronger work, `assignment.change` records `higher priority work` with the current objective, its priority and the replacement's ID in `handoff`. Follow the same task ID to the new assignment. Waiting decisions are linked by response kind and target, not by whichever other attempt the worker is running. `objective.selection` records selection and deselection, the priority and the current native root. `objective.personal` covers personal requests. `task.closed` retires a pending task.
- **Detailed:** compare `assignment.candidate`, `target.evaluation` and `objective.priority`. `assignment.occupied` shows the selected objective and the two priorities during initial ranking. This means lower preference, not rejection. Check `equipment.return.wait` and `equipment.return` for returns.
- **Diagnostic:** compare the actor's assignments, native roots and selected chain. Follow the timeline for native wait and sort timers, path nodes and velocity. Selection alone does not establish movement.

Run the `task planning` scenarios. For two rods, expect two assignments but one cleanup root and one running attempt. When fire interrupts a carrier, check that the rod is dropped, the cleanup assignment survives and a new attempt resumes after the fire. The native fire loop should retain its own targets; no separate fire job should appear.

## Ladder exits

Use the `ladder refuge` server filter. In an enabled report, follow the patient by `npcId` and inspect `avoidance.landing` events during the personal avoidance attempt. The mode distinguishes treatment waits from retreats. Compare the current room, refuge, chosen waypoint and its room. The reasons `local` and `adjacent` describe path selection, `unsafe` and `reselect` explain a discarded point, and `descend` or `retry` describes the fallback. `dismount` records a release near a solid floor. Only `grounded` confirms that the patient is off the ladder and on the floor. For a spray attempt, match its target ID to the patient and check `treatment.result`. A failed worker approach alone does not establish that the patient was climbing.

## Player radiation reports

Basic records `radiation.playerReport` with the player ID, target hull ID, source count and radiation recipient count. `fireReportSent` means the native fire report handler was called; `fires` counts physical fires in that hull. Neither confirms that a bot accepted or fought a fire. Basic `fire.rodAlert` records a newly accepted native target from personal rod knowledge: NPC ID, rod target ID and `room`. It does not indicate ignition cause, selection or extinguisher use. Compare `fire.priority`, the selected objective and the end of the `fire in room` wait. Detailed links individual `knowledge.learn` events with method `PlayerReport` to the threat IDs. Compare `geiger.match` for independent Low readings and `objective.priority` for the treatment score as the patient's contamination falls.

## Refuge and treatment decisions

Basic records the starting compartment, destination, chosen node, hold flag and starting and destination intensities in `refuge.selected`. A failed native approach can cause another local choice. If an emergency is waiting, an unreachable committed trip can produce `refuge.end` with `unreachable during emergency` before a successful `refuge.selected`.

Basic `treatment.patientAvoidance` links the worker (`npcId`) and patient (`targetId`). Between `ignoreWorker: true` and `false`, the patient ignores the worker's contamination, not carried rods. Check other contributions in the patient's Detailed `radiation.node` events. This exception does not reduce the worker's estimate of risk from the patient.

Basic `reactor.repairBlocked` records the repairer, reactor, compartment (`room`) and known exposed rod (`rod`). A blocked bid does not prove repair had already started. Compare rod clearance, repair selection and condition changes. Use the `response conflict:` filter to exercise both decisions.

## Extending diagnostics

Choose the lowest level that needs each fact. Levels are cumulative. Detailed includes Basic, and Diagnostic includes both. Keep the main event small and link additional evidence through the relevant threat, task, attempt or interaction IDs. Keep the task ID when another worker retries the same job and give each attempt a new ID.

| Level | Question the report should answer | What to record |
| --- | --- | --- |
| Basic | What happened and why did the outcome change? | Threat discovery and resolution, task creation, assignment, stage changes, retries, cancellation reasons, failures and completion. Keep this affordable for continuous use in Release. |
| Detailed | Why did the planner choose this option? | Candidate rankings, rejection reasons, accepted corridor, known risk, resources and interaction checks. |
| Diagnostic | What changed over time around a failure? | Bounded samples of movement, physical state and limb positions, automatic snapshots and their timelines. Manual snapshots remain available at every enabled level. |

### Example: decontamination

- **Basic** records who took the task, when the worker started spraying, whether treatment progressed and why the attempt ended. Spending charge without reducing contamination is worth reporting even at this level.
- **Detailed** explains worker and equipment selection. Link the projected contact (`spray.projection`), the return from the device call (`spray.useReturned`) and the next observed dose result (`treatment.result`) using the interaction ID when available.
- **Diagnostic** adds the worker and patient's positions, ladder and body state over time, and limb positions in the snapshot. Use these to investigate a stall or an ineffective spray.

Distinguish observations from calculations and inferences. A ray intersection is a prediction. A returned device call, a charge decrease and a contamination change are separate observations. Mark an unconfirmed hit as unknown. If a check never ran, leave its result unevaluated.

### Safety and cost

- Check that recording is active and the level permits the event before computing diagnostic values, formatting strings or allocating collections. Off must skip all telemetry-only work. Reuse results from gameplay. Never repeat eligibility checks, objective validation, random selection, pathfinding or tool use for a report.
- Reserve periodic sampling for Diagnostic. Bound its frequency, memory and snapshot rate using the existing [recorder limits](IMPLEMENTATION.md#debug-client-overlay). Group only consecutive identical low-value observations and preserve transitions, counts and timing.
- Guard argument evaluation and observer callbacks separately from gameplay actions. Capture, rendering or storage failures must leave AI updates, dispatch, cleanup, native hooks and campaign saves operational. Send only serialized data to the background writer.
- Use the shared character identity formatter for player names, including in snapshots. Keep NPC names, roles and game IDs. Exclude account, network and machine identifiers, absolute paths and raw exception messages from reports.

### Review checklist

Use the [server report checks](TEST.md#report-checks) and a scenario that exercises the changed behavior.

1. Can Basic reconstruct the sequence and the reason for the outcome?
2. Can Detailed explain the worker, equipment and actual path decisions?
3. Does Diagnostic provide enough context to investigate relevant stalls or physical interactions?
4. Can the reader follow related threats, tasks, attempts and interactions across retries and handoffs?
5. Does Off skip capture, and do gameplay outcomes and saves survive observer and storage failures?

### Existing exceptions

The current recorder includes per-dose charge and contamination values in Basic `treatment.result` events. Keep new per-interaction measurements in Detailed unless they are essential to explain a Basic outcome. Some existing task descriptions and stage strings are also prepared while recording is off. Guard new diagnostic-only preparation before it runs.

## Manual scenarios

Use the Debug package for Barotrauma `1.15.40.0`. In a `rod-floor` scene aboard a submarine, stay in the compartment and verify that NPCs report the rod but leave it on the floor. Step into the next compartment to allow cleanup. Return before pickup to interrupt it, then leave again. Returning after pickup should allow delivery to continue.

In a disposable round, run `erai_test start rod-carry spawn-npcs` with free hands. Check that the uranium rod glows and an unprotected witness nearby receives real ER exposure. End the scene after the check: this is no longer a tag-only source. The `incident:` server scenarios exercise the same activation code and subsequent emergency work.

Issue **Wait** to a responder carrying a rod. Check that cleanup at 80 continues, then the still-valid order resumes. Repeat and cancel the order during cleanup: the addon must not recreate it. A severe known hazard can instead raise withdrawal to 81 and interrupt the carrier.

Create a patient with `geiger character` and place a charged sprayer nearby. Compare travel before and after a report, then with a suitable suit. Confirm actual contamination reduction. During cleanup invalidate the selected destination and check for a replacement before the next transfer.
