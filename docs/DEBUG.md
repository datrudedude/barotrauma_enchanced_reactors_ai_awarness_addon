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
| `erai_debug threats` | Toggle source markers, ranges and remembered locations. |
| `erai_debug tasks` or `erai_debug history` | Toggle the assignment list or recent decisions. |
| `erai_debug focus 184` | Pin an NPC or physical source by entity ID. Replace 184 with the displayed ID. |
| `erai_debug focus clear` | Clear the pin. |
| `erai_debug help` | Show command syntax. |

Hover over a world label for details. **Alt + left click** pins a label or a task, candidate or witness in the panel. Repeat on the same object or click empty space with Alt held to clear. Alt-click **[+] History** to show earlier decisions or **[-] History** to collapse them. Recording continues while collapsed. Scroll over the panel with the mouse wheel. If a contaminated NPC has both a character and a source card, select the source card to see who knows about them. Numeric focus prefers the NPC.

Compact NPC labels show the worker and current addon task, falling back to the native objective. Detailed labels include native objective priority and the addon step when applicable. Pin a worker to see the full native objective chain, order, gear, reservations and route. The panel shows the active head and queued assignments with priority, assigned/desired workers, minimum crew, forecast cost, exposure and equipment IDs. Personal reactions follow ordinary work and are excluded from the totals.

For player treatment, compare the patient team with the worker's. A friendly visitor from another crew should produce `player outside crew`. Spray entries include patient state, aim point, worker position, the first obstruction or predicted contact, and sampled changes in charge and contamination. Check `progress` to distinguish actual treatment from an attempt. Try a prone patient beside a ladder with a bystander between the worker and the patient. The charge should stay steady while the line is blocked.

During spray treatment, `Move off ladder` shows the trip to a landing. Check that the tank stays reserved and its charge remains steady while the worker climbs. `No reachable spray position` indicates a five-second delay for this worker and patient. The supplies should be free for other assignments.

For an equipment handoff, pin the replacement worker. Look for `Reserved equipment` and the original holder ID. With no usable alternative, a friendly bot can drop idle equipment after assignment. On a voluntary handoff or when that NPC wakes, `Awake NPC dropped reserved equipment` should keep the reservation on the same item. `Collected equipment` records a direct transfer and `Equipment access changed` indicates a change of holder or loss of access, including a player waking up.

| Mark | Meaning |
| --- | --- |
| Solid cyan line, yellow point, white diamond | Remaining native path, next waypoint and end. Orange and red segments enter rooms with known radiation. |
| Dashed green line | Approved route for the highlighted worker. Numbered stops show planned exposure per leg. |
| Red cross | Unreachable native path or rejected planning target when one was recorded. |
| Gray, yellow, orange or red marker | Unreported physical source, legacy unidentified signal, detected threat or high severity. A resolved marker lasts up to three seconds. |
| Amber memory marker and dashed connector | The selected bot plans around a different location from the physical source. |

The circle shows the source range. Living emitters have a physical circle starting at 10 units. When treatment takes the dose below 10, a retained patient record has no emission circle. Actual detection also depends on the sensing rules. Knowledge counts use living human bots in the round. A report records its broadcast channel. A recipient may also have heard it locally. The risk value for a single source is a baseline before any route-specific gear changes or combined exposure.

The task panel lists active assignments and recent requests still waiting for a worker or resources. Pin a worker or source for the last candidate comparison. Preliminary rank and ID determine which three candidates enter the comparison. The lowest feasible remaining cost wins. A ranked candidate whose route was never tested is marked `ranked, not tried`. Route cost and exposure are separate checks. An otherwise cheap plan can exceed the exposure limit.

The panel keeps up to 200 entries, groups repeated refusals and filters by the pinned worker or source. Enabling diagnostics mid-task shows current state immediately. Earlier decisions and observation times may be unavailable. Resetting a test scene clears the panel and keeps diagnostics enabled. Ending the round closes the overlay.

### Save a recording for analysis

Switch to Diagnostic before reproducing a failure. Use **Alt + left click [Save]** or the console save command. Include the approximate time, expected action and observed behavior with the ZIP. Review it before sharing. Character records use Player #ID for players, retain NPC names, roles and game IDs, and omit account, network and machine identifiers. The report includes the level seed and enabled content package names.

Start with `summary.txt` for frequent retries and end reasons. Check `session.json` for the build and mods. Search `events.txt` by NPC or target, then join `events.jsonl` by round, event, task, attempt, threat and plan IDs. A repeat row counts consecutive identical observations. Missing values may mean that a check never ran. Calculated risk and spray projections describe predictions. A returned use call or a decrease in tank charge alone cannot confirm a hit.

The `snapshots` folder contains state JSON and, in Diagnostic, timeline JSONL. Repeated attempts, stalls, a failed transfer, spending charge without improvement and a missing assignment can trigger captures. The timeline retains up to ten preceding seconds and adds up to three seconds afterward while recording continues. Save again after that interval to include the tail.

### Equipment pickup

Follow a `CounterPickup` task across attempts. In Basic, `pickup.stopped` identifies the first failed pickup update condition. A deadline and an abandoned goal share the older travel failure message. Cancellations by the task manager can appear only in `attempt.ended`.

In Detailed, check the observations in order.

1. `equipment.considered` shows access and ownership. `pickup.route` shows whether the route filter accepted the item. Same-room candidates skip pathfinding. A failed search can prevent assignment altogether.
2. `pickup.travel` shows the counter goal, remaining time, completion, abandonment and whether the goal is current. Compare its target with the access point if the counter moved.
3. `pickup.reach` covers world items and personal inventory. Compare the worker's room with the access point and read `before` for the item's state. A null `interact` means that check was skipped. Distance alone cannot establish access.
4. Basic `pickup.result` distinguishes the return value of a counter transfer, cleanup equip, tank insertion or sprayer equip call from observed ownership and equipment. Detailed adds `after` with the container and slot. A tank can be loaded while the sprayer is still in a cabinet. Check treatment progress separately.

For a rod, compare `route.alternative` suit, tongs, destination, cost and exposure with `plan.review`. The same cabinet can appear on two legs. `route.excluded` records blocked legs or exhausted query budgets. Basic `cleanup.gear` shows the choice and the end of preparation, including what the worker equipped. Selection can precede reservation. Detailed adds equipment excluded during reevaluation. Older reports used expiry flags for the fixed preparation timers. Check `cleanup.transfer` for the actual pickup method.

Detailed distinguishes a possible source from a rejected destination. In `reactor.leak`, `targetId` is the reactor. Compare its condition, current available fuel and calculated level with `geiger.match` to see whether a pulse was actually matched. In `cleanup.reactorRejected`, `targetId` is the rod and `data.reactor` identifies the proposed destination. A projected leak can exclude an empty reactor before a transfer. Neither event proves that anyone received a dose.

### Travel timing

Follow `movement.transition` by worker, attempt, step and resource. Basic gives the start, end, outcome and elapsed seconds. Distinguish `transition timeout`, `movement stalled`, abandonment and the overall `cleanup.timeout`. The task summary records total attempt duration. A new goal for the same resource does not imply a fresh allowance.

Detailed adds `timing` with predicted and allowed seconds, time remaining and the actual-to-predicted ratio (null for a zero prediction). Check `cleanup.budget` for the minimum, movement including prior trips, action allowance and total. Compare `seconds` on `route.alternative` and `plan.review` with individual legs. A `risk.segment` can have nonzero duration and zero contribution. Candidate edge calculations have `route=false`. Multiple route alternatives and reviews can cover the same geometry, so use the selected plan for totals. Diagnostic task snapshots include the current transition and remaining assignment time.

Look for `pickup.approach` after native arrival without access or a change of target. A closer approach can belong to the same attempt. Use `cleanup.gearSkipped` to identify an item released during preparation and follow the revised plan before counting a failed job.

In Detailed, compare `movement` and individual `legs` in `route.alternative` with the corresponding entries in `plan.review.costs`. Arrival coordinates are estimates. Compare Diagnostic `plannedPickups` with `pickupLocations` to distinguish a predicted stop from the physical cabinet. Check `kv` and `tongsProtection` separately. `exposure` already includes the task coefficient. The segment factors in `risk.segment` show the applied reduction. Tongs cannot reduce travel exposure when the plan ends at rod pickup.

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
- **Detailed** adds `exposure.window` with the sampled strength, baseline, elapsed seconds and growth. `exposure.match` counts matches, candidates outside range and candidates in other response areas. It lists qualified contamination causes separately. Follow `exposure.contact` by NPC and target ID for contact start, interruption and qualification. The duration uses unpaused seconds. A qualified contact requires Medium or higher for at least three seconds and a dose increase. Qualification may precede both source identification and the 10-unit alert threshold. Compare `knowledge.learn`, `risk.source` and queue events to see how the observation affected a decision. A `queue.orderReleased` event identifies the worker whose order ended and the treatment task due for reconsideration.
- **Diagnostic** captures a rate-limited `radiation symptoms` snapshot and follows the bot in the existing timeline for three seconds. Check health, position and the selected objective. The window event supplies the earlier sickness baseline even if the bot was idle before detection.

### Checking the queue

Use `queue.change` to follow an assignment through selection, activation and removal. Compare the assignment ID with the task and attempt IDs. A second responder has a distinct attempt for the same task. In Detailed, `queue.candidate` shows the retained prefix, cancellation cost, remaining cost and exposure and whether the aggregate limits applied. `queue.personal` tracks personal requests and pauses. `equipment.retained` shows a reservation carried over into another assignment. `equipment.return.wait` records the safe interval before a borrowed suit can be returned. `equipment.return` records a tool drop. `fire.knowledge` distinguishes vanilla visibility and reports from known radiation. `task.closed` retires a pending task when its source is no longer eligible.

To reproduce a handoff, filter server scenarios on `task planning`. In the two-firefighter case both responders start together. After the first dies the second keeps the original objective. In the two-rod case only the head starts. Inspect the queue on the worker's snapshot and compare the second activation against its earlier forecast.

### Checking a pause between jobs

Compare the times of `attempt.ended`, `queue.change` or `queue.personal`, and `objective.selection` for the NPC. Basic records the previous, requested and selected objective types, whether the previous goal was background work and whether the requested instance won. Use the task and attempt IDs to distinguish successive goals of the same type.

Detailed adds `objective.travel` with priorities, the wait timer and path changes. A changed path with `reset=false` can mean native selection already replaced or cleared it. Diagnostic timelines include the native wait and sort timers alongside the current objective, subobjective, path nodes and velocity. Selection alone does not establish that the NPC moved.

## Ladder exits

Use the `ladder refuge` server filter. In an enabled report, follow the patient by `npcId` and inspect `avoidance.landing` events during the personal avoidance attempt. The mode distinguishes treatment waits from retreats. Compare the current room, refuge, chosen waypoint and its room. The reasons `local` and `adjacent` describe path selection, `unsafe` and `reselect` explain a discarded point, and `descend` or `retry` describes the fallback. Only `grounded` confirms that the patient is off the ladder and on the floor. For a spray attempt, match its target ID to the patient and check `treatment.result`. A failed worker approach alone does not establish that the patient was climbing.

## Refuge and treatment decisions

Basic records `refuge.selected` with the starting compartment, destination, hold flag, cost and weighted exposure. A held position has zero travel cost. Check treatment rejection and stop reasons for a patient carrying an exposed rod or a compartment above Medium.

Detailed adds `refuge.candidate` for each route search. Compare costs within the same threat level and check feasibility against the limit. In `risk.segment`, an excluded starting segment retains its duration and reports the omitted dose in `excludedDose`. For `treatment.environment`, compare the task and environment bands and check the source, rod and tongs fields. Only the environment band controls the Medium threshold.

## Extending diagnostics

Choose the lowest level that needs each fact. Levels are cumulative. Detailed includes Basic, and Diagnostic includes both. Keep the main event small and link additional evidence through the relevant threat, task, attempt, plan or interaction IDs. Keep the task ID when another worker retries the same job and give each attempt a new ID.

| Level | Question the report should answer | What to record |
| --- | --- | --- |
| Basic | What happened and why did the outcome change? | Threat discovery and resolution, task creation, assignment, stage changes, retries, cancellation reasons, failures and completion. Keep this affordable for continuous use in Release. |
| Detailed | Why did the planner choose this option? | Candidate scores and rejection reasons, route alternatives, exposure calculations, resource availability, reservations and individual interaction checks. |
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
2. Can Detailed explain the worker, equipment and route choices, including rejected alternatives?
3. Does Diagnostic provide enough context to investigate relevant stalls or physical interactions?
4. Can the reader follow related threats, tasks, attempts and plans across retries and handoffs?
5. Does Off skip capture, and do gameplay outcomes and saves survive observer and storage failures?

### Existing exceptions

The current recorder includes per-dose charge and contamination values in Basic `treatment.result` events. Keep new per-interaction measurements in Detailed unless they are essential to explain a Basic outcome. Some existing task descriptions and stage strings are also prepared while recording is off. Guard new diagnostic-only preparation before it runs.

## Manual scenarios

Use the Debug package for Barotrauma `1.15.38.1`. In a `rod-floor` scene aboard a submarine, stay in the compartment and verify that NPCs report the rod but leave it on the floor. Step into the next compartment to allow cleanup. Return before pickup to interrupt it, then leave again. Returning after pickup should allow delivery to continue.

To test order priority, issue **Wait** once the responder has the rod in hand or in tongs. Verify they release the rod and follow the order. Leave the dropped rod's compartment so another informed crew member can take over if a suitable destination is available.

To check route exposure, use `geiger character` to create a patient and let a worker hear the alert. Place a charged sprayer nearby. Repeat with a reported source in a room on the way and compare where the worker goes. Record the rooms the worker actually enters, the worker's gear, and which reports they heard. Character sources contribute 5% of their strongest reported level per compartment during treatment. Rods retain their full contribution. A short crossing can still fit the task's exposure limit. For cleanup, make the current destination unavailable while the worker is carrying the rod and watch for a new delivery destination.
