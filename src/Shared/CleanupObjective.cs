using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed class CleanupObjective(EngineerCleanup job, Submarine submarine, HumanAIController ai,
    CleanupAssignments assignments) : AIObjective(job.Responder, ai.ObjectiveManager, priorityModifier: 1)
{
    private AIObjectiveGoTo? movement;
    private RadiationRoute? approved;
    private double nextAction = Timing.TotalTimeUnpaused + (submarine.Info.IsOutpost ? 0.25 : 0);
    private bool released;
    internal string DebugReason = "cancelled: job or route invalid";

    internal EngineerCleanup Job { get; } = job;
    internal Submarine Submarine { get; } = submarine;
    private bool IsOutpost => Submarine.Info.IsOutpost;

    public override Identifier Identifier { get; set; } = "enhancedreactorai.cleanuprod".ToIdentifier();
    public override bool KeepDivingGearOn => !IsOutpost || Job.UsesOcean;
    protected override bool AllowInAnySub => true;

    protected override float GetPriority() =>
        Priority = IsAllowed && !Abandon && !ResponseTasks.HasPlayerOrder(character) &&
            !FirefighterPreference.HasFireWork(objectiveManager)
            ? IsOutpost
                ? AIObjectiveManager.MaxObjectivePriority
                : (AIObjectiveManager.HighestOrderPriority + AIObjectiveManager.EmergencyObjectivePriority) / 2
            : 0;

    protected override bool CheckObjectiveState() => false;

    internal bool ShouldYieldToPlayer() => !IsOutpost && !Job.IsConfirming && Job.Rod.ParentInventory == null &&
        SubmarineRodResponse.PlayerPresent(ExposedRod.GetRoom(Job.Rod));

    protected override void Act(float deltaTime)
    {
        // The coordinator compares the carrier's cancellation with the other fire bids first.
        if (!Job.IsConfirming && ExposedRod.GetRoom(Job.Rod)?.FireSources.Count > 0) { return; }
        string? interruption = Abandon ? "objective abandoned" :
            ResponseTasks.HasPlayerOrder(character) ? "player order" :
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
            if (movement != null && Job.Timer.Resource != null)
            {
                string? failure = Job.Timer.Expired ? "transition timeout" :
                    movement.Abandon && !movement.IsCompleted ? "movement abandoned" :
                    Job.Timer.Progress.IsStalled(character, movement.Target, true, now) ? "movement stalled" : null;
                if (failure != null)
                {
                    if (Job.SkipStalledGear(failure)) { StopMovement(); }
                    else
                    {
                        Job.EndTravel(failure);
                        Job.MarkMovementFailed(movement.Target);
                        DebugReason = failure;
                        Cancel();
                        return;
                    }
                }
            }
            bool continuing = assignments.Continue(Job, now, Move, StopMovement);
            assignments.DebugStep(Job);
            if (!continuing || Job.IsConfirming && !Job.IsClosingCrate)
            {
                Cancel();
                return;
            }
        }
        if (movement != null && Job.Timer.Resource == null) { StopMovement(); }
        movement?.TryComplete(deltaTime);
        if (movement is { IsCompleted: false, Abandon: false } && approved != null &&
            !assignments.CheckNativePath(Job, ai, approved))
        {
            nextAction = now;
        }
    }

    private void Move(ISpatialEntity target)
    {
        if (approved?.Travel.Step != Job.ActiveRoute?.Travel.Step || approved?.Travel.Resource != Job.ActiveRoute?.Travel.Resource) { StopMovement(); }
        approved = Job.ActiveRoute;
        if (approved != null) { RadiationRoutePlanner.Install(ai, character, approved); }
        if (movement is { Abandon: false, IsCompleted: false } && movement.Target == target) { return; }
        bool closer = movement?.Target == target;
        if (closer) { DebugTelemetry.Approach(character, target as Entity, "cleanup outside reach"); }
        movement = new PickupTravel(target, character, objectiveManager, closer);
        if (Job.UsesOcean) { movement.ExtraNodeFilter = node => node.Waypoint.CurrentHull?.Submarine == Submarine; }
    }

    private void StopMovement()
    {
        movement = null;
        ai.SteeringManager.Reset();
    }

    public override void OnDeselected()
    {
        DebugReason = "objective deselected";
        Cancel();
        base.OnDeselected();
    }

    internal void Cancel()
    {
        if (released) { return; }
        released = true;
        if (!character.Removed) { Abandon = true; }
        movement = null;
        assignments.Release(this);
        objectiveManager.Objectives.Remove(this);
    }
}
