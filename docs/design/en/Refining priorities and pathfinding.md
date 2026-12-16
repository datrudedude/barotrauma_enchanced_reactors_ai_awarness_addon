Problem: NPCs often won't go to decontaminate another character because pathfinding treats both the contaminated character and their compartment as obstacles.

Solution: we could patch this specific case, but a systematic approach would give us principles for NPC behavior on other tasks too.

# Theory

NPCs should try to minimize time near hazards. How hard they try should depend on the task, the environment, and the NPC.

## Assessing the environment and the character

Let's look at the parameters in detail. Decisions depend on two related measures: subjective threat level (STL) and subjective exposure (SE).

### The idea behind STL

STL determines how an NPC perceives a hazard. We use it, for example, to decide who gets a task and to calculate other parameters.

#### Components of STL

1) Base threat level: the radiation level from the hazard the task addresses. This is the main component of STL. For tasks without a hazard, such as navigation, it's 0.
2) Base environmental threat level: radiation from other nearby hazards.
3) General gear: NPCs can use protective gear in irradiated areas. Wearing it lowers STL in proportion to the protection it provides. This includes not just ER gear but any clothing, armor, or suit with radiation sickness resistance. If the NPC wears several items with different resistance values, use the highest.
4) Status effects: medications, active perks, health conditions, etc. also affect STL. Taking potassium iodide, for example, grants radiation sickness resistance and thus lowers STL. Low health or advanced radiation sickness raises it.
5) Extra gear: for some tasks or subtasks, specific gear can significantly reduce the threat. An example is using tongs for rod cleanup. Extra gear doesn't affect the assessment of other hazards.

#### Preliminary STL formula

$$
T_{sub} =
\frac{
    (T_{env} + T_{task}(1 - P_{tl})) \cdot (1-P_{eq}) \cdot (1-P_{st})
}{
    1-P_{nst}
}
\cdot K_{role}
$$

Where:

- `T_sub` — the NPC's subjective threat level
- `T_task` — task threat level (>=0)
- `T_env` — environmental threat level, excluding the task hazard (>=0)
- `P_tl` — protection from extra gear [0, 1]. Zero if no applicable extra gear is available.
- `P_eq` — protection from general gear [0, 1]
- `P_st` — protection from status effects [0, 1]
- `K_role` — role factor (>= 0), from the table below:

| Role | Factor |
| --- | --- |
| Assistant | 0.6 |
| Engineer | 0.7 |
| Security officer | 0.8 |
| Mechanic | 0.8 |
| Other roles | 1 |
| Passengers | 2 |

Protection stacks multiplicatively, not additively.

Preliminary formula for `P_nst`:

$$
P_{nst} = \operatorname{clamp}
\left((1-H)\cdot k_h + R\cdot k_r,\ 0,\ 0.9\right)
$$

Where:
- `H` — health fraction [0, 1] (negative health always counts as 0)
- `k_h` — health constant (currently 2)
- `R` — radiation sickness fraction [0, 1]
- `k_r` — radiation sickness constant (currently 2)

More parameters will be added later.

Preliminary formula for `T_env`:

$$T_{env} = \max\left(\{0\}\cup\{T_s\mid s\in S\setminus S_{task}\}\right)$$

Where:
- `T_env` — environmental threat level
- `T_s` — threat level from source `s`
- `s` — an individual hazard source
- `S` — set of nearby sources known to the NPC
- `S_task` — set of sources associated with the task

Example: a medic faces a task threat of 100 and an environmental threat of 50, with 50% protection from extra gear, 60% from general gear, 25% from status effects, full health, and 30% radiation sickness:

$$
P_{nst} = clamp(0 \cdot 2 + 0.3 \cdot 2, 0, 0.9) = clamp(0.6, 0, 0.9) = 0.6
$$

$$
T_{sub} = \frac{(50 + (100 \cdot 0.5)) \cdot 0.4 \cdot 0.75}{0.4} \cdot 1 = 75
$$

### The idea behind SE

SE is mainly used for pathfinding. It's essentially STL multiplied by time.

#### Preliminary SE formula

$$
V_{sub} = T_{sub} \cdot t
$$

Where:
- `V_sub` — SE
- `T_sub` — STL
- `t` — estimated in-game time near the hazard

Example: an STL of 50 for 100 arbitrary time units:

$$
V_{sub} = 50 \cdot 100 = 5000
$$

## Using the parameters to assign and execute tasks

STL guides assignment: prefer the NPC with the lowest STL. Each task has its own SE threshold beyond which execution is canceled. We use this threshold for pathfinding and subtask prioritization. Each task also has its own threat weight, likewise used for pathfinding and prioritization.

## Pathfinding and subtask prioritization

Tasks often involve several stages: finding a route to gear or a hazard, then performing a series of actions. STL and SE inform decisions at each stage, such as whether to pick up protective gear, how to reach a compartment, and whether to continue at all.

### Choosing a route

We'll compare routes by total route score (RS). When several routes are available, choose the one with the lowest RS.

#### Preliminary RS formula

$$
O(R) = \sum_{e \in R} O(e)
$$

Where:
- `O(R)` — RS
- `O(e)` — route segment score
- `e` — route segment
- `R` — route (a sequence of segments)

Preliminary formula for the segment score `O(e)`:

$$
O(e) = C_{vnl} + K_v \cdot V_{sub,e}
$$

Where:
- `O(e)` — route segment score
- `e` — route segment
- `C_vnl` — vanilla segment score
- `K_v` — threat weight for the task (>=0)
- `V_sub,e` — SE for the segment

#### Task SE threshold

To determine whether a route makes the task feasible, calculate the maximum SE the NPC would incur (also called maximum SE, total SE, etc.). This is essentially how much radiation the NPC would be exposed to during the task. If maximum SE exceeds the threshold, the task can't be completed via this route. The feasibility condition is:

$$
V_{route} \le V_{lim}
$$

Where:
- `V_route` — maximum SE along the route
- `V_lim` — SE threshold

Total route SE is the sum of SE across all segments:

$$
V_{route} = \sum_{e \in R} V_{sub,e}
$$

Where:
- `V_route` — total route SE
- `e` — route segment
- `R` — route (a sequence of segments)
- `V_sub,e` — SE for the segment

At this stage we only consider expected exposure during travel, not the time spent performing the task's actions.

When replanning, recalculate SE for the remaining sequence of subtasks. Don't include previously accumulated SE. The NPC's current state already reflects the consequences of earlier exposure when calculating STL.

#### Accounting for projected NPC and hazard states

Route calculations consider both the NPC's current state and their expected state at each stage. For example, on a route that includes collecting protective gear, apply its effect on STL only to segments after the NPC is expected to put it on. Extra gear affects STL only during stages where the NPC is expected to use it directly. Projecting state changes must not alter the NPC's actual state. Initially we won't predict health changes, radiation sickness progression, or medication effects wearing off. Use their current values at the time of route calculation.

Some hazards also change predictably during a task. For example, an NPC carrying an active rod moves the hazard with them. SE for the route to the disposal point must reflect that.

#### Using RS and SE

RS informs both route planning within subtasks and decisions such as whether to pick up protective or extra gear.

Feasibility comes first: total SE must not exceed the task threshold. Of the feasible routes considered, choose the one with the lowest RS. If the lowest-scoring route exceeds the SE threshold, that's not grounds to cancel the task. Consider alternative routes.

For decisions affecting later subtasks, calculate RS and total SE for the entire remaining sequence, not just the current subtask.

The following examples illustrate how to use RS and maximum SE. The numbers are hypothetical and actual values may differ considerably.

Example 1:
- An NPC gets a task to treat another NPC with Deconsol. They need to find a sprayer, Deconsol, and possibly protective gear.
- The NPC calculates an initial end-to-end route to collect the sprayer and Deconsol and reach the patient. Maximum SE is 200, below the task threshold, so the order is feasible. RS is 1000.
- The NPC also calculates an alternative route that includes collecting and putting on protective gear. Its RS is 1100. Both routes meet the SE threshold, so the NPC chooses the route without protective gear.
- The rest of the route is calculated as new subtasks arise and the NPC learns more about existing hazards.

Example 2:
- An NPC gets a task to dispose of a rod.
- The NPC calculates initial end-to-end routes for different disposal methods. There's no shielded case, leaving the deconstructor or throwing the rod into the ocean. For the deconstructor, maximum SE is 3000 and minimum RS is 5000. For the ocean, SE is 4000 but RS is 3000. Both exceed the SE limit, so the order isn't feasible. The NPC recalculates the initial routes with a detour to find and put on protective gear. Maximum SE / minimum RS are now 600/4000 and 800/3200 respectively. Ocean disposal still exceeds the task's SE threshold, so the NPC chooses the deconstructor.
- The NPC follows the route, puts on the gear, and proceeds through the subtasks.
- While picking up the rod, the NPC learns of a new hazard and recalculates the remaining route. With the new hazard, the route to the deconstructor now exceeds the SE threshold, as do all alternative methods and routes. The task is canceled.

Existing systems handle updates to NPC hazard knowledge and task cancellation. Changing or extending them is outside the scope of this document.

## Planning limits and simplifications

The limits below apply to the first implementation and may change later. They aren't fundamental principles of the system.

### Limiting the number of options

There may be too many ways to complete a task to try them all.

Planning rules:

- First consider doing the task with current gear.
- Always consider collecting protective gear if available, whether or not the route without it is feasible.
- Always consider using task-specific extra gear if available.
- A single option may combine general and extra gear.
- Consider at least one route for each supported method of completing the task, if a route exists.
- Spend the remaining computational budget on alternatives.
- Calculate at most 20 options per planning cycle.
- Of the options considered that meet the SE threshold, choose the one with the lowest RS.
- If none of the options considered are feasible, treat the task as infeasible for this planning cycle.

The option limit will change.

### Estimating travel time

Initially, estimate segment travel time from its length and the nominal speed of the NPC's movement mode.

$$
t_e = \frac{L_e}{v_e}
$$

Where:
- `t_e` — estimated segment travel time in seconds.
- `L_e` — segment length.
- `v_e` — nominal speed for the movement mode.

Initially we ignore additional delays, acceleration, deceleration, and other dynamic factors.

The estimate is approximate and intended for decision-making, not precise predictions of task duration.

### Simplified threat assessment for pathfinding

Initially, use a simplified compartment-level model to assess hazards along a route.

For `T_env`, assign the whole compartment the highest radiation level within it based on sources known to the NPC, excluding the hazard the NPC is dealing with as part of the task.

$$
T_{env,hull} = \max\left(\{0\}\cup\{T_s\mid s\in S_{hull}\setminus S_{task}\}\right)
$$

Where:
- `T_env,hull` — threat level for the entire compartment
- `S_hull` — set of known hazards in the compartment
- `S_task` — set of hazards associated with the task
- `T_s` — maximum radiation level from the source

For `T_task`, likewise use the maximum radiation level in the compartment, but only from hazards the NPC is dealing with as part of the task.

$$
T_{task,hull} = \max\left(\{0\}\cup\{T_s\mid s\in S_{hull}\cap S_{task}\}\right)
$$

These formulas are a temporary spatial heuristic and may change.

Calculate segment SE using the STL derived from this threat level. If a segment crosses several compartments, calculate SE separately for each portion. When projecting changes to source positions or shielding, update the assessment of the affected compartments too.

This model deliberately allows overestimation to simplify calculations.

Initially, treat `T_env` as 0 outside compartments. A task source carried by the NPC still counts toward `T_task` whether or not the NPC is in a compartment.

# Invariants

- Without hazards, the route score matches vanilla.
- Planning ignores hazards unknown to the NPC.
- A hazard alone doesn't make a segment impassable.
- Of the admissible routes considered, choose the one with the lowest RS.
- When comparing task options, calculate RS and SE for the same sequence of subtasks.
- Planning doesn't change the actual state of the NPC or game world.
- Under unchanged conditions, splitting a segment into several parts must not change total SE.
- A route can traverse the same segment several times. That's why a route must be a sequence, not a set.
- A single source can't count toward both T_env and T_task at the same time.
- Extra gear doesn't affect the environmental component of STL.
- If there are no relevant sources, the corresponding component T_env or T_task is 0.
- All SE calculations in a given implementation use the same unit of time.
