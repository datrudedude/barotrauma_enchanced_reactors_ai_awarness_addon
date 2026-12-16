# Gameplay rules

This addon addresses a gap in NPC behavior. NPCs can be exposed to radiation and contamination from Enhanced Reactors without reacting to the threat.

## What counts as a hazard

An exposed active fuel rod is a hazard, including a spent rod that still emits radiation. Tongs help with handling, but nearby NPCs still react. NPCs treat rods inside a reactor or a closed shielded container as contained. When someone carries an exposed rod, the hazard moves with them, including during cleanup by an engineer.

NPCs can spot an exposed rod on the floor, in someone's hands or tongs, or in an open crate. They can also find a rod when inspecting an ordinary unshielded container. They remember the rod after closing the container and discover newly added contents on their next inspection. Counter readings and worsening radiation sickness can also reveal hidden sources. Each observation updates the same record for that source.

## Recognizing personal exposure

- NPCs notice their own radiation sickness when it rises above 30% of maximum strength and has grown by more than five percentage points within the last 20 seconds. A rise from 27% to 33% in 15 seconds qualifies. A rise from 31% to 36% falls exactly on the growth threshold. Stable or falling sickness never triggers a new warning.
- Symptoms identify every plausible source within range, even through a bulkhead or inside an unshielded container. NPCs can warn others, seek refuge or organize cleanup. Identifying a rod this way provides no eyewitness evidence against its carrier.
- NPCs can infer their own contamination after three continuous seconds within range of the same Medium or stronger source. Contamination must increase during that contact. Leaving range, shielding or a drop below Medium interrupts an unfinished contact. Time spent near a hidden source counts. Afterward, sight, symptoms, a measurement or a report can identify the cause even if the bot has left. Symptoms can reveal a source immediately, including a Low source.
- The same source has the same base threat level however it was discovered. A stronger counter reading can raise that assessment. The speed at which symptoms develop only affects discovery.
- Each NPC can speak up to three addon lines in any five seconds across local and radio chat. Extra lines are skipped. Reports still update knowledge and tasks immediately.

### Watching a player

A conscious NPC can notice radiation sickness in a visible player up to 650 units away, including an unconscious player. Each witness compares their own observations from the last 20 seconds. The same sickness thresholds apply. Symptoms reveal sources within range of the player, even if the witness is outside the radiation field.

The witness must see three continuous seconds of exposure to one Medium or stronger source and observe contamination increasing during that contact. Losing sight interrupts the timer. A dose gained out of sight cannot establish the cause. A completed contact can still explain a dose of 10 or more when the witness learns the source later. The witness reports the last observed position and dose. A fresh sighting or measurement can update the report and allow crew to start spray treatment.

## Witnesses and radiation alerts

- NPCs can hear the Enhanced Reactors counter in someone's hands or directly in their inventory, including a player's counter. A silent, switched-off, depleted, dropped, or nested counter does not raise an alert in the supported ER version. NPCs ignore pulses that start during the first 0.6 seconds of activation and wait for a fresh medium or stronger pulse. Players still hear the original ER sounds. Visual detection works immediately.
- A counter can identify sources within emission range even through a bulkhead. NPCs mark each source in its own compartment. Shielding one rod clears its alert while other sources remain known. A pulse without an identifiable source creates no warning or avoidance area.
- Outpost residents share alerts and all-clears across the station. Submarine NPCs share them over local speech or compatible equipped radios. Each witness learns independently and a report updates the recipients' last known location. NPCs can share updates during a chat cooldown and while following player orders.
- A feasible explicit player order takes precedence over addon tasks, including retreat, cleanup, preferred firefighting and arrests. The interrupted NPC frees its equipment and any held rod so another eligible NPC can take over. Native emergency work follows the game's own priorities.
- For retreat, NPCs first look for the lowest known radiation level, then choose the cheapest route within the cleanup exposure limit. If those rooms are unreachable or over budget, they try the next safer options. They stay put when no reachable room improves on their current one. Idle detours still avoid known radiation. NPCs can start rod cleanup after seeing the rod or receiving a report that identifies it. Shielding or removing a rod ends its hazard response.
- Retreat uses worn protection without fetching gear. Crossing an irradiated compartment is allowed within the limit. Leaving the starting compartment costs movement but contributes no exposure to the retreat estimate. Actual radiation still applies.
- After reaching safety, NPCs can keep wandering along safe routes. If the idle route crosses a compartment with a known source, they take a safe detour or wait away from the ladder or stairs. Orders and emergency work still take priority.
- Brief movements of a portable source across a hatch or ladder do not reverse the retreat. A sustained move changes the danger compartment. Fire, flooding, low oxygen, lethal pressure, and visible hostiles invalidate a refuge, and emergency work takes priority over withdrawal.
- NPCs who learn they are the source of contamination announce it and look for a usable decontamination shower. If a shower is unavailable, they wait where they are when idle and safe. An all-clear resumes normal idling.
- When a counter briefly loses and regains contact with a known contaminated character, NPCs keep treating that character as the source. A contaminated NPC can still retreat from a separate radiation source.
- Three seconds of confirmed silence near the source or measurement point clears that alert. A weak signal still interrupts the silence check. Silence at a moved source's old location only clears that point. An all-clear leaves other alerts in the same compartment intact. A new medium reading from a cleared source raises a fresh alert immediately.

### NPC counter use

- Outposts give a charged counter to engineers and guards with free inventory space and top up accessible cabinets to two charged counters where space permits. On submarines and outposts, engineers, medics and guards can collect a charged counter from the floor or a shared cabinet. Pickup yields to orders and emergency work.
- NPCs periodically scan for radiation. Reactor rooms, rod crates and visible hazmat clothing make scans longer and more frequent. Personal nausea, visible vomiting or a badly damaged reactor can trigger an immediate scan. These cues alone prompt a measurement. The personal exposure rules work independently of counter use.
- An NPC keeps the counter on near a visible exposed rod or a known source or last known location. It keeps measuring briefly after leaving or hearing an all-clear. NPCs can verify known locations along their normal route. A feasible explicit player order ends an automatic scan and releases the switch if the addon enabled it. A manually enabled counter keeps its setting.
- Idle NPCs show an automatic scan by holding the counter in a free hand. At the end of the scan or when work arrives, they stow it or switch it off and drop it if their inventory is full. Collecting a counter from the floor or a cabinet requires ordinary inventory space.

## Recovering equipment

NPCs look for their own gear and accessible shared supplies first. If they cannot find a usable option, they can collect equipment from an unconscious ally (including a player) or any accessible body, even an enemy's. This applies both to new work and when another worker takes over. Stun, paralysis or handcuffs alone do not make someone's gear available.

Workers can recover Deconsol, sprayers, empty tongs and shielding crates, charged counters and usable hazmat suits. Living players keep their worn suits. A friendly NPC, conscious or unconscious, can give up a worn suit only if the surroundings are safe and the owner has no outstanding radiation reports, including reports from other compartments. Workers take only the needed item from an accessible bag and keep a loaded sprayer together with its tank.

As a last resort, a friendly NPC can drop reserved equipment if their current action, assignment and orders do not require it. Unrelated work can continue. The same rule applies when an NPC wakes during collection. Cancelling the assignment cancels the drop. A player who wakes up keeps their gear. The worker must then find another supply or give up the assignment.

When work finishes or is interrupted, workers drop borrowed tools and spare supplies that no later assignment needs. They retain personal gear and counters used for regular checks. They leave shielded rods in place. Borrowed suits go back into a nearby accessible cabinet after five safe seconds, or onto the floor if storage is unavailable.

## Decontamination

- Below 10 units, the bot privately remembers the cause until the dose clears. At 10 units, a known cause can trigger a warning and treatment. An existing spray treatment continues to zero and a shower finishes at one unit or less.

- An NPC rejects or interrupts treatment if the patient holds an exposed rod, including in tongs. A known external source above Medium in the patient's compartment also blocks treatment. Radiation from the patient and other contaminated characters does not trigger this restriction. Workers reconsider treatment during normal task reviews.
- NPCs compare routes to available showers and spray equipment, including trips to fetch a separate Deconsol tank. They can cross a known irradiated compartment when the expected exposure stays within the task's limit. If a new hazard changes the remaining route, they can detour, switch supplies, or release the assignment.
- Workers count 5% of the strongest known radiation from contaminated NPCs, players and bodies in each compartment throughout the trip, including supply runs. Health and protective gear affect this remaining risk. Other hazards still count, including a rod carried by a contaminated character. Workers still receive radiation normally.
- An informed NPC can spray a contaminated teammate controlled by a player, including an unconscious teammate. Players retain control of movement and never receive automatic shower assignments. A friendly visitor from a different team is ineligible for automatic player treatment. Friendly NPCs and contaminated bodies remain eligible. Among the three highest-ranked eligible workers, the one with the lowest total remaining route cost gets the assignment. The patient's radiation, protective clothing, medication, health and role can change the choice. The worker can fetch a hazmat suit if it improves the plan.
- Before spending Deconsol, the worker checks which character or obstacle the spray would reach first. When a bystander blocks the spray, the worker can aim at another body part, change sides or defer the job. A worker can spray across an open doorway, including after stepping back into the next compartment. A closing door stops the spray. The worker waits briefly for it to reopen before looking for another position.
- When a patient collapses, wakes or dies during treatment, the worker keeps the assignment and re-aims. Everyone who still knew about the living source learns the body's location on death. The body keeps the same radiation alert while Enhanced Reactors creates its emitter.
- A bot already standing on a safe floor waits there for treatment. A climbing patient first tries to step onto a reachable landing in the same compartment, then a safe neighboring compartment. If neither has a usable landing, the bot climbs down when safe and retries the search every two seconds. Retreating bots also try to leave ladders at their refuge. The addon leaves player movement and explicit orders alone.
- Workers can climb ladders to reach a patient, but must step off before aiming or spraying. They can treat someone still on a ladder from a nearby landing with a clear view and enough room to aim. If no suitable position is reachable, the worker releases the supplies and waits five seconds before trying that patient again. Another worker can take over immediately.
- Orders, firefighting, combat, rescue, and immediate environmental danger take priority. A treatment with a viable exposure plan takes priority over autonomous radiation retreat or waiting because of contamination.
- NPCs replace empty tanks and cartridges for other substances, setting the old cartridge down beside the device. They use any remaining Deconsol and fetch a refill when it runs out. If supplies run out, unfinished treatment can resume when more Deconsol becomes available, even below the threshold for a fresh Geiger alert.
- NPCs announce the start of spraying and successful treatment. Confirmed completion clears that character's radiation alert. Spraying also clears the radiation emitted by a treated corpse.

## Outposts

- Civilians look for a safe compartment and use suitable protection when available. Merchants can leave their posts and return once the hazard is resolved.
- A resident who sees a member of the player's team holding an exposed rod uses one of several warning lines. If the hazard persists, security attempts a vanilla arrest even if there is no suit nearby. Dropping the rod after a warning does not immediately clear responsibility.
- A confirmed incident costs 5 reputation points. Each local NPC death attributable to exposure from the player's rod costs another 5 points, subject to the vanilla limit. An unattended rod with no identified culprit still prompts a response and carries no reputation penalty on its own.
- Attributing a death requires a significant dose from the rod. If a faulty reactor or another known source could account for an increase in exposure, that increase is excluded. A new source does not erase a dose already attributed to the rod. Treatment reduces the remaining attributed dose.
- Outposts can replenish standard hazmat suits, tongs, and shielded crates. This gives NPCs a chance to deal with a rod when the outpost layout lacks the equipment. Placement depends on the storage available at the outpost.
- A new outpost can stock one sprayer and one usable Deconsol tank in compatible shared cabinets. Each item is stocked only if its supply is missing. The outpost uses that stock for the rest of the round.

## Submarines

- Friendly NPCs try to leave compartments with known radiation. Avoidance has low priority so NPCs can still follow orders and handle urgent work.
- Mission passengers can report and avoid radiation, receive treatment, and take cleanup or spray assignments. Their role makes a given hazard count more heavily when the addon compares workers. Preferred firefighting retains separate crew rules.
- Cleaning up a rod on the floor has high priority and can interrupt routine work. An accessible reactor with a free slot and adequate shielding is one option for a rod with usable fuel. With Enhanced Reactors 1.0.37, crew avoid loading a standard reactor below 75% condition: even one active uranium rod could cause a leak. Spent rods already inside stay in place.
- NPCs leave a loose rod alone while any living, conscious player is in its compartment. Entering or waking up there cancels cleanup before pickup. Once an NPC has the rod, the NPC can finish delivery even if a player enters. Warnings and evacuation continue throughout.
- Idle NPCs generally avoid choosing the reactor room as a place to wander or wait. They can still pass through, enter on assignment, or remain there when a scenario requires it. This keeps the room clearer for reactor maintenance.

## Assignment queues

A worker can have several assignments and work on one at a time. For each job the addon compares up to three informed candidates, including busy workers. It counts the remaining trip, any jobs that must come first and the new trip. It also accounts for the protection the worker expects to wear and the sources they expect to remove. A longer queue must fit both a travel cost limit and an exposure limit.

A higher priority job can interrupt lower priority work. If interrupted while carrying a rod, the worker puts it down where another worker can recover it. The planner reconsiders the displaced jobs, including the original worker among the candidates. Jobs of equal priority keep their order.

Retreat and counter collection stay with the original NPC at the end of the queue. They do not consume the shared limits. The worker checks whether each response is still needed and feasible before acting. A temporary interruption preserves the request.

Once a response is ready, the NPC can break off wandering, item cleanup, autonomous repairs and other routine work. A ready follow-up starts before the next AI action, without a detour into ordinary work. Orders, emergency reactions and scripted duties retain their existing rules. When the response ends, routine work can resume. An NPC can still wait for a safe route or for a required cancellation step.

Workers reserve equipment when assigned and check the available options again at the start of each job. They keep borrowed gear needed by a later assignment. Returning unused gear is part of finishing or interrupting work.

## Cleanup and firefighting

Each exposed rod has its own cleanup assignment. One worker can collect several rods in succession, or different workers can collect them in parallel. The NPC compares going directly with fetching a suit, tongs or both. A usable suit needs oxygen. Tongs reduce the carrier's assessed risk from the rod in their grip. Other nearby sources continue to affect the carrier.

Workers add estimated exposure to movement cost. Cleanup counts half the raw travel exposure and allows up to 22.5 weighted units per job. Gear within reach along the route adds no separate pickup fee. A detour must save enough exposure to offset the extra travel. If the crate is already beside the rod, there may be no carrying distance for tongs to protect. If optional gear becomes unavailable, the worker can continue without it when the remaining route is safe enough.

Workers allow 50% extra travel time for each trip during cleanup or decontamination, with at least five seconds for a trip. Going to a distant cabinet leaves the next trip its own time. Five seconds without movement progress can still end an approach. Longer cleanup plans can exceed the usual 40 seconds on a submarine or 75 seconds at an outpost. Treatment can continue while it makes progress.

If the tongs reject a rod or lose it in transit, the NPC tries picking the rod up directly. Another NPC can take over if pickup or movement fails.

The assigned worker announces the start and confirmed completion of cleanup. Confirmation clears that rod's alert for the NPCs who knew about it. Other sources and readings without a known source retain their independent alerts.

NPCs remove protection the addon equipped after the hazard is resolved and they have been safe for five seconds. They return it to an accessible cabinet in the current compartment or set it down for someone else to use. Clothing they equipped on their own stays under vanilla control.

NPCs compare available destinations, including a shielded crate, a deconstructor, an eligible reactor aboard a submarine, and a suitable airlock at an outpost. They choose the lowest-cost plan within their exposure limit. An outpost responder releases the rod from inside the airlock and may collect a reinforced suit when it improves the plan. If no disposal route fits the limit, the rod stays in the game and NPCs continue treating it as a hazard.

Crate disposal succeeds after the lid closes and the crate shields the rod. Deconstructor disposal succeeds when the machine processes the rod. If the deconstructor stops while the rod is inside, the alert stays active. Reactor storage succeeds after transfer into a reactor that can contain the rod's radiation. Airlock disposal succeeds once the rod is outside, and the worker closes any hatch they opened. If a chosen destination becomes unusable, a responder can try another one when available.

When a compartment with a rod catches fire, firefighting takes precedence over cleanup. The addon requires both a visible or reported fire and a known radiation hazard from a rod in that compartment. A fire report alone leaves the vanilla response in charge. Engineers have preference when forming the candidate pool. Up to two protected responders can take the same fire. One can start alone and continue if the other leaves. Cleanup can wait in the queue until the fire is out. Dead, incapacitated, arrested, or immobilized NPCs give up cleanup and firefighting assignments so another eligible NPC can take over. Unprotected NPCs hold back from automatically joining while the assigned firefighter is putting on a suit or a protected NPC is actively fighting the fire. Vanilla firefighting resumes when no protected responder can take over. Explicit firefighting orders remain in effect.

## Deferred ideas

- Give different roles their own responses to radiation levels. NPCs currently use the same avoidance rules for Geiger alerts.
- Let NPCs treat radiation sickness with medication.
