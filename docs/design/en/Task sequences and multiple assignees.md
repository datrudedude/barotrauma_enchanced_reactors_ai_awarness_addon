Problem:

1) When several tasks come up, two different characters may get assignments even when it would make more sense to use one. For example, if a fire breaks out in a compartment with an active rod, the NPC assigned to carry it will switch to firefighting, triggering a new carrier assignment.
2) Some problems are best handled by several people, such as fighting a large fire or cleaning up several rods with suitable gear. These cases differ fundamentally: the first involves one hazard, the second several. The system needs to be flexible.

Solution: extend threat assessment at assignment time.

## Using route score (RS) and total subjective exposure (SE) for assignment

Right now we use total SE and RS only after assigning a character to a task. They play no part in assignment itself. We'll now use them when selecting assignees too.

### New task priorities and changes to existing formulas

Task score:

$$
O(task) = T_{task} \cdot K_{task}
$$

Where:
- `O(task)` — task score
- `T_task` — radiation level of the hazard associated with the task
- `K_task` — task danger factor (>=0)

Don't confuse `K_task` with `K_v`, currently used in segment scoring to calculate RS. `K_v` has changed too. It now goes directly into SE:

$$
V_{sub} = T_{sub} \cdot t \cdot K_v
$$

And drops out of the segment score formula:

$$
O(e) = C_{vnl} + V_{sub,e}
$$

The planner sets both `K_task` and `K_v` and can change them independently for different reasons, as discussed below.

Tasks rank by descending score. The task addressing the highest-ranked hazard comes first. When an assigned task changes priority, the planner reassesses affected assignments just as it would for a new task. When a task's K_v changes, its previous SE and RS values become stale and must be recalculated.

#### Why make these changes?

Task priority should depend on more than radiation levels. For example, extinguishing a fire in a compartment with an active rod and cleaning up that rod involve the same radiation level. The fire is much more dangerous, so its `K_task` should give it higher priority.

Changing the SE formula gives finer control over task cancellation thresholds and routing. For the same fire, for example, `K_v` can make the SE thresholds much lower so the NPC won't abandon such a critical task.

### How the planner selects an assignee

When evaluating a sequence of assigned tasks, consider only the remaining routes and the NPC's current state. Ignore RS and SE for completed tasks and segments already traveled. When several tasks arise or a new hazard triggers reassessment, the planner considers assignments as follows:

- List available NPCs who know about the hazard, including those already assigned tasks.
- Use the existing candidate ranking system to shortlist several characters if possible.
- For simplicity, limit the shortlist to 3 characters for now.
- For each shortlisted character, build routes with RS and total SE. Choose the character with the lowest route score who meets the new task's SE constraint. Calculations for characters who already have tasks are detailed below. If no candidate considered meets the task constraints, treat the task as infeasible for this planning cycle.
- For simplicity, keep the current limit of 20 attempts per character and the same rules for allocating attempts.
- If the task needs several participants, choose additional assignees by the same criteria as the first, accounting for existing assignees and the gear they've reserved. If no candidate considered meets the constraints, don't assign a second NPC this cycle.
- For simplicity, assume a maximum of 2 characters per task for now.

### Assigning a character with an active task

First compare the new task's priority with the candidate's existing tasks. If the new priority is less than or equal to every existing priority, preserve priorities. If it exceeds at least one existing priority, use the priority change case. Break ties in favor of earlier assignments.

#### Preserving priorities

For evaluation, place the new task after all current tasks finish. Calculate RS and SE for the remaining route of the current work, then add RS and SE for the selected admissible route of the new task. Use the existing projections of NPC and hazard states. The combined RS is the score used to evaluate the candidate.

#### Changing priorities

For evaluation, insert the task before lower-priority work. If the old task is active, first finish stopping the current actions. For example, a character carrying a rod must put it down using the existing mechanism. That requires a route with its own SE and RS.

Add the best SE and RS values for safely stopping the current task or completing all earlier assignments with priority greater than or equal to the new task's, plus the values for the new task. Use the combined RS to evaluate the candidate. If selected, remove lower-priority tasks from the NPC's list and send them back for reassessment and another round of assignment. The NPC who gave them up is still eligible.

#### General rules and simplifications for the first iteration

For simplicity, set SE and RS limits beyond which we stop appending tasks while preserving priorities. This limits the number of tasks per character and hence the number of recalculations. Individual task SE thresholds apply in both assignment cases. Overall sequence SE and RS limits apply only when preserving priorities.

### Several assignees for one task

Tasks gain two parameters: `RequiredExecutors`, the number of assignees needed to consider the task executable, and `DesiredExecutors`, the number the planner aims to assign before stopping. For now `RequiredExecutors` is always 1. `DesiredExecutors` is 1 for every task except firefighting, where it's 2. Both count characters assigned to the task, not those actually working on it at that moment.

### Assignment and reassignment examples

The priorities, RS, SE, and limits below are illustrative and serve to demonstrate planner logic.

#### Example 1 — assigning a task while preserving priorities

- An NPC is doing task A at priority 100. Task B at priority 80 is also in their sequence.
- Task C appears at priority 50. The planner considers two candidates: the assigned NPC and an idle NPC.
- The remaining sequence A and B has an RS of 600. Given the NPC's projected state after A and B, C has an RS of 200.
- The total RS for A → B → C is 800. For the idle NPC, C alone scores 1000.
- Both candidates meet the SE constraints, and the first NPC's new sequence stays within the overall RS and SE limits.
- The first NPC gets C at the end of their sequence.

#### Example 2 — assigning a task that changes the sequence

- An NPC is doing A at priority 100, with B and C queued at priorities 60 and 40 respectively.
- Task D appears at priority 80.
- To evaluate the NPC, calculate RS and SE for the rest of A followed by D. Ignore B and C.
- After comparing candidates, the planner selects this NPC for D.
- The sequence becomes A → D. B and C are removed and returned to the planner for reassessment.
- This NPC remains eligible when B and C are reassigned.

#### Example 3 — interrupting an active task

- An NPC is disposing of an active rod at priority 100. They're already carrying the rod.
- A fire breaks out in the compartment. The firefighting task has priority 300.
- The planner considers the rod carrier and another NPC.
- For the carrier, the existing mechanism calculates a route to safely stop the current actions. That route scores 200, and firefighting afterward scores 400.
- The first candidate's total RS is 600 and the second's is 900. Both meet the SE constraints.
- The first NPC gets the firefighting task. They safely stop carrying the rod and start the new task.
- Rod disposal returns to the planner for reassessment.

#### Example 4 — exceeding sequence limits

- An NPC has two tasks with total SE of 800 and combined RS of 1500.
- A new task appears below both assigned priorities. Its projected SE is 400 and RS is 300.
- The new task's individual SE threshold is 500. The overall sequence SE limit is 1000.
- Although feasible on its own, adding the task would push total sequence SE over the limit (1200).
- This NPC is no longer eligible for the new task. The planner continues evaluating other candidates.

#### Example 5 — assigning several NPCs

- A firefighting task appears with RequiredExecutors = 1 and DesiredExecutors = 2.
- The planner considers three NPCs. All initially meet the SE constraints. Their route scores are 500, 700, and 900 respectively.
- The first NPC gets the task.
- When choosing a second assignee, the planner accounts for gear reserved by the first NPC. The second NPC had planned to use the same protective suit and can't meet the SE threshold without it.
- The third NPC meets the task constraints even with that gear reserved and becomes the second assignee.
- The planner reaches DesiredExecutors and stops searching.

#### Example 6 — no additional assignee available

- A firefighting task appears with RequiredExecutors = 1 and DesiredExecutors = 2.
- Only one of three candidates meets the task constraints.
- That NPC gets the task. Even though the planner hasn't reached DesiredExecutors, the task is feasible and the NPC starts work.
- If the task is reassessed later, the planner may try to assign another NPC.

#### Example 7 — no eligible candidates

- The planner selects the three best NPCs using the existing candidate ranking system.
- For each NPC, it calculates options accounting for current and available gear, assigned tasks, and alternative routes.
- None of the candidates considered meet the task constraints.
- The task is infeasible for this planning cycle. The planner doesn't consider NPCs outside the shortlisted pool.

#### Example 8 — losing an assignee

- Two NPCs are assigned to fight a fire.
- One gets a higher-priority task and leaves firefighting duty.
- The other continues fighting the fire because the remaining count meets RequiredExecutors.
- The task goes back for reassessment to find another assignee and reach DesiredExecutors.

## Invariants

- An NPC can have a sequence of assigned tasks but can't execute several active tasks simultaneously.
- Individual task SE constraints apply in both assignment cases.
- Overall sequence RS and SE limits apply only when preserving priorities.
- Changes to the sequence account for projected NPC and hazard states after preceding tasks.
- Priority changes account for the cost of safely stopping current actions.
- Canceling a task for one assignee doesn't cancel it for the others.
- The same NPC can't be assigned to the same task twice.
- Planning for multiple assignees accounts for resources reserved by others.
- Changing a sequence during candidate evaluation doesn't change the NPC's actual assignments.
- Only eligible candidates who have been evaluated can be selected.
