# Planning changes

Present a plan before making changes. Start implementation only when the user explicitly asks you to proceed.

## When to stop

1. **Wait for answers.** If questions for the user arise, stop planning or implementing immediately. Ask the outstanding questions together. Do not draft or finish the plan, make changes, or resume work until the user has answered all of them. Silence, partial answers and assumed defaults are not decisions.
2. **Flag departures from the agreed plan.** If new evidence calls for substantially more complexity, a different architecture, changes to vanilla behavior or a change in agreed scope, explain what changed and why. Wait for the user's decision before continuing.

## Design rules

3. **Extend vanilla AI with radiation awareness.** Do not duplicate or repair general-purpose vanilla AI. Look for a vanilla equivalent of every proposed mechanic and reuse it where possible. If you propose custom logic where a vanilla counterpart exists, compare the options and stop for the user's decision, even if custom code would meet the requirement better or is the only way to meet it fully.
4. **Keep NPC planning local.** Do not try to prove in advance that an NPC can complete an entire task. Look ahead at most one or two actions. Do not enumerate routes or simulate every combination of worker, equipment and destination, even for a single step.
5. **Prefer a simple solution for common cases.** If covering rare cases would add substantial complexity, describe the remaining cases, their consequences and the cost of handling them. Let the user choose the trade-off.
6. **Act on known constraints and observed outcomes.** Respond to radiation hazards and use the result of each action to choose the next step. Remember what failed without assuming the whole task is impossible for everyone.
7. **Verify the cause before fixing it.** Use code, logs or a reproducible scenario to distinguish observations from hypotheses. If the evidence is insufficient, propose a targeted diagnostic check rather than a speculative fix.
8. **Consider removing code first.** If an addon restriction caused the problem, check whether removing it restores the desired behavior before adding a workaround.
9. **Check other affected tasks.** Look for the same failure elsewhere. Share a solution when the underlying behavior is genuinely common, not just because other tasks might need it someday.
10. **Separate NPC failure from addon failure.** Judge decisions using what the NPC knew at the time. A death, lost fight or unfinished job alone does not establish a defect.
11. **Keep diagnostics observational.** Record the results of existing decisions without changing gameplay or repeating expensive checks. Follow [Extending diagnostics](DEBUG.md#extending-diagnostics).

## Checklist for substantive plans

- What does vanilla already do, and what must the addon add?
- What existing code or restriction could be removed?
- Which tasks are affected, and which should remain unchanged?
- Which cases are intentionally out of scope?
- What assumptions remain, and what evidence supports them?
- Which [server scenarios](TEST.md) or other checks will demonstrate success?
