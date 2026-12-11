# Gameplay rules

This addon addresses a gap in NPC behavior. NPCs can be exposed to radiation and contamination from Enhanced Reactors without reacting to the threat.

## What counts as a hazard

An exposed active fuel rod is a hazard, including a spent rod that still emits radiation. Tongs help with handling, but nearby NPCs still react. NPCs treat rods inside a reactor or a closed shielded container as contained. When someone carries an exposed rod, the hazard moves with them, including during cleanup by an engineer.

NPCs can spot an exposed rod on the floor, in someone's hands or tongs, or in an open crate. They can also find a rod when inspecting an ordinary unshielded container. They remember the rod after closing the container and discover newly added contents on their next inspection. A source they cannot inspect or see requires a counter reading. Both kinds of observation update the same NPC memory and use the same reporting rules. A reading that identifies an already known rod updates that rod's record.

## Witnesses and radiation alerts

- NPCs can hear the Enhanced Reactors counter in someone's hands or directly in their inventory, including a player's counter. A silent, switched-off, depleted, dropped, or nested counter does not raise an alert in the supported ER version. New alerts start at the medium reading. Nearby NPCs identify the item, character, or area producing the reading. An unidentified reading marks the measurement point.
- Outpost residents share alerts and all-clears across the station. Submarine NPCs share them over local speech or compatible equipped radios. Each witness learns independently and a report updates the recipients' last known location. NPCs can share updates during a chat cooldown and while following player orders.
- A feasible explicit player order takes precedence over addon tasks, including retreat, cleanup, preferred firefighting and arrests. The interrupted NPC frees its equipment and any held rod so another eligible NPC can take over. Native emergency work follows the game's own priorities.
- Retreats and idle detours avoid compartments with radiation known to the NPC. NPCs can start rod cleanup after seeing the rod or receiving a report that identifies it. Shielding or removing a rod ends its hazard response.
- After reaching safety, NPCs can keep wandering along safe routes. If the idle route crosses a compartment with a known source, they take a safe detour or wait away from the ladder or stairs. Orders and emergency work still take priority.
- Brief movements of a portable source across a hatch or ladder do not reverse the retreat. A sustained move changes the danger compartment. Fire, flooding, low oxygen, lethal pressure, and visible hostiles invalidate a refuge, and emergency work takes priority over withdrawal.
- NPCs who learn they are the source of contamination announce it and look for a usable decontamination shower. If a shower is unavailable, they wait where they are when idle and safe. An all-clear resumes normal idling.
- When a counter briefly loses and regains contact with a known contaminated character, NPCs keep treating that character as the source. A contaminated NPC can still retreat from a separate radiation source.
- Three seconds of confirmed silence near the source or measurement point clears that alert. A weak signal still interrupts the silence check. Silence at a moved source's old location only clears that point. An all-clear leaves other alerts in the same compartment intact. A new medium reading from a cleared source raises a fresh alert immediately.

### NPC counter use

- Outposts give a charged counter to engineers and guards with free inventory space and top up accessible cabinets to two charged counters where space permits. On submarines and outposts, engineers, medics and guards can collect a charged counter from the floor or a shared cabinet. Pickup yields to orders and emergency work.
- NPCs periodically scan for radiation. Reactor rooms, rod crates and visible hazmat clothing make scans longer and more frequent. Personal nausea, visible vomiting or a badly damaged reactor can trigger an immediate scan. These cues prompt a measurement. Reports still require an Enhanced Reactors reading.
- An NPC keeps the counter on near a visible exposed rod or a known source or last known location. It keeps measuring briefly after leaving or hearing an all-clear. NPCs can verify known locations along their normal route. A feasible explicit player order ends an automatic scan and releases the switch if the addon enabled it. A manually enabled counter keeps its setting.
- Idle NPCs show an automatic scan by holding the counter in a free hand. At the end of the scan or when work arrives, they stow it or switch it off and drop it if their inventory is full. Collecting a counter from the floor or a cabinet requires ordinary inventory space.

## Decontamination

- NPCs compare safe routes to available showers, including both legs of a trip to pick up a separate Deconsol tank. They check the remaining route for newly known radiation and environmental hazards while travelling. If the route becomes unsafe, they try a safe detour or release the assignment so they can select another plan. Their own contamination is excluded from the route check.
- NPCs can use a sprayer on a known contaminated NPC or corpse. Engineers are preferred when available. A hostile target or a patient already going to a shower is excluded. The worker tries to equip a hazmat suit first and can proceed if one is unavailable.
- Orders, firefighting, combat, rescue, and escape from a separate hazard take priority. Decontaminating another NPC takes priority over waiting because of one's own contamination.
- NPCs replace empty tanks and cartridges for other substances, setting the old cartridge down beside the device. They use any remaining Deconsol and fetch a refill when it runs out. If supplies run out, unfinished treatment can resume when more Deconsol becomes available, even below the threshold for a fresh Geiger alert.
- NPCs announce the start of spraying and successful treatment. Confirmed completion clears that character's radiation alert. Spraying also clears the radiation emitted by a treated corpse. Workers try to put borrowed gear away after treatment.

## Outposts

- Civilians look for a safe compartment and use suitable protection when available. Merchants can leave their posts and return once the hazard is resolved.
- A resident who sees a member of the player's team holding an exposed rod uses one of several warning lines. If the hazard persists, security attempts a vanilla arrest even if there is no suit nearby. Dropping the rod after a warning does not immediately clear responsibility.
- A confirmed incident costs 5 reputation points. Each local NPC death attributable to exposure from the player's rod costs another 5 points, subject to the vanilla limit. An unattended rod with no identified culprit still prompts a response and carries no reputation penalty on its own.
- Attributing a death requires a significant dose from the rod. If a faulty reactor or another known source could account for an increase in exposure, that increase is excluded. A new source does not erase a dose already attributed to the rod. Treatment reduces the remaining attributed dose.
- Outposts can replenish standard hazmat suits, tongs, and shielded crates. This gives NPCs a chance to deal with a rod when the outpost layout lacks the equipment. Placement depends on the storage available at the outpost.
- A new outpost can stock one sprayer and one usable Deconsol tank in compatible shared cabinets. Each item is stocked only if its supply is missing. The outpost uses that stock for the rest of the round.

## Submarines

- Friendly NPCs try to leave compartments with known radiation. Avoidance has low priority so NPCs can still follow orders and handle urgent work.
- Mission passengers can report radiation, leave their assigned compartment to avoid it, use a shower reached safely, and receive spray treatment from the crew. The addon assigns rod cleanup, spraying other NPCs, and preferred firefighting to crew responders.
- Cleaning up a rod on the floor has high priority and can interrupt routine work. Crew first try to load a rod with usable fuel into an accessible reactor that has a free slot and would contain its radiation. Spent rods already inside stay in place. A spent rod from the floor goes to a shielded crate or deconstructor, as does a fueled rod when no suitable reactor is available.
- Idle NPCs generally avoid choosing the reactor room as a place to wander or wait. They can still pass through, enter on assignment, or remain there when a scenario requires it. This keeps the room clearer for reactor maintenance.

## Cleanup and firefighting

Engineers and mechanics are preferred for cleanup at both locations. Another NPC can take over if they are busy or unavailable. The assigned NPC tries to get suitable protection and tongs before picking up the rod. Cleanup can proceed without protective gear. A usable suit needs oxygen, and availability depends on the item's condition and whether the NPC can reach it.

If the tongs reject a rod or lose it in transit, the NPC tries picking the rod up directly. Another NPC can take over if pickup or movement fails.

The assigned worker announces the start and confirmed completion of cleanup. Confirmation clears that rod's alert for the NPCs who knew about it. Other sources and readings without a known source retain their independent alerts.

NPCs remove protection the addon equipped after the hazard is resolved and they have been safe for five seconds. They return it to an accessible cabinet in the current compartment or set it down for someone else to use. Clothing they equipped on their own stays under vanilla control.

When a rod cannot go into a reactor, NPCs look for a shielded crate with room, then an available deconstructor. At an outpost, the last resort is to release the rod through the outer hatch of a suitable airlock. The NPC chooses the disposal method before picking up the rod. For airlock disposal, they try to get a reinforced hazmat suit and can switch from a standard suit before carrying the rod. They can still release it from inside the airlock without a suit. If no disposal method is available, the rod stays in the game and NPCs continue treating it as a hazard.

Crate disposal succeeds after the lid closes and the crate shields the rod. Deconstructor disposal succeeds when the machine processes the rod. If the deconstructor stops while the rod is inside, the alert stays active. Reactor storage succeeds after transfer into a reactor that can contain the rod's radiation. Airlock disposal succeeds once the rod is outside, and the worker closes any hatch they opened. If a chosen destination becomes unusable, a responder can try another one when available.

When a compartment with a rod catches fire, firefighting takes precedence over cleanup. An engineer who already has protection or can get a suit gets first priority. That lets the engineer keep the protection for cleanup after the fire. Dead, incapacitated, arrested, or immobilized NPCs give up cleanup and firefighting assignments so another eligible NPC can take over. Unprotected NPCs hold back from automatically joining while the assigned firefighter is putting on a suit or a protected NPC is actively fighting the fire. Vanilla firefighting resumes when no protected responder can take over. Explicit firefighting orders remain in effect.

## Deferred ideas

- Give different roles their own responses to radiation levels. NPCs currently use the same avoidance rules for Geiger alerts.
- Let NPCs find and switch on counters and treat radiation sickness with medication.
