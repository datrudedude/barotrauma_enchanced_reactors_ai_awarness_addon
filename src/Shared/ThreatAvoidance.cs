using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal enum AvoidanceMode { Geiger, SubmarineRod, OutpostRod }

internal sealed class ThreatAvoidance
{
    private readonly Dictionary<Character, Task> tasks = new();
    internal Func<Character, Hull, bool>? IsKnownDanger { get; set; }

    internal Task? Get(Character npc, AvoidanceMode mode) =>
        tasks.GetValueOrDefault(npc) is { } task && task.Mode == mode ? task : null;

    internal bool HasTasks(AvoidanceMode mode) => tasks.Values.Any(task => task.Mode == mode);

    internal IEnumerable<Character> Responders(AvoidanceMode mode) =>
        tasks.Where(pair => pair.Value.Mode == mode).Select(pair => pair.Key);

    internal void Move(Character npc, Hull refuge, Hull? sourceRoom, AvoidanceMode mode, double until = double.PositiveInfinity)
    {
        if (tasks.TryGetValue(npc, out var previous))
        {
            if (previous.Mode > mode && !previous.Goal.Abandon && !previous.Goal.IsCompleted) { return; }
            if (previous.Mode == mode && previous.Refuge == refuge && previous.SourceRoom == sourceRoom &&
                !previous.Goal.Abandon && !previous.Goal.IsCompleted && Timing.TotalTimeUnpaused < previous.Until) { return; }
            previous.Goal.Abandon = true;
        }
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var goal = new ThreatAvoidanceMovement(refuge, npc, manager, mode);
        tasks[npc] = new(mode, refuge, sourceRoom, goal, until);
        manager.AddObjective(goal);
        manager.SortObjectives();
    }

    internal void Stop(Character npc, AvoidanceMode mode)
    {
        if (Get(npc, mode) is not { } task) { return; }
        task.Goal.Abandon = true;
        tasks.Remove(npc);
    }

    internal void Reset(AvoidanceMode? mode = null)
    {
        foreach (var (npc, task) in tasks.ToArray())
        {
            if (mode == null || task.Mode == mode) { Stop(npc, task.Mode); }
        }
    }

    internal Hull? FindRefuge(Character npc, Hull room, Func<Hull, bool> exposed,
        bool ignoreClosedGaps = false, bool excludeUnsafeHulls = true, Func<Hull, float>? clearance = null)
    {
        var ai = (HumanAIController)npc.AIController;
        return room.GetConnectedHulls(includingThis: false, ignoreClosedGaps: ignoreClosedGaps)
            .Where(hull => hull.Submarine == room.Submarine && IsSafe(hull) &&
                !ai.UnreachableHulls.Contains(hull) && (!excludeUnsafeHulls || !ai.UnsafeHulls.Contains(hull)) &&
                !exposed(hull) && IsKnownDanger?.Invoke(npc, hull) != true)
            .OrderBy(hull => clearance == null ? 0 : Math.Min(1, clearance(hull)) * -1)
            .ThenBy(hull => Vector2.DistanceSquared(npc.WorldPosition, hull.WorldPosition))
            .FirstOrDefault();
    }

    internal static bool IsSafe(Hull hull) => !hull.Removed && hull.OxygenPercentage > 35 &&
        hull.WaterPercentage < 50 && hull.LethalPressure <= 0 && hull.FireSources.Count == 0;

    internal sealed record Task(AvoidanceMode Mode, Hull Refuge, Hull? SourceRoom, AIObjective Goal, double Until);
}

// Keep a single avoidance objective per NPC and leave vanilla GoTo orders intact.
internal sealed class ThreatAvoidanceMovement : AIObjectiveGoTo
{
    internal AvoidanceMode Mode { get; }

    internal ThreatAvoidanceMovement(Hull refuge, Character npc, AIObjectiveManager manager, AvoidanceMode mode)
        : base(refuge, npc, manager, repeat: true, getDivingGearIfNeeded: false)
    {
        Mode = mode;
        AllowGoingOutside = false;
        SpeakIfFails = false;
        switch (mode)
        {
            case AvoidanceMode.OutpostRod:
                ForceHighestPriority = true;
                break;
            case AvoidanceMode.SubmarineRod:
                PriorityGetter = () => FirefighterPreference.HasFireWork(manager) ? 0f : 2f;
                break;
            case AvoidanceMode.Geiger:
                PriorityGetter = () => 1.5f;
                break;
        }
    }
}
