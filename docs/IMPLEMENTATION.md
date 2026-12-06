# Implementation

## Build and runtime

- The [mod manifest](../mod/filelist.xml) sets the addon and game versions and declares Enhanced Reactors as a required dependency (Workshop ID `3045796581`). The current target is Barotrauma `1.15.34.1`. When updating the target, check the [assembly metadata](../src/Directory.Build.targets) and [scenario project](../tests/OutpostScenarios/OutpostScenarios.csproj) as well.
- The [client](../src/Client/EnhancedReactorAI.Client.csproj) and [server](../src/Server/EnhancedReactorAI.Server.csproj) projects compile the same `src/Shared` sources for `net8.0` against their respective Barotrauma assemblies. Windows is currently the only supported platform. [PluginInfo.xml](../mod/PluginInfo.xml) declares both Windows DLLs and enables multiplayer package synchronization. AI decisions run on the dedicated server or in the single-player client. In a multiplayer client, `Plugin.Init` skips updates when `GameMain.Client` is present. Barotrauma handles mod compatibility checks on connection.
- [Plugin.cs](../src/Shared/Plugin.cs) implements `IBarotraumaPlugin` and registers native update and round-end hooks. The addon does not require LuaCs. The response systems update roughly every 0.25 seconds of game time. They clear temporary objectives and state when the round ends or the plugin unloads. The addon uses the existing campaign save format and the game's reputation system.
- Set local absolute paths in the ignored `Directory.Build.local.props` using the [template](../Directory.Build.local.props.example). [MSBuild](../Directory.Build.props) and the [scripts](../scripts/Get-ModPath.ps1) read this file. [Build-Mod.ps1](../scripts/Build-Mod.ps1) packages `mod/` and both DLLs.

## Hazard detection

Both subsystems use `OutpostResponse.IsExposedRod`. A rod must have the `fuelroditem` and `activefuelrod` tags. The check excludes rods inside reactors and rods whose immediate container shields them through tags or an active status effect. Enhanced Reactors determines rod state and applies radiation effects. The addon reads this state to assign objectives.

For a rod carried by a character, the hazard uses that character's `CurrentHull`. Otherwise, it uses the root container or the rod itself. An ownerless rod is a normal case. Hazard locations are recomputed as sources move.

### Geiger alerts

[GeigerReadings](../src/Shared/GeigerReadings.cs) matches ER's active server-side duration effects by prefab reference every 0.25 seconds. It reads the effects that start a Geiger sound and the tag effect on characters directly carrying a switched-on counter. Tracking effect instances distinguishes the start of a pulse from a sound still playing. The response does not poll the client audio system.

[IndirectRadiationResponse](../src/Shared/IndirectRadiationResponse.cs) resolves medium or louder readings against a short-lived snapshot of plausible ER sources. The [source catalogue](../src/Shared/RadiationSources.cs) supplies identity and approximate range. The ER sound, rather than the catalogue, establishes whether there was a reading. Unresolved readings use a compartment-relative point. Position and severity are copied into each receiver's knowledge when a report arrives. Visibility can update a particular NPC's known position without updating other NPCs. Silence requires one continuously active counter near the verified position. A new reading after a full all-clear starts a new alert for that source.

Geiger avoidance uses a separate movement objective offered while the NPC is idle. Refuge searches are throttled and the subsystem stops its own objective when active work takes over. Geiger reports do not use the vanilla breach order and therefore do not assign repair or safety objectives to recipients.

## NPC behavior entry points

| Area | Entry point and constraints |
| --- | --- |
| Outpost | [OutpostResponse.Update](../src/Shared/OutpostResponse.cs) handles the starting outpost of the loaded level. It tracks incidents and suspects, coordinates retreat, suspends and restores merchant orders, assigns cleanup, and delegates arrests to vanilla `AIObjectiveCombat` in `Arrest` mode. |
| Submarine | [SubmarineRodResponse.Update](../src/Shared/SubmarineRodResponse.cs) handles the main submarine and connected submarines. Leaving the affected compartment is a low-priority objective, while floor cleanup is a high-priority objective. `TemporaryAvoidStayingTime` discourages idle NPCs from lingering in reactor rooms. Rooms with an assigned `StayInHull` objective are exempt so scripted orders continue to work. |
| Firefighting | [FirefighterPreference.Update](../src/Shared/FirefighterPreference.cs) handles burning compartments with an exposed active rod. It selects a preferred firefighter for each compartment, reserves a usable suit during preparation, and uses the vanilla firefighting objective. It temporarily defers that fire as an automatic target for unprotected NPCs. The target returns to the vanilla list when protection is lost. Explicit firefighting orders stay active. |
| Equipment | [OutpostEquipment](../src/Shared/OutpostEquipment.cs) checks item access, locks, condition, and oxygen. The supported gear is `hazmatsuit1`, `hazmatsuit2`, `fuelrodtongs`, and `fuelrodcrate`. `Stock` runs once per loaded outpost after a short delay for vanilla spawning. It checks existing supplies, prefabs, and suitable storage. The delay and slot reservations prevent duplicate stock and conflicts between queued spawns. |
| Cleanup | Both areas use [EngineerCleanup.TryCreate and Continue](../src/Shared/EngineerCleanup.cs). Each assignment reserves its destination and the available suit and tongs. The NPC chooses a destination, gets equipment, and picks up the rod in that order. Gear searches have a time limit. If the job is cancelled or the transfer fails, `Release` leaves the rod available for another attempt. |
| Ocean disposal | [OutpostOceanDisposal](../src/Shared/OutpostOceanDisposal.cs) runs only at outposts after attempts to assign disposal in a crate or deconstructor. It verifies an airlock route and door access, closes the inner doors, releases the rod outside the outer hatch, and closes the hatch if it opened it. An inaccessible airlock prevents the assignment. |

`OutpostEquipment.FindSuits` normally prefers the standard hazmat suit. `EngineerCleanup.TryCreate` gives the reinforced suit priority for ocean disposal. Suit selection uses the same rules for flooded compartments and submerged suits. Gear access depends on item availability and vanilla NPC movement.

## Attribution and reputation

`OutpostResponse.TrackCarrier` records the carrier and time when a resident spots the hazard in their hands. A change of carrier requires a new sighting. The association lasts up to 12 seconds after the last sighting, including after the rod is dropped. Incident confirmation depends on time and proximity. A nearby unstable fulgurium rod can trigger a faster response. `Incident.Charged` ensures each carrier gets the base penalty once per incident.

The observer picks a localized warning line at random when the incident first needs a warning. Every line uses the same speech identifier so Barotrauma suppresses closely repeated warnings across variants.

[RadiationCasualties](../src/Shared/RadiationCasualties.cs) measures increases in radiation sickness and contamination between consecutive observations with the same attributed cause. [RadiationInterference](../src/Shared/RadiationInterference.cs) excludes new dose increases when another known source could overlap within its conservative range. Enhanced Reactors determines the actual dose. A later source does not erase an attributed dose, and treatment reduces the saved contribution. The threshold is 10 units of either effect. The code checks the cause of death before applying the additional penalty.

A confirmed incident and each attributable death cost 5 points each. `ApplyPenalty` respects the vanilla reputation loss limit for harm to NPCs and skips reputation penalties at the player's outpost.
