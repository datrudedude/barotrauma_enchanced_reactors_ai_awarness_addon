using Barotrauma;

namespace EnhancedReactorAI;

internal sealed class CleanupObjective(EngineerCleanup job, Submarine submarine, HumanAIController ai,
    CleanupAssignments assignments) : AIObjective(job.Responder, ai.ObjectiveManager, priorityModifier: 1)
{
    private AIObjectiveGoTo? movement;
    private bool requested;
    private double nextAction = Timing.TotalTimeUnpaused + (submarine.Info.IsOutpost ? 0.25 : 0);
    private bool released;
    internal string DebugReason = "cancelled: job or route invalid";

    internal EngineerCleanup Job { get; } = job;
    internal Submarine Submarine { get; } = submarine;
    private bool IsOutpost => Submarine.Info.IsOutpost;

    public override Identifier Identifier { get; set; } = "enhancedreactorai.cleanuprod".ToIdentifier();
    // Continue checking interaction range while vanilla owns travel. A gear child
    // must finish before the cleanup executor can touch the rod or its destination.
    protected override bool ConcurrentObjectives => movement != null && CurrentSubObjective == movement &&
        movement.CurrentSubObjective == null;
    public override bool KeepDivingGearOn => !IsOutpost || Job.UsesOcean;
    protected override bool AllowInAnySub => true;

    protected override float GetPriority() => Priority = objectiveManager.CurrentObjective?.Priority ?? 0;
    protected override bool CheckObjectiveState() => false;

    internal bool ShouldYieldToPlayer() => !IsOutpost && !Job.IsConfirming && Job.Rod.ParentInventory == null &&
        SubmarineRodResponse.PlayerPresent(ExposedRod.GetRoom(Job.Rod));

    protected override void Act(float deltaTime)
    {
        if (!Job.IsConfirming && ExposedRod.GetRoom(Job.Rod)?.FireSources.Count > 0) { return; }
        string? interruption = Abandon ? "objective abandoned" :
            ShouldYieldToPlayer() ? "player returned before pickup" : null;
        if (interruption != null)
        {
            DebugReason = interruption;
            Cancel();
            return;
        }
        double now = Timing.TotalTimeUnpaused;
        if (now >= nextAction)
        {
            nextAction = now + 0.25;
            if (movement is { Abandon: true, IsCompleted: false })
            {
                if (Job.SkipFailedTool())
                {
                    StopMovement();
                    assignments.DebugStep(Job);
                    return;
                }
                Job.PendingUnload?.Warn("access");
                Job.MarkMovementFailed(movement.Target);
                DebugReason = "PathUnreachable";
                Cancel();
                return;
            }
            requested = false;
            bool continuing = assignments.Continue(Job, now, Move, StopMovement);
            if (!requested) { StopMovement(); }
            assignments.DebugStep(Job);
            if (!continuing || Job.IsConfirming && !Job.IsClosingCrate)
            {
                Cancel();
                return;
            }
        }
    }

    private void Move(ISpatialEntity target)
    {
        requested = true;
        if (movement is { Abandon: false, IsCompleted: false } && movement.Target == target) { return; }
        bool closer = movement?.Target == target;
        if (!closer) { ai.PathSteering.ResetPath(); }
        if (closer) { DebugTelemetry.Approach(character, target as Entity, "cleanup outside reach"); }
        if (movement != null) { subObjectives.Remove(movement); }
        movement = new PickupTravel(target, character, objectiveManager, closer);
        AbandonWhenCannotCompleteSubObjectives = false;
        AddSubObjective(movement);
        if (Job.UsesOcean || Job.CurrentChoice.Relocation != null) { movement.ExtraNodeFilter = node => node.Waypoint.CurrentHull?.Submarine == Submarine; }
    }

    private void StopMovement()
    {
        if (movement != null) { subObjectives.Remove(movement); }
        movement = null;
        ai.SteeringManager.Reset();
    }

    internal void Cancel()
    {
        if (released) { return; }
        released = true;
        if (!character.Removed) { Abandon = true; }
        movement = null;
        assignments.Release(this);
    }
}
