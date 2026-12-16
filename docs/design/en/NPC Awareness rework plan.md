Most current problems can be fixed individually, or we can rework a few mechanics and address the underlying issues across the board.

The main idea is to split everything into general systems shared by all features instead of building one-off solutions for individual tasks. Some of this is already in place. Here's an overview of the intended design. The examples are illustrative, not exhaustive. Full lists will come separately.

## Core concepts

The central concept in the mod is a radiation hazard (just “hazard” from here on). In essence there's only one hazard: radiation itself. Radiation almost always has a source, the second key concept in the mod. We don't change radiation or its sources. Enhanced Reactors defines both.

## High-level systems

Hazard detection → hazard reporting → events and responses → orders and priorities

This is just the simplest possible cycle. In practice the systems don't run in a fixed sequence and can activate independently. For example, an NPC might discover another hazard while disposing of a rod.

This overview also leaves out supporting systems and mechanics such as pathfinding and suspected hazards. Some get a partial description here, others none at all. See the relevant sections below or separate documents for details.

### Hazard detection

An NPC needs to find out whether there's a hazard and what's causing it.

Sources fall into two loose categories: hidden and visible. There shouldn't be a fundamental difference in implementation, since both come down to radiation. The only difference is whether the NPC can recognize the radiation around them and identify its source without a Geiger counter.

With a hidden source, the NPC doesn't know it emits radiation and can only find out using a Geiger counter. With a visible source, the NPC can tell at a glance. Seeing the source is enough to know it emits radiation.

Visible hazards include:
- Active or spent rods in plain sight: held in hands or tongs, lying on the floor, or in an unshielded inventory the NPC has interacted with.
- An open case containing active or spent rods.
- Visible radioactive ores (uranium, thorium): on the floor, in a character's hands, or in an unshielded inventory the NPC has interacted with.

As the list suggests, the distinction depends on context. Radioactive ore might be in a bag the NPC has never interacted with, in which case the NPC discovers the hazard using a Geiger counter.

Knowing there's a hazard and knowing its source are different things. Learning about radiation and identifying its source are separate processes. This matters for hidden sources: an NPC might know there's radiation in a compartment without knowing why. For now, if a hazard has a source, the NPC learns about it as soon as they discover the hazard. That will change later.

### Hazard reporting

NPCs can learn about hazards and/or their sources firsthand or from another NPC who reports them. Broadly speaking, how an NPC learned about a hazard shouldn't matter.

A report can appear in chat, but it doesn't have to. If several hazards turn up in quick succession, we might show just one warning to avoid flooding chat. NPCs still learn about all of them.

Reporting range can follow vanilla Barotrauma's local and radio chat rules. As far as I know, vanilla NPC communication differs between outposts and submarines, so for now reports at an outpost always reach the entire outpost.

Reporting should also follow the game's general logic. For example, the NPC making the report has to be able to speak.

### Events

It's hard to discuss events without mentioning orders and priorities. I'll refer to that system here and cover it in detail below.

NPCs are essentially event sources. Events include discovering a hazard, identifying or eliminating its source, noticing symptoms of radiation sickness, and so on. The orders and priorities system handles responses. In effect, events tell it how the situation has changed. An event should trigger a reassessment of the active task assigned by the orders system.

### Orders and priorities

NPCs need to deal with hazards and avoid them. This system issues orders and assigns priorities. An event can lead to an order that generates another event, which leads to another order, and so on. Priorities need to change on the fly. An event during execution or decision-making can change priorities or even cancel an order.

The system should issue an order and track its execution. We don't need a thousand events for every inventory change. Each order can have its own smaller decisions and priorities, such as finding a route to gear or deciding where to leave a rod if interrupted. The system reassesses affected tasks and decides whether to continue, modify, or interrupt them. The task executor checks whether the current action is feasible and handles stopping.

Both system-wide and within an order, decisions can depend on many factors: the NPC's health, gear worn and/or available, hazard location, the NPC's knowledge of the hazard, their role, etc. Several NPCs can work on different tasks in parallel, or more than one NPC can take on a single task (putting out a reactor fire, for example). An NPC can respond to a single event in more than one way.

Example of how events and orders interact:
- Event: a guard at an outpost spots a rod.
- The orders system recognizes a previously unknown hazard → issues an order to report it → the guard warns those nearby.
- Event: other NPCs at the outpost learn about the hazard. The orders system now considers them for orders related to it.
- The system orders the guard and everyone informed to leave the compartment.
- The system looks for someone to clean up the rod and an available disposal method. It finds a method, selects an engineer, and issues the order.
- While the engineer tries to carry out the order, their health drops to 10%, triggering an event.
- The system looks for another candidate, takes the engineer off disposal duty, and orders them to move somewhere safe. A mechanic gets the new disposal order.
- The mechanic completes the order, triggering an event: the source is gone.
- When an NPC gets the all-clear, the system reviews their retreat task. It cancels the task if the remaining hazards known to that NPC no longer warrant retreat.

This isn't a strictly sequential chain. Events can happen in parallel.

## Target design and temporary rules for the first implementation

The first implementation should test the full cycle using rod cleanup. An NPC learns about a hazard, the system assigns someone, revisits the task as conditions change, and ends it once disposal is confirmed. We can simplify some awareness and response selection rules at this stage.

| Mechanic | Target design | Temporary rule |
| --- | --- | --- |
| **Knowing disposal is complete** | The cleaner or a witness confirms that the source is shielded or removed. Others learn through a report or their own inspection. | Once disposal is confirmed, the system automatically clears the alert for that source for all NPCs who knew about it. Other hazards and readings with unknown sources are checked separately. |
| **Identifying the source** | An NPC can know about radiation in a compartment and identify the source later during an inspection. | Use the current method of matching a counter reading to a likely source. If there's no match, keep an alert at the measurement point. No separate investigation task yet. |
| **Player order priority** | When an autonomous response can override a player order is configurable. | A feasible explicit player order takes precedence over all addon responses. If the cleaner is already carrying a rod, they follow the carry interruption procedure before switching tasks. |

### Example: “Disposal complete”

The system confirms completion by checking the outcome. For a case, for example, the rod must be inside and the case must close and restore shielding. **Confirmation ends the cleaner's task. The all-clear updates what other NPCs know.** In the first implementation both happen together. Once we introduce local all-clears, the way memory gets updated will change, but the criteria for successful disposal will stay the same.
