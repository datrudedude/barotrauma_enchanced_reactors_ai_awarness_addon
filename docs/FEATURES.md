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

- Use **Report radiation** (the yellow trefoil in the lower-left report bar) to tell all crew bots in the same response area about every active source in the reported compartment, including Low sources. No counter or radio is required. Reporting again updates their knowledge even while the marker is visible. Each player report also alerts the native firefighting AI to the same compartment. Only an actual fire can become a firefighting target. There is no second marker. A bot that knows about an exposed rod also learns about fires that start or return in its last known compartment while the rod is still exposed there. This includes fires unrelated to the rod. This does not order anyone to enter the room or reveal sources in adjacent rooms.
- NPCs can hear the Enhanced Reactors counter in someone's hands or directly in their inventory, including a player's counter. A silent, switched-off, depleted, dropped, or nested counter does not raise an alert in the supported ER version. NPCs ignore pulses that start during the first 0.6 seconds of activation and wait for a fresh Low or stronger pulse. Players still hear the original ER sounds. Visual detection works immediately.
- A counter can identify sources within emission range even through a bulkhead. NPCs mark each source in its own compartment. Shielding one rod clears its alert while other sources remain known. A pulse without an identifiable source creates no warning or avoidance area.
- Outpost residents share alerts and all-clears across the station. Submarine NPCs share them over local speech or compatible equipped radios. Each witness learns independently and a report updates the recipients' last known location. NPCs can share updates during a chat cooldown and while following player orders.
- A player order competes with the other work. An urgent cleanup, a fire response or a sufficiently strong radiation threat can interrupt it. The order stays on the list until the player or the game changes it.
- NPCs judge the nearest navigation point, not the whole compartment. A rod by an open doorway can threaten both sides. Closed doors and solid walls greatly reduce its effects. A damaged, leaking wall offers less protection. Nearby contaminated characters and minerals use range alone.
- Known sources add together. Spent fuel is less threatening than fresh active uranium. The intensity of an identified source is independent of how loud another source made the same counter pulse.
- A retreating bot heads for the nearest suitable ground point that is safe or reduces exposure by at least a quarter. This can be in the same room. After arrival the bot can move again. If no point improves conditions enough, it stays put and checks again. Only the selected destination gets a native route. A failed attempt rules out that point temporarily, not the entire room.
- A bot leaves danger with its current gear rather than delaying escape to collect a suit. Only sources it has learned about affect these decisions. An unseen rod can still cause real damage and symptoms.
- After reaching safety, NPCs can keep wandering along safe routes. If a point on the idle route is hazardous, they take a safe detour or wait away from the ladder or stairs. Orders and emergency work normally outrank this idle detour.
- Rods, leaks and contaminated people share one retreat. A change in the dominant source alone does not interrupt it. A source moving within a room or a door opening can make a destination unsafe. Crossing a room boundary by itself does not end a retreat. Fire, flooding, low oxygen, lethal pressure, and visible hostiles invalidate a refuge, and higher-priority emergency work can interrupt withdrawal.
- NPCs who learn they are the source of contamination announce it and look for a usable decontamination shower. If a shower is unavailable, they wait where they are when idle and safe. An all-clear resumes normal idling.
- When a counter briefly loses and regains contact with a known contaminated character, NPCs keep treating that character as the source. A contaminated NPC can still retreat from a separate radiation source.
- Three seconds of confirmed silence near the source or measurement point clears that alert. A weak signal still interrupts the silence check. Silence at a moved source's old location only clears that point. An all-clear leaves other alerts in the same compartment intact. A new Low or stronger reading from a cleared source raises a fresh alert immediately.

### NPC counter use

- Outposts give a charged counter to engineers and guards with free inventory space. These personal counters are separate from the three shared counters in cabinets. On submarines and outposts, engineers, medics and guards can collect a charged counter from the floor or a shared cabinet. Pickup yields to orders and emergency work.
- NPCs periodically scan for radiation. Reactor rooms, rod crates and visible hazmat clothing make scans longer and more frequent. Personal nausea or visible vomiting can trigger an immediate scan. These cues alone prompt a measurement. The personal exposure rules work independently of counter use.
- An NPC keeps the counter on near a visible exposed rod or a known source or last known location. It keeps measuring briefly after leaving or hearing an all-clear. NPCs can verify known locations along their normal route. A feasible explicit player order ends an automatic scan and releases the switch if the addon enabled it. A manually enabled counter keeps its setting.
- Idle NPCs show an automatic scan by holding the counter in a free hand. At the end of the scan or when work arrives, they stow it or switch it off and drop it if their inventory is full. Collecting a counter from the floor or a cabinet requires ordinary inventory space.

## Equipment access

NPCs plan with their own equipment, loose items and accessible storage. They do not search other characters' inventories, including unconscious allies and bodies, or ask another NPC to drop supplies. Confiscating an exposed rod from a restrained or incapacitated carrier at an outpost is a separate safety action.

An available item is not a promise that a bot can reach it. The active job claims the resources it uses. Waiting jobs do not lock away future supplies. A bot fetching protection reserves a specific suit and releases it on success, failure or interruption. Borrowed suits go back into a nearby accessible cabinet after five safe seconds, or onto the floor if storage is unavailable.

## Decontamination

- Below 10 units, the bot privately remembers the cause until the dose clears. At 10 units, a known cause can trigger a warning and treatment. An existing spray treatment continues to zero and a shower finishes at one unit or less.

- Treatment follows the same radiation rules as other work. A rod in the patient's hands or a High source in the room does not automatically veto it. The worker must know about the source for it to affect the decision. The patient gives no special protection discount. A bot does not flee its own contamination.
- From assignment until the job ends, a patient does not flee the assigned worker's contamination. This lets the worker get close enough to spray. It does not prevent exposure or hide other hazards, including a rod the worker carries.
- An informed NPC can spray a contaminated teammate controlled by a player, including an unconscious teammate. Players keep control of their movement and never receive automatic shower assignments. A friendly visitor from a different team is ineligible for automatic player treatment. Friendly NPCs and contaminated bodies remain eligible. A worker can collect a separate Deconsol tank and refill an available device.
- Before spending Deconsol, the worker checks which character or obstacle the spray would reach first. When a bystander blocks the spray, the worker can aim at another body part, change sides or defer the job. A worker can spray across an open doorway, including after stepping back into the next compartment. A closing door stops the spray. The worker waits briefly for it to reopen before looking for another position.
- When a patient collapses, wakes or dies during treatment, the worker keeps the assignment and re-aims. Everyone who still knew about the living source learns the body's location on death. The body keeps the same radiation alert while Enhanced Reactors creates its emitter.
- A bot already standing on a safe floor waits there for treatment. A climbing patient first tries to step onto a reachable landing in the same compartment, then a safe neighboring compartment. If neither has a usable landing, the bot climbs down when safe and retries the search every two seconds. Retreating bots also try to leave ladders at their refuge. The addon never moves player-controlled characters. A direct order can interrupt this low-priority wait.
- Workers can climb ladders to reach a patient, but must step off before aiming or spraying. They can treat someone still on a ladder from a nearby landing with a clear view and enough room to aim. If no suitable position is reachable, the worker releases the supplies and waits five seconds before trying that patient again. Another worker can take over immediately.
- Treatment priority is `min(79, 45 + 0.34 × patient contamination)`. Severe contamination can interrupt a routine order, but never outranks rod cleanup. As treatment progresses, the priority falls toward 45, so a nearly clean patient or an emitting body still gets at least the former treatment priority.
- NPCs replace empty tanks and cartridges for other substances, setting the old cartridge down beside the device. They use any remaining Deconsol and fetch a refill when it runs out. If supplies run out, unfinished treatment can resume when more Deconsol becomes available, even below the threshold for a fresh Geiger alert.
- NPCs announce the start of spraying and successful treatment. Confirmed completion clears that character's radiation alert. Spraying also clears the radiation emitted by a treated corpse.

## Outposts

- Civilians look for safer ground without detouring for a suit while fleeing. Merchants stop trading when they or their work post are at risk. Their post order stays in place but yields to evacuation. Trading resumes once both locations are safe, subject to normal game restrictions.
- A resident who sees a member of the player's team holding an exposed rod uses one of several warning lines. If the hazard persists, security attempts a vanilla arrest even if there is no suit nearby. Dropping the rod after a warning does not immediately clear responsibility.
- A confirmed incident costs 5 reputation points. Each local NPC death attributable to exposure from the player's rod costs another 5 points, subject to the vanilla limit. An unattended rod with no identified culprit still prompts a response and carries no reputation penalty on its own.
- Attributing a death requires a significant dose from the rod. If a faulty reactor or another known source could account for an increase in exposure, that increase is excluded. A new source does not erase a dose already attributed to the rod. Treatment reduces the remaining attributed dose.
- At round start the addon tops up the outpost to three usable Hazmat suits, three pairs of tongs and three charged cabinet counters. Existing supplies count. It tries one of each kind before adding seconds and thirds. If only two suits fit, both are placed; excess items are not dropped on the floor. A shielded crate is still supplied separately if missing.
- A new outpost can stock one sprayer and one usable Deconsol tank in compatible shared cabinets. Each item is stocked only if its supply is missing. The outpost uses that stock for the rest of the round.
- New supplies at another faction's outpost follow the game's theft rules, including the oxygen tanks supplied with suits and counters issued to station staff. Free loot stays free. The addon does not mark existing items, replacement tanks you insert, or supplies spawned on your submarine or at your own outpost.

## Submarines

- Friendly NPCs try to move out of known radiation fields. Illness or injury can make escape more urgent. Suitable protection reduces the perceived threat.
- Mission passengers can report and avoid radiation, receive treatment, and take cleanup or spray assignments. Their role makes a given hazard count more heavily when the addon compares workers.
- Cleaning up a rod on the floor has high priority and can interrupt routine work. An accessible reactor with a free slot and adequate shielding is one option for a rod with usable fuel. With Enhanced Reactors 1.0.37, crew avoid loading a standard reactor below 75% condition: even one active uranium rod could cause a leak. This floor cleanup leaves spent rods already inside in place. Only an operator request starts unloading.
- NPCs leave a loose rod alone while any living, conscious player is in its compartment. Entering or waking up there cancels cleanup before pickup. Once an NPC has the rod, the NPC can finish delivery even if a player enters. Warnings and evacuation continue throughout.
- Idle NPCs generally avoid choosing the reactor room as a place to wander or wait. They can still pass through, enter on assignment, or remain there when a scenario requires it. This keeps the room clearer for reactor maintenance.

## Reactor operation and storage

- A bot who can see a leaking reactor within 250 units can recognize and report it without a counter. Seeing the leak stop is enough for an all-clear. Losing sight is not. The reactor, not every installed rod, is the source. A damaged reactor with no emissions does not raise a radiation alert.
- A bot who knows a reactor is leaking reports it to their normal repair tasks, even before the game shows a damage icon. For this reactor only, the bot considers repair with the same skill threshold as a direct repair order. An engineer with 45 electrical skill can therefore start work at 49% reactor condition without an order. This does not raise the engineer's actual skill or make the repair faster or safer.
- A positive bid for that repair gets at least 78. It can interrupt a wait order without cancelling it. The game still decides which bots can repair the item, handles tools and blocks work in a fire. Radiation protection and withdrawal still apply. Once the bot learns the leak has stopped, normal repair rules resume.
- A bot who knows of an exposed rod in the reactor's compartment postpones reactor repair, even in protective gear or under a direct order. Work already underway stops. The order stays in place and the reactor becomes eligible again when the bot learns the room is clear. This rule does not block repairs to other equipment.
- Adding fuel to a free slot stays a normal reactor operation. Bots do not remove working fuel, even when the game considers the reactor overfuelled. The temperature controls still work. Adding several rods at once can cause a fire before the controls catch up. An operator warns about sustained critical temperature; players can still remove fuel manually.
- Keep fresh fuel in an accessible reactor cabinet for normal refuelling. The operator can make room in a shielded crate for disposal, but this does not teach the game's fuel search to retrieve replacements from a locked crate.
- When asked by the reactor controls to remove spent fuel, the operator looks for protection, a safe destination and tongs. Just before pickup the operator estimates the risk of holding the rod with the equipment actually available. Tongs halve only that rod's contribution. An unsafe pickup or a missing destination leaves the rod installed, even if refuelling must wait. The operator reports the problem. A floor drop is not a disposal option for installed fuel.
- Ordinary cleanup, sorting and deconstruction by bots leave used and activated rods alone. A full, unused, inactive rod can still be tidied. When no ready receptacle is available a bot can make space in a full shielded crate by setting one such rod on the floor beside it. A closed crate on the reactor-room floor counts as stored even when empty. It remains available for emergency work.
- Engineers and assigned operators can collect one oxygenated Hazmat suit and an empty pair of tongs in their spare time. On board they leave at least one shared item of each collected kind. Station staff may take the last one. A compatible bag is preferred. Without space, they can wear a suit if the outer clothing slot is free and breathing conditions allow it, but leave the tongs where they are. This stock rule does not restrict emergency use.

## Assignments and priorities

The addon assigns informed workers to rod cleanup and decontamination. Each kind of work competes once in the game's objective manager. One worker can have multiple targets without a predetermined sequence.

| Activity | Priority |
| --- | ---: |
| Treatment | 45–79 |
| Leak repair | Unchanged from the game |
| Standard player orders | 60–70 |
| Known leaking reactor, eligible native repair | At least 78 |
| Rod cleanup and requested unloading | 80 |
| Background reactor supplies | 3 |
| Radiation avoidance | 0–81, based on local intensity and personal risk |
| Native firefighting, even without radiation | At least 85 if already eligible |

Bots doing higher-priority work are considered busy, whether they chose it themselves or received an order. For example, a free assistant can take over rod cleanup from an engineer in combat. Without a suitable replacement the assignment waits. This does not predict whether the assistant will also enter combat.

An engineer can finish putting a rod away before following a wait order. If their avoidance priority rises above 80, they can instead release the rod for another worker and retreat. Ties follow the game's normal selection rules.

The game decides whether to repair a leak and how to get and use a welder. Like other work, repair can still be affected by radiation on the way or at the destination.

A bot considers retreat above priority 3 and can stop at 2 or below. This lets it tolerate weak residual exposure behind cover. These values predict urgency, not the dose applied by Enhanced Reactors.

Normal travel favors lower-risk routes. Critical work, including rod cleanup, firefighting, rescue, combat, escape and leak repair, uses the original movement cost. Both still check the chosen route. The check uses the current and remaining path points. A narrow exposed stretch between points can be missed. If a trip needs protection, the worker can fetch it before entering the unsafe area and resume from the pickup point. Without a suitable suit, only that target is temporarily unavailable to this worker. The bot checks the unsafe point again. It does not restart the same dangerous job just because it took a step away or heard about an unrelated source. A safer target or route, usable protection or a different supply can put the job back in contention.

## Cleanup and firefighting

Each exposed rod has its own assignment. One worker can collect several rods in succession, or different workers can collect them in parallel. A bot can take useful extra gear already within reach without making a detour. A usable radiation suit needs oxygen. Tongs halve the assessed contribution of the rod carried in them, not other sources. Actual radiation effects remain under Enhanced Reactors' control.

Travel ends on native arrival, failure or interruption. There is no addon deadline based on estimated travel time. The worker still checks the actual outcome of a transfer or treatment.

For a tool needed by the addon, bots free only the hands it needs. They put other items in ordinary inventory first, then set them down if necessary. A two-handed extinguisher can be put down to retrieve a crate. A live rod, loaded tongs and equipment needed for the same operation are not discarded to make space. When an addon job stops, the worker can put down a borrowed crate without unloading its contents, return personal tongs to a toolbelt, or keep equipment needed by the next job. Optional Geiger scans do not displace equipment.

If the tongs reject a rod or lose it in transit, the NPC tries picking the rod up directly. Another NPC can take over if pickup or movement fails. One worker failing to retrieve a crate does not disqualify the shelf for another.

The assigned worker announces the start and confirmed completion of cleanup. Confirmation clears that rod's alert for the NPCs who knew about it. Other sources and readings without a known source retain their independent alerts.

NPCs remove protection the addon equipped after the hazard is resolved and they have been safe for five seconds. They return it to an accessible cabinet in the current compartment or set it down for someone else to use. Clothing they equipped on their own stays under vanilla control.

Workers prefer a nearby compatible receptacle: a shielded crate, a deconstructor or an eligible submarine reactor. If none is available at an outpost, they can use a suitable airlock from inside. An unavailable destination does not remove the hazard.

On a submarine, another worker with access to a crate takes precedence over a temporary move. If nobody can contain a loose rod, a bot can move it to safer ground nearby. The move must reduce the highest projected exposure of other people or a damaged reactor's work area by at least a quarter without appreciably worsening anyone else's exposure. This is not disposal: the rod still irradiates the area, the alert stays active, and a newly available crate can still be used. Bots do not keep moving the same rod from one floor spot to another.

Crate disposal succeeds after the lid closes and the crate shields the rod. Deconstructor disposal succeeds when the machine processes the rod. If the deconstructor stops while the rod is inside, the alert stays active. Reactor storage succeeds after transfer into a reactor that can contain the rod's radiation. Airlock disposal succeeds once the rod is outside, and the worker closes any hatch they opened. If a chosen destination becomes unusable, a responder can try another one when available.

Bots do not pick up a rod in a burning compartment. If fire breaks out during pickup, cleanup pauses. The game decides who can fight a fire and how. Every eligible firefighting objective gets at least 85, even without radiation. That puts even a small fire ahead of rod cleanup and ordinary orders. A zero priority stays zero, and stronger emergencies can still win. A fire report alone reveals nothing about radiation.

The game decides when to get a mask or diving suit on all trips, including cleanup, treatment and withdrawal. Low oxygen alone does not send anyone on a detour for a Hazmat suit. A bot can still put on useful radiation protection within reach. When radiation itself requires a suit, a worker without breathing gear cannot rely on one stored in an airless room.

A worker who already knows the rod room is unsafe or unreachable will not fetch a crate for it. The same applies to an inaccessible sprayer. The game may discover a blocked passage only after travel starts. If a worker cannot reach a crate or carry it to the rod, that worker can try a different option and another worker can still use the same crate. An interruption such as combat does not count as a failed trip.

## Deferred ideas

- Give different roles their own responses to radiation levels. NPCs currently use the same avoidance rules for Geiger alerts.
- Let NPCs treat radiation sickness with medication.
