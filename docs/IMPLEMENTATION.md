# Implementation

## Build and runtime

- The [mod manifest](../mod/filelist.xml) sets the addon and game versions and declares Enhanced Reactors as a required dependency (Workshop ID `3045796581`). The current target is Barotrauma `1.15.34.1`. When updating the target, check the [assembly metadata](../src/Directory.Build.targets) and [scenario project](../tests/OutpostScenarios/OutpostScenarios.csproj) as well.
- The [client](../src/Client/EnhancedReactorAI.Client.csproj) and [server](../src/Server/EnhancedReactorAI.Server.csproj) projects compile the same `src/Shared` sources for `net8.0` against their respective Barotrauma assemblies. Windows is currently the only supported platform. [PluginInfo.xml](../mod/PluginInfo.xml) declares both Windows DLLs and enables multiplayer package synchronization. AI decisions run on the dedicated server or in the single-player client. In a multiplayer client, `Plugin.Init` skips updates when `GameMain.Client` is present. Barotrauma handles mod compatibility checks on connection.
- [Plugin.cs](../src/Shared/Plugin.cs) implements `IBarotraumaPlugin` and registers native update and round-end hooks. The addon does not require LuaCs. The response systems update roughly every 0.25 seconds of game time. They clear temporary objectives and state when the round ends or the plugin unloads. The addon uses the existing campaign save format and the game's reputation system.
- Set local absolute paths in the ignored `Directory.Build.local.props` using the [template](../Directory.Build.local.props.example). [MSBuild](../Directory.Build.props) and the [scripts](../scripts/Get-ModPath.ps1) read this file. [Build-Mod.ps1](../scripts/Build-Mod.ps1) packages `mod/` and both DLLs.
- The Debug client registers `erai_test` through `IDebugConsole`. It opens an isolated single-player round and uses native entities and Enhanced Reactors effects. Scene cleanup reuses the plugin reset while retaining the current outpost's stock state. The [test guide](TEST.md) covers the commands.
- Manual reset cancels AI objectives while participants still exist. The Debug client reports reset failures with the failing step and logs the first full stack of each distinct addon update failure per round.

## Hazard detection

[RadiationThreats](../src/Shared/RadiationThreats.cs) defines the common threat snapshot. It carries the kind, source identity, compartment-relative position, range, and severity. Item and character sources use their entity as identity. A reading with no identified emitter uses a compartment and a cell within it.

An explicit threat enters through the shared exposed-rod sample. The outpost, submarine, and Geiger source catalogue reuse that sample within the same simulation update. A rod must have the `fuelroditem` and `activefuelrod` tags. The check excludes rods inside reactors and rods whose immediate container shields them through tags or an active status effect. Enhanced Reactors determines rod state and applies radiation effects.

For a rod carried by a character, the hazard uses that character's `CurrentHull`. Otherwise, it uses the root container or the rod itself. An ownerless rod is a normal case. Leaving a compartment or changing carriers updates the sampled source. Removal and shielding resolve its exposed state.

### Geiger alerts

[GeigerReadings](../src/Shared/GeigerReadings.cs) matches ER's active server-side duration effects by prefab reference every 0.25 seconds. It reads the effects that start a Geiger sound and the tag effect on characters directly carrying a switched-on counter. Tracking effect instances distinguishes the start of a pulse from a sound still playing. The response does not poll the client audio system.

[IndirectRadiationResponse](../src/Shared/IndirectRadiationResponse.cs) resolves medium or louder readings against a short-lived snapshot of plausible ER sources. The [source catalogue](../src/Shared/RadiationSources.cs) supplies identity and approximate range. The ER sound, rather than the catalogue, establishes whether there was a reading. Unresolved readings use a compartment-relative point. Position and severity are copied into each receiver's knowledge when a report arrives. Visibility can update a particular NPC's known position without updating other NPCs. Silence requires one continuously active counter near the verified position. A new reading after a full all-clear starts a new alert for that source.

Geiger reports use the game's chat rules. The speech reaction selects local speech or radio, and the knowledge reaction applies the same delivery rules to NPC memory. Direct witnesses learn independently of speech. Local observation updates the last known position for that NPC. Keep the source catalogue and reporting rules independent when adding new ways to detect a threat.

Each counter remembers its last unambiguous contaminated emitter. If a fresh pulse lands just past the character's emission range, the sampler can keep the character's identity when the emitter is still nearby or the carrier was in range within the pulse window. When a unique character is confirmed shortly after an unknown reading from the same counter in the same area, that provisional site is replaced in listeners' knowledge. A second identifiable source keeps its own record.

## Threat events and reactions

[ThreatEvents](../src/Shared/ThreatEvents.cs) dispatches events synchronously within the authoritative plugin update. An event can have zero or more reactions. `ThreatDetected`, `ThreatMoved`, and `ThreatResolved` carry the source snapshot. `ThreatReported` carries a report to the speech and knowledge reactions. The explicit rod sample emits observations. The Geiger response uses its existing report cooldown and silence verification for reports and all-clears. An all-clear at an old location is identified separately from clearing the source.

`ThreatWitnessed` triggers the outpost warning when a player is first witnessed carrying the rod. Evidence gathered after the warning can produce `ViolationConfirmed`. A qualifying death can produce `ThreatDeathAttributed` even after the rod was contained or removed. Reputation and guard enforcement subscribe independently. The incident owns duplicate protection, while NPC knowledge belongs to the detection and reporting system.

Movement, firefighting, and cleanup remain ongoing tasks that reevaluate current conditions. [ThreatAvoidance](../src/Shared/ThreatAvoidance.cs) tracks one avoidance objective per NPC. It shares refuge selection across rod and Geiger responses and excludes compartments with another exposed rod or a Geiger hazard known to that NPC. Outpost retreat keeps its short refuge hold and priority. Submarine rod avoidance yields to firefighting, and Geiger avoidance stays below work orders. Geiger refuge retries are throttled.

Refuge selection checks the native waypoint graph, environmental safety, the NPC's unsafe compartments, and visible hostile characters. A portable source's observed position remains available immediately to reports and memory. Movement uses the last compartment seen for at least one second and excludes both compartments when selecting a new refuge during a crossing. Existing routes continue as long as their destination remains safe. [MovementProgress](../src/Shared/MovementProgress.cs) tracks forward progress through waypoints and improvement in distance while the objective is running, so passing the same segment repeatedly does not extend the timeout.

The Geiger response checks the remaining vanilla idle waypoints after a retreat. A path that crosses a personally known hazardous compartment is cleared, even if the destination is safe. A replacement uses the native pathfinder with a node filter and an endpoint off ladders and stairs. If there is no safe route, the NPC waits and checks again after two seconds. The filter reads the NPC's own knowledge and applies only to autonomous idle movement and the associated retreat.

[ProtectionGear](../src/Shared/ProtectionGear.cs) records the suit, source rods, and origin cabinet when the addon equips a suit. It returns the borrowed suit after a five-second safe interval without active hazards or response work. Return uses a cabinet the NPC can already reach in its compartment, with a local drop as fallback.

## NPC behavior entry points

| Area | Entry point and constraints |
| --- | --- |
| Outpost | [OutpostResponse.Update](../src/Shared/OutpostResponse.cs) handles the starting outpost of the loaded level. It tracks incidents and suspects, coordinates retreat, suspends and restores merchant orders, assigns cleanup, and delegates arrests to vanilla `AIObjectiveCombat` in `Arrest` mode. |
| Submarine | [SubmarineRodResponse.Update](../src/Shared/SubmarineRodResponse.cs) handles the main submarine and connected submarines. Leaving the affected compartment is a low-priority objective, while floor cleanup is a high-priority objective. `TemporaryAvoidStayingTime` discourages idle NPCs from lingering in reactor rooms. Rooms with an assigned `StayInHull` objective are exempt so scripted orders continue to work. |
| Firefighting | [FirefighterPreference.Update](../src/Shared/FirefighterPreference.cs) shares the same responder selection and suit reservations across outpost and submarine scopes. A preferred firefighter uses the vanilla firefighting objective in a burning compartment with an exposed active rod. Automatic targets are deferred for unprotected NPCs and restored when protection is lost. Explicit firefighting orders stay active. |
| Equipment | [OutpostEquipment](../src/Shared/OutpostEquipment.cs) checks item access, locks, condition, and oxygen. The supported gear is `hazmatsuit1`, `hazmatsuit2`, `fuelrodtongs`, and `fuelrodcrate`. `Stock` runs once per loaded outpost after a short delay for vanilla spawning. It checks existing supplies, prefabs, and suitable storage. The delay and slot reservations prevent duplicate stock and conflicts between queued spawns. |
| Cleanup | [CleanupAssignments](../src/Shared/CleanupAssignments.cs) owns jobs and reservations for both areas. The callers supply eligible responders in priority order and the allowed disposal routes. [EngineerCleanup](../src/Shared/EngineerCleanup.cs) reserves the destination, suit, and tongs for a job. The NPC chooses a destination, gets equipment, and picks up the rod in that order. Gear searches have a time limit. Cancelling a job releases its equipment and destination for another attempt. |
| Ocean disposal | [OutpostOceanDisposal](../src/Shared/OutpostOceanDisposal.cs) runs only at outposts after attempts to assign disposal in a crate or deconstructor. It verifies an airlock route and door access, closes the inner doors, releases the rod outside the outer hatch, and closes the hatch if it opened it. An inaccessible airlock prevents the assignment. |

`OutpostEquipment.FindSuits` normally prefers the standard hazmat suit. `EngineerCleanup.TryCreate` gives the reinforced suit priority for ocean disposal. Suit selection uses the same rules for flooded compartments and submerged suits. Gear access depends on item availability and vanilla NPC movement.

## Attribution and reputation

`OutpostResponse.TrackCarrier` records the carrier and time when a resident spots the hazard in their hands. A change of carrier requires a new sighting. The association lasts up to 12 seconds after the last sighting, including after the rod is dropped. Incident confirmation depends on time and proximity. A nearby unstable fulgurium rod can trigger a faster response. `ThreatIncident` confirms each carrier once and attributes each victim once per incident.

The observer picks a localized warning line at random when the incident first needs a warning. Every line uses the same speech identifier so Barotrauma suppresses closely repeated warnings across variants.

[RadiationCasualties](../src/Shared/RadiationCasualties.cs) measures increases in radiation sickness and contamination between consecutive observations with the same attributed cause. [RadiationInterference](../src/Shared/RadiationInterference.cs) excludes new dose increases when another known source could overlap within its conservative range. Enhanced Reactors determines the actual dose. A later source does not erase an attributed dose, and treatment reduces the saved contribution. The threshold is 10 units of either effect. The code checks the cause of death before applying the additional penalty.

A confirmed incident and each attributable death cost 5 points each. `ThreatReputation` respects the vanilla reputation loss limit for harm to NPCs and skips reputation penalties at the player's outpost.
