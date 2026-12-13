using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed class CleanupObjective(EngineerCleanup job, Submarine submarine, HumanAIController ai,
    CleanupAssignments assignments) : AIObjective(job.Responder, ai.ObjectiveManager, priorityModifier: 1)
{
    private AIObjectiveGoTo? movement;
    private RadiationRoute? approved;
    private MovementProgress progress = new();
    private double nextAction = Timing.TotalTimeUnpaused + (submarine.Info.IsOutpost ? 0.25 : 0);
    private bool released;
#if CLIENT && DEBUG
    internal string DebugReason = "cancelled: job or route invalid";
#endif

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
        string? interruption = Abandon ? "objective abandoned" :
            ResponseTasks.HasPlayerOrder(character) ? "player order" :
            ShouldYieldToPlayer() ? "player returned before pickup" :
            !Job.IsConfirming && ExposedRod.GetRoom(Job.Rod)?.FireSources.Count > 0 ? "fire in source room" : null;
        if (interruption != null)
        {
#if CLIENT && DEBUG
            DebugReason = interruption;
#endif
            Cancel();
            return;
        }
        double now = Timing.TotalTimeUnpaused;
        if (now >= nextAction)
        {
            nextAction = now + 0.25;
            if (movement is { Abandon: true, IsCompleted: false } ||
                movement is { Abandon: false, IsCompleted: false } &&
                    progress.IsStalled(character, movement.Target, true, now))
            {
                Job.MarkMovementFailed(movement.Target);
#if CLIENT && DEBUG
                DebugReason = "movement stalled or abandoned";
#endif
                Cancel();
                return;
            }
            bool continuing = assignments.Continue(Job, now, Move, StopMovement);
#if CLIENT && DEBUG
            assignments.DebugStep(Job);
#endif
            if (!continuing || Job.IsConfirming && !Job.IsClosingCrate)
            {
                Cancel();
                return;
            }
        }
        movement?.TryComplete(deltaTime);
        if (movement is { IsCompleted: false, Abandon: false } && approved != null &&
            !assignments.CheckNativePath(Job, ai, approved))
        {
            nextAction = now;
        }
    }

    private void Move(ISpatialEntity target)
    {
        approved = Job.Route?.Routes.FirstOrDefault(route => route.Travel.Target == target);
        if (approved != null) { RadiationRoutePlanner.Install(ai, character, approved); }
        if (movement is { Abandon: false, IsCompleted: false } && movement.Target == target) { return; }
        if (movement?.Target != target) { progress = new MovementProgress(); }
        movement = new AIObjectiveGoTo(target, character, objectiveManager, getDivingGearIfNeeded: false)
        {
            IgnoreIfTargetDead = false,
            AllowGoingOutside = false,
            SpeakIfFails = false
        };
        if (Job.UsesOcean) { movement.ExtraNodeFilter = node => node.Waypoint.CurrentHull?.Submarine == Submarine; }
    }

    private void StopMovement()
    {
        movement = null;
        ai.SteeringManager.Reset();
    }

    public override void OnDeselected()
    {
#if CLIENT && DEBUG
        DebugReason = "objective deselected";
#endif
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
