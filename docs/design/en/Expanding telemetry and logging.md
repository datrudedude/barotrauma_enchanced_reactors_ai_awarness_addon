## Context
The project already has Debug diagnostics, a visual overlay, and event log saving.

We need to expand diagnostics substantially so that a saved log lets us reconstruct NPC decisions, the state of the game world, and the causes of errors.

The main users of these extended diagnostics are the developer and an AI agent to whom the user sends saved logs for debugging and fixes.

## 1. Main objective

Given a log, the developer should be able to answer these questions:

- What happened?
- When did it happen?
- Which NPCs knew about the hazard?
- How did they learn about it?
- Why was a task created or not created?
- Why was a particular worker selected?
- Why were the other candidates rejected?
- What gear was considered?
- Why wasn't apparently available gear used?
- Why was a particular route chosen?
- Why did the NPC stop or change routes?
- What was physically happening to the NPC during the task?
- What was the outcome of the item interaction?
- Why was the task interrupted or deemed unsuccessful?
- Who initiated cancellation?
- Why was there a retry or no retry?
- Why does the NPC still consider a compartment dangerous after the source is gone?

## 2. Identifiers and event relationships

Add identifiers that remain stable within a round:

- SessionID — game session.
- RoundID — game round.
- ThreatID — individual radiation hazard.
- TaskID — task to eliminate a hazard.
- AttemptID — one attempt to complete a task.
- PlanID — specific route and equipment plan.
- EventID — individual log event.

Preserve Barotrauma entity identifiers.

Make it possible to link:

- A hazard and the tasks it generated.
- A task and all attempts to complete it.
- An attempt and the selected plan.
- The original worker and their replacement.
- Old and new plans when replanning.
- Gear reservation and subsequent release.
- Hazard detection and confirmation of resolution.
- A provisional hazard and the source identified later.

Preserve the link to the original task when reassigning it.

Each entry should include game time, an event number or sequence, and available related identifiers.

## 3. Character state

Record worker and target information on assignment, significant state changes, interruptions, and errors.

### General information

- Entity ID.
- Character name.
- Job.
- Team and faction affiliation.
- NPC or player.
- AI controller type.
- Relationship to other task participants.
- Availability for mod tasks.

### Physical state

- Alive or dead.
- Conscious or unconscious.
- Stun.
- Paralysis.
- Whether handcuffed.
- Ability to move.
- Ability to use hands.
- Whether in water.
- Whether on a ladder.
- Whether on a surface.
- Whether ragdolled.
- BodyInRest.
- SimplePhysicsEnabled.
- PhysEnabled for relevant body parts.
- Current speed and direction of movement.
- Facing direction.
- Aim cursor position.

### Medical state

- Current and maximum health.
- Relative health.
- Oxygen level.
- Contamination level.
- Radiation sickness level.
- Radiation resistance.
- Medications and conditions affecting the calculation.
- Protection from worn gear.
- Vulnerability factors used by the mod.

### Spatial state

- World coordinates.
- Local coordinates.
- Compartment ID and name.
- Submarine or outpost ID and name.
- Distance to target.
- Target visibility.
- Whether the character can interact with the target.

Clearly label coordinate systems and units.

## 4. Hazard detection diagnostics

For each detected hazard, record:

- ThreatID.
- Hazard type.
- ID of the actual or suspected source.
- Radiation level.
- Actual location.
- Location known to the NPC.
- Projected location during movement.
- Actual radius of effect, if available.
- Detection method.
- Time first detected.
- Time last confirmed.
- Time last changed.
- List of NPCs aware of it.
- Reason for a change in threat level.
- Reason the hazard was resolved or forgotten.

Distinguish these detection methods:

- Visual observation.
- Geiger counter.
- Spoken report.
- Radio report.
- Container contents inspection.
- Direct interaction.
- Other methods supported by the project.

For Geiger counters, also record:

- Counter ID.
- Owner.
- Power state.
- Remaining charge.
- Signal level received.
- Compartment where the signal was received.
- Signal sources considered.
- Distance to each plausible source.
- Identification result.
- Reason for creating an unidentified hazard.
- Reason for matching the signal to an existing hazard.
- Reason for clearing a provisional hazard.

Pay particular attention to phantom hazards and cases where the source is in an adjacent compartment.

## 5. NPC memory diagnostics

Make it possible to reconstruct each NPC's individual knowledge of hazards.

Record:

- Which hazards the NPC knows about.
- Where the NPC believes they are.
- When and from whom the NPC learned about them.
- Which facts the NPC confirmed personally.
- Which facts came from reports.
- Which information is considered stale.
- Which compartments the NPC considers dangerous.
- Reasons for judging a compartment dangerous or safe.
- Reasons for ignoring new information.
- Reasons for removing a hazard from memory.

Record discrepancies between the actual world state and the NPC's knowledge separately.

Diagnostic information about the actual world state must not become an additional source of in-game knowledge for NPCs.

## 6. Decision-making diagnostics

Record the entire task lifecycle:

- Detection of a reason to create a task.
- Check whether the task can be created.
- Task creation.
- Waiting for a worker.
- Candidate evaluation.
- Worker selection.
- Resource reservation.
- Start of execution.
- Stage change.
- Replanning.
- Interruption.
- Reassignment.
- Retry.
- Success.
- Failure.
- Final cancellation.

It's critical to log cases where a hazard exists and an NPC knows about it but no task is created.

For each rejection, give a specific reason, including the failed condition, actual value, and expected value where available.

Example of the desired detail:

```text
[64.717] Treatment evaluation
  Target: Captain #6176
  IsPlayer: true
  IsBot: false
  Contamination: 48.5
  Eligible: false
  Reason: Patient eligibility check failed
  Check: IsNpc(target)
  Actual: false
  Expected: true
```

Don't stop at general messages such as:

- No eligible worker.
- No available equipment.
- Task failed.
- Route rejected.
- Conditions invalid.

Include the available breakdown of causes with each such message.

## 7. Worker selection diagnostics

For each candidate considered, record:

- Character ID.
- Job and team.
- Ability to perform the task.
- Current commitments.
- Any player orders.
- Any emergency tasks.
- Known hazards.
- Available gear.
- Distance to target.
- Risk assessment.
- Route cost.
- Final score.
- Reason for selection or rejection.

Distinguish rejected candidates from candidates the algorithm never reached because it had already selected a worker.

Record how ties were broken, including selection by character ID and other secondary criteria.

## 8. Subjective threat calculation breakdown

Save intermediate values from existing formulas.

Include all parameters the project actually uses:

- T_env.
- T_task.
- P_tool.
- P_gear.
- P_state.
- Health status.
- Radiation sickness.
- Vulnerability.
- Job factor.
- Medication effects.
- Effects of the gear under consideration.
- Final subjective threat level.
- Time exposed.
- Estimated exposure.
- Permitted exposure limit.
- Route cost.
- Final check result.

For each compartment, record which sources contributed to T_env and T_task and why they were classified that way.

Show the differences between these separately:

- Candidate evaluation.
- Route evaluation.
- Evaluation of the remaining route.
- Actual radiation exposure.

Use existing calculation results. Don't create an independent copy of a formula just for logging.

## 9. Equipment search diagnostics

For each search, save:

- Type of gear required.
- Worker.
- Related task.
- List of matching items considered.
- Check results for each item.
- Reason for selection or rejection.

For each item, record:

- Entity ID.
- Prefab Identifier.
- Current condition and maximum durability.
- Remaining charge or consumable.
- Coordinates.
- Compartment.
- Root owner.
- Immediate container.
- Chain of nested containers.
- Lock status.
- Whether interaction is possible.
- Whether the inventory is accessible.
- Route availability.
- Reservation status.
- Reservation holder.
- Whether the current owner needs the item.
- Acquisition priority category.

Support diagnostics for:

- Sprayers.
- Deconsol tanks.
- Other installed tanks.
- Geiger counters.
- Tongs.
- Shielded cases.
- Protective suits.
- Oxygen tanks.
- Decontamination showers.
- Other gear used by the mod.

For transfers between characters, record:

- Reason for requesting the item.
- Reason for accepting or refusing.
- Owner's state.
- Friendliness check.
- Hazards known to the owner.
- Outcome of voluntarily dropping the item.
- Outcome of physically picking it up.
- Reason for canceling the transfer.
- Ownership changes during the task.

Also record why gear was kept, returned, or dropped after the work ended.

## 10. Inventory diagnostics

When attempting to move an item, record:

- Source inventory and slot.
- Destination inventory and slot.
- Allowed slot types.
- Free compatible slots.
- Occupied hands.
- Whether the item can be equipped.
- Any incompatible contents.
- Results of TryPutItem, Pick, Drop, and similar operations.
- Actual owner after the operation.
- Reason for failure, if available.

For failed operations, include a snapshot of the inventories involved.

It's particularly important to distinguish cases where an item exists and can be found by a search but can't actually be picked up or equipped.

## 11. Route and movement diagnostics

For each route plan, save:

- Start and end points.
- Sequence of stages.
- Sequence of compartments.
- Selected waypoints.
- Route length.
- Estimated duration.
- Estimated exposure.
- Cost of each segment.
- Alternative routes considered.
- Reasons for rejecting routes.
- Pathfinding results.
- Search budget limits and exhaustion.
- Reason for replanning.

For actual movement:

- Current position.
- Target position.
- Current and next waypoints.
- Distance to target.
- Actual displacement over the observation period.
- Speed.
- SteeringManager state.
- Native path state.
- Whether progress is being made.
- Time without progress.
- State of doors, hatches, ladders, and platforms.
- Reason for stopping.
- Reason for declaring the route inaccessible.

Record discrepancies between the route approved by the mod and the route actually taken by vanilla AI separately.

## 12. Decontamination diagnostics

Extend existing spray diagnostics.

Record:

- Worker and patient IDs.
- Patient state.
- Initial and current contamination levels.
- Any hidden radiation sources on a corpse.
- Selected device.
- Installed tank.
- Remaining Deconsol.
- Tank replacement result.
- Worker and patient coordinates.
- Coordinates of the patient's physical body parts.
- Sprayer nozzle coordinates.
- Selected aim point.
- Sprayer direction.
- Actual spray direction.
- Distance to target.
- Angular deviation.
- Physics intersection check result.
- First object or obstacle encountered.
- Specific body part, if available.
- BodyInRest, SimplePhysicsEnabled, and PhysEnabled.
- Device use result.
- Change in charge.
- Change in contamination.
- LastDamageSource before and after use.
- Confirmation of an actual hit.
- Time without progress.
- Reason for adjusting aim.
- Reason for repositioning.
- Positions considered and rejected.
- Reason for ending treatment.

Clearly distinguish:

- A command to spray.
- A predicted physical hit.
- Actual device use.
- Deconsol consumption.
- A confirmed hit.
- An actual decrease in contamination.
- Successful completion of decontamination.

Don't treat Deconsol consumption alone as proof of a hit.

For showers, record controller state, user, installed tank, activation state, and completion conditions.

## 13. Radioactive source cleanup diagnostics

Record:

- Source state.
- Reason for classifying it as dangerous.
- Shielding state.
- Source location.
- Current owner.
- Use of tongs.
- Disposal destination selection.
- Reasons for rejecting alternative destinations.
- Picking up the source.
- Carrying the source.
- Opening the shielded case.
- Placing the source in a container.
- Closing the case.
- Confirmation that shielding has been restored.
- Transfer to a reactor.
- Transfer to a deconstructor.
- Confirmation of destruction.
- Disposal outside the outpost.
- Reason for stopping or reassigning the task.

If a source is lost in transit, record the last known and actual states of the item and its inventory.

## 14. Conflicts with vanilla AI

Add diagnostics for interactions between mod tasks and native AI.

On changes, record:

- CurrentObjective.
- CurrentSubObjective.
- CurrentOrder.
- ForcedOrder.
- Available active orders.
- Priorities of the relevant tasks.
- IsCompleted state.
- Abandon state.
- IsAllowed and CanBeCompleted states, if safe to read.
- Reasons for interruption.
- Presence of a higher-priority task.
- Emergency task status.
- Changes to the selected item.
- Changes in movement control.

Distinguish what initiated cancellation:

- Mod task coordinator.
- Task executor.
- Vanilla AI.
- Player order.
- Character state change.
- Environmental change.
- Loss of a resource.
- Timer expiration.
- Unknown cause.

If the API doesn't reveal the exact cause, mark it as unknown or inferred.

Don't present diagnostic inferences as confirmed events.

Some vanilla AIObjective checks may have side effects. Collecting diagnostics must not trigger extra changes to their state.

## 15. Environmental state

For compartments relevant to the task, record:

- ID and name.
- Submarine or outpost.
- Coordinates and dimensions.
- Water level.
- Oxygen level.
- Dangerous pressure.
- Presence of fire.
- Damage and flooding.
- Presence of hostile characters.
- Door and hatch states.
- Presence of ladders and platforms.
- Known radiation sources.
- Actual radiation sources.
- Reason for classifying the compartment as safe or dangerous.

Collect detailed environmental state for relevant compartments and problematic route segments.

## 16. Automatic state snapshots on failure

Implement diagnostic snapshots.

When a significant failure occurs, automatically save a consistent snapshot of:

- Current task.
- Execution attempt.
- Route plan.
- Worker.
- Target.
- Reserved resources.
- Inventories.
- Known hazards.
- Active tasks of related NPCs.
- Native AIObjective instances.
- Environment.
- Nearby obstacles.
- Recent actions and interaction results.

Snapshot triggers:

- No progress.
- Getting stuck.
- Failed interaction attempt.
- Repeated replanning.
- Several consecutive failed attempts.
- Repeated assignment of the same task.
- Loss of a reserved item.
- Resource consumption without results.
- Unexpected interruption.
- A persistent hazard with no response for a long time.
- A hazard that persists after its source is gone.
- Internal invariant violation.
- Exception.

Guard against generating large numbers of identical snapshots for a recurring error.

Allow manual snapshots through the existing Debug commands or interface.

## 17. Ring buffer of recent actions

Implement a bounded in-memory ring buffer.

Suggested initial parameters:

- History length: 10 seconds.
- Physics sampling rate: 5–10 times per second.
- Record significant events as they occur.
- Allow recording for several seconds after an error.
- Cap memory usage.

On error or manual request, save the buffer contents with the diagnostic snapshot.

Collect detailed physical data primarily for characters involved in mod tasks and their targets.

Don't record the complete state of every game entity on every frame.

## 18. Detail levels

Provide three logging modes.

### Basic

- Core events.
- Hazard detection.
- Task assignments.
- Stage changes.
- Completions and interruptions.
- Main reasons for rejection.
- Identifiers for linking events.

### Detailed

Everything in Basic, plus:

- Candidate scores.
- Subjective threat calculations.
- Equipment searches.
- Reasons items are unavailable.
- Route diagnostics.
- NPC memory changes.
- Conflicts with vanilla AI.
- Interaction results.

### Diagnostic

Everything in Detailed, plus:

- Detailed physics diagnostics.
- Ring buffer.
- Automatic error snapshots.
- Detailed inventory states.
- Body part physics parameters.
- Interaction geometry.
- Movement history.
- Extended environmental information.

If technically possible, allow switching detail levels during play without restarting the round.

Preserve the existing visual Debug interface functionality.

## 19. Output formats

Provide two formats.

### TXT

A human-readable log for manual review.

- Chronological order.
- Clear event names.
- Readable reasons for rejection.
- Easy lookup by character, task, or source.
- Keep the format familiar to users wherever possible.

### JSONL

A structured log for programmatic analysis and AI agents.

- One JSON object per line.
- UTF-8.
- Data schema version.
- Stable field names.
- Store numeric values as numbers.
- Store logical values as booleans.
- Mark missing data explicitly.
- Independence from system locale.
- Stable machine-readable event and reason codes.
- Preserve relationships through identifiers.
- Support sequential reading without loading the entire file into memory.

Example structure:

```json
{
  "schemaVersion": 1,
  "eventId": 1842,
  "time": 138.183,
  "category": "Decontamination",
  "event": "SprayAttempt",
  "threatId": 17,
  "taskId": 42,
  "attemptId": 3,
  "planId": 8,
  "workerId": 6210,
  "targetId": 6176,
  "deviceId": 5672,
  "tankId": 5813,
  "targetState": {
    "isDead": true,
    "isPlayer": true,
    "bodyInRest": false,
    "torsoPhysicsEnabled": false
  },
  "interaction": {
    "aimPoint": "Torso",
    "predictedHit": false,
    "obstacleType": "Structure",
    "obstacleId": 944,
    "deviceUsed": false,
    "confirmedHit": false
  },
  "result": {
    "success": false,
    "reason": "SprayPathBlocked"
  }
}
```

The example illustrates the required level of detail. Decide on the final schema after studying the project architecture.

Generate TXT and JSONL from the same set of diagnostic events to avoid discrepancies.

## 20. Game session information

At the start of the log, save:

- Barotrauma version.
- Enhanced Reactors version.
- Enhanced Reactor AI version.
- Build identifier.
- Git commit, if available at build time.
- Whether the build included uncommitted changes, if available.
- Debug or Release configuration.
- Platform.
- Game mode.
- Simulation type: singleplayer, server, or client.
- Level seed.
- Submarine name and identifier.
- Outpost type and name.
- Player and NPC counts.
- Active mods, their versions, and load order.
- Active mod settings.
- Diagnostic detail level.
- Date and time recording started.
- In-game time recording started.

Save information available through the API and build system.

Don't log secrets, passwords, IP addresses, SteamID values, absolute user paths, or other unnecessary personal data.

## 21. Summary statistics

When recording ends or the log is saved, produce a short summary:

- Observation duration.
- Number of hazards detected.
- Number of hazards resolved.
- Number of active hazards.
- Tasks created by type.
- Successful and failed attempt counts.
- Reassignment count.
- Interruptions by reason.
- Average and maximum task duration.
- Replan count.
- Number of incidents without progress.
- Failed interaction count.
- Number of instances of resource consumption without results.
- Most frequent reasons for rejection.
- Unfinished tasks.
- Number of diagnostic events skipped due to throttling, if any.
- Log size and diagnostic overhead statistics.

Make it easy to identify the most problematic tasks without reading the entire log.

## 22. Performance and reliability

These requirements are mandatory.

- Diagnostics must not alter gameplay behavior.
- Don't run extra path searches for logging.
- Don't perform extra in-game interactions.
- Don't repeat expensive calculations whose results are already available in the working code.
- Don't scan every entity on every frame.
- Don't create large strings or data structures when diagnostics are off.
- Limit memory usage.
- Buffer disk writes.
- Avoid blocking the game thread on file I/O.
- If using a background thread, pass it only data already collected. Don't access game objects from it.
- Bound the write queue.
- Combine consecutive identical events, recording the repeat count and time range.
- Don't lose significant state transitions when combining events.
- Support file size limits and rotation.
- Handle round end, level changes, plugin unloading, and disabling diagnostics correctly.
- Log write errors must not crash the game.
- Estimate the overhead of each diagnostic level using existing test scenarios.

Preserve the existing separation of Debug and Release.

Extended diagnostics are intended for Debug builds by default. Don't add permanent diagnostic overhead to Release without separate agreement.

## 23. Architectural requirements

Prefer extending the existing diagnostic system over creating several independent logs.

Separate responsibility for:

- Collecting diagnostic events.
- Representing structured data.
- Linking events.
- Storing temporary history.
- Creating snapshots.
- Formatting TXT.
- Serializing JSONL.
- Writing files.
- Managing settings.
- Displaying data in the Debug interface.

Avoid tight coupling between gameplay logic and a particular logging format.

Use existing events and calculation results.

Don't build overly complex infrastructure for problems the existing architecture can solve.

Don't change game mechanics or NPC behavior formulas as part of this task.

If you discover gameplay bugs during development, record them separately and let me know.

## 24. Testing

Preserve the existing server scenarios, their conditions, and pass criteria.

Add checks for the diagnostic system:

- Correct identifiers and event links.
- TaskID preserved on reassignment.
- New AttemptID on retry.
- Accurate recording of rejection reasons.
- Correct state snapshots.
- Bounded ring buffer.
- History before an error preserved.
- Correct switching between detail levels.
- Validity of each JSONL line.
- Locale-independent serialization.
- Correct handling of Russian and English names.
- Consistency between TXT and JSONL.
- Correct merging of repeated events.
- No diagnostic overhead when disabled.
- State cleared between rounds.
- Behavior on file system errors.
- Unchanged gameplay task outcomes with diagnostics enabled.
- Working client and server builds wherever the corresponding diagnostics are supported.

To check log completeness, include these real types of problems:

1. An NPC detected a contaminated player but didn't create a task.
2. An NPC tried to treat a corpse lying near a ladder but the spray missed.
3. An NPC consumed Deconsol without reducing contamination.
4. A Geiger counter detected a source in an adjacent compartment.
5. A phantom hazard persisted after the source was removed.
6. A worker lost consciousness while holding necessary gear.
7. A replacement worker couldn't obtain a reserved item.
8. An NPC got stuck on a ladder or near a hatch.
9. A vanilla task interrupted the mod's work.
10. Several NPCs tried the same unsuccessful task one after another.
11. An NPC rejected a route because of calculated exposure.
12. An NPC couldn't take off, put on, or hand over a protective suit.

In each case the log should let us identify the cause of failure or establish exactly what data is missing.

## 25. Documentation

Update the relevant documentation in English:

- docs/IMPLEMENTATION.md
- docs/DEBUG.md
- docs/TEST.md
- README.md if the user workflow changed.

Document:

- Diagnostic architecture.
- How to enable and disable diagnostics.
- Detail levels.
- Control commands.
- Log locations.
- File formats.
- JSONL structure.
- Meaning of identifiers.
- Main event categories.
- Rejection reason codes.
- How to save a state snapshot manually.
- Limitations and performance impact.
- Examples of analyzing common problems.

## 26. Acceptance criteria

The task is complete when:

- The task lifecycle can be reconstructed from the log.
- The reason for selecting each worker can be identified.
- Reasons for rejecting other candidates can be identified.
- The reason gear is unavailable can be established.
- The subjective threat calculation can be reconstructed.
- The reason for rejecting a route can be identified.
- The reason for interrupting a task can be established.
- An interaction command can be distinguished from an actual successful interaction.
- The NPC's state immediately before an error can be analyzed.
- Both human-readable and machine-readable logs exist.
- Existing gameplay behavior is unchanged.
- All required server scenarios pass.
- Debug and Release build without errors.
- Windows and Linux compatibility is preserved.
- Documentation is up to date.
- The Debug build is installed in LocalMods and verified.

## 27. Order of work

This is a fairly large task. Before implementing it, break it into logical stages and propose a rollout order.

Preferred priorities:

1. Event architecture, identifiers, TXT, and JSONL.
2. Reasons for decisions and rejections, and the task lifecycle.
3. Ring buffer and automatic error snapshots.
4. Physical interaction diagnostics.
5. Hazard memory and risk calculations.
6. Equipment, inventories, and item transfers.
7. Routes, movement, and conflicts with vanilla AI.
8. Summary statistics, optimization, and documentation.

After each stage, check the build and relevant scenarios. Don't leave the project broken between stages.

If architectural decisions or diagnostic behavior need clarification, ask questions before implementation and wait for my answers.

Don't end the current turn immediately after sending interactive questions, since they may disappear from the interface.

In the final report, list implemented capabilities, test results, measured overhead, limitations, and outstanding issues.
