using System;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal static class ResponseObjectives
{
    // Classify the root, never a GoTo nested under an order or an emergency.
    internal static bool Background(Character npc, AIObjectiveManager manager, AIObjective goal)
    {
        if (manager.CurrentOrder == goal || manager.IsOrder(goal) || goal.ForceHighestPriority ||
            goal.GetType().Assembly != typeof(AIObjective).Assembly) { return false; }
        return goal switch
        {
            AIObjectiveIdle idle => idle.Behavior != AIObjectiveIdle.BehaviorType.StayInHull || npc.IsEscorted,
            AIObjectiveGoTo travel => !travel.IsWaitOrder,
            AIObjectiveCleanupItem or AIObjectiveCleanupItems or AIObjectiveRepairItem or AIObjectiveRepairItems or
            AIObjectiveChargeBatteries or AIObjectiveContainItem or AIObjectiveDeconstructItem or AIObjectiveDeconstructItems or
            AIObjectiveGardening or AIObjectiveGardeningSpecificPlant or AIObjectiveGetItem or AIObjectiveGetItems or
            AIObjectiveLoadItem or AIObjectiveLoadItems or AIObjectiveMoveItem or AIObjectiveOperateItem or AIObjectivePrepare => true,
            _ => false
        };
    }

    // Scores use the planner's source weights (1, 2, 4, 8) and task coefficients.
    // Never bid relative to the winning objective. Orders start at 60, emergencies at 90.
    internal static float Priority(ResponseTaskKind kind, double score) => kind switch
    {
        ResponseTaskKind.Treatment => Math.Clamp(10f + 5f * (float)score, 10f, 48f),
        ResponseTaskKind.RodCleanup => Math.Clamp(46f + 4f * (float)score, 46f, 80f),
        ResponseTaskKind.Firefighting => Math.Min(89f, 81f + (float)score),
        _ => 0
    };

    internal static AIObjective? Executor(AIObjectiveManager manager) =>
        manager.CurrentObjective is ResponseRoot root ? root.CurrentSubObjective : manager.CurrentObjective;

    internal static void Activate(Character npc, AIObjective goal)
    {
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        if (manager.CurrentObjective is not ResponseRoot root) { throw new InvalidOperationException(); }
        root.Attach(goal);
    }
}

// The manager owns selection. Only this root's current child owns physical work.
internal sealed class ResponseRoot : AIObjective
{
    private readonly ResponseTasks tasks;
    internal readonly ResponseTaskKind Kind;
    internal Hull? Refuge { get; set; }
    internal float Score;
    internal ResponseTasks.TaskAssignment[] Targets { get; private set; } = Array.Empty<ResponseTasks.TaskAssignment>();
    internal ResponseTasks.TaskAssignment? Target { get; private set; }

    internal float SetTargets(ResponseTasks.TaskAssignment[] targets, float personalPriority)
    {
        Targets = targets;
        Target = targets.OrderByDescending(a => a.Priority).ThenByDescending(a => a.Running)
            .ThenBy(a => a.Cost).ThenBy(a => a.Key.Target.ID).FirstOrDefault();
        return Target?.Priority ?? personalPriority;
    }

    internal ResponseRoot(Character worker, AIObjectiveManager manager, ResponseTaskKind kind, ResponseTasks tasks)
        : base(worker, manager, 1)
    {
        Kind = kind;
        this.tasks = tasks;
        Identifier = ("enhancedreactorai." + kind).ToIdentifier();
        AbandonWhenCannotCompleteSubObjectives = false;
    }

    public override Identifier Identifier { get; set; }
    public override bool AllowMultipleInstances => true;
    public override bool IsDuplicate<T>(T otherObjective) => otherObjective is ResponseRoot root && root.Kind == Kind;
    public override bool ForceRun => CurrentSubObjective?.ForceRun == true;
    public override bool AllowAutomaticItemUnequipping => CurrentSubObjective?.AllowAutomaticItemUnequipping == true;
    public override bool KeepDivingGearOn => CurrentSubObjective?.KeepDivingGearOn == true;
    protected override bool AllowInAnySub => true;
    protected override bool CheckObjectiveState() => false;
    protected override float GetPriority()
    {
        if (!IsAllowed || Abandon || Score <= 0) { return 0; }
        if (Kind == ResponseTaskKind.Treatment && Score <= 15 &&
            objectiveManager.Objectives.Any(o => !o.Abandon &&
                (o is AIObjectiveFixLeaks leaks && (leaks.Targets.Count > 0 || leaks.Priority > 0) ||
                 o is AIObjectiveFixLeak && o.Priority > 0))) { return 0; }
        return Score;
    }

    internal void Attach(AIObjective goal)
    {
        subObjectives.Clear();
        AddSubObjective(goal);
        goal.OnSelected();
    }

    internal void Detach()
    {
        // The manager calls OnDeselected before the successor's OnSelected. Clear
        // the outgoing trip now, including cancellations that precede sorting.
        if (CurrentSubObjective != null && !character.Removed && !character.IsDead &&
            !character.IsPlayer && character.AIController is HumanAIController ai)
        {
            ai.PathSteering.ResetPath();
            ai.SteeringManager.Reset();
        }
        subObjectives.Clear();
    }

    public override void OnSelected()
    {
        base.OnSelected();
        tasks.Selection(character, this, true);
    }

    public override void OnDeselected()
    {
        base.OnDeselected();
        CurrentSubObjective?.OnDeselected();
        tasks.Selection(character, this, false);
        Detach();
    }

    protected override void Act(float deltaTime) { } // Starts are committed after native sorting, not inside it.
}
