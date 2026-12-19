#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class DebugSnapshot
{
    internal sealed record Bot(Character Npc, HumanAIController AI, string[] Objectives, string[] Roots, string Order,
        DebugJob? Job, RadiationThreat[] Known, double Risk, string Equipment)
    {
        internal readonly Dictionary<WayPoint, RadiationRoutePlanner.Danger> Nodes = new();
        internal WayPoint? Current, Refuge;
    }

    internal sealed record Marker(ThreatKey Key, RadiationThreat? Detection, float Radius,
        bool Physical, bool Cleared, Bot[] Witnesses)
    {
        internal Vector2? Position => Physical && Key.Entity is { Removed: false } entity
            ? RadiationSources.Locate(entity).Position : Detection?.Place?.WorldPosition;
        internal string State => Cleared ? "Resolved" : Key.Entity == null ? "Signal" :
            Detection == null ? "Undetected" : Physical ? "Detected" : "Last known";
        internal string Title => Key.Entity == null ? $"Signal in {Key.Site?.DisplayName.Value}" : DebugTelemetry.Name(Key.Entity);
        internal Color Tint => Cleared ? Color.LightGreen : Key.Entity == null ? Color.Yellow :
            Detection == null ? Color.LightGray : Detection.Value.Level >= RadiationLevel.High ? Color.Salmon : Color.Orange;
    }

    internal readonly Bot[] Bots;
    internal readonly Marker[] Markers;
    internal readonly DebugJob[] Jobs;
    internal readonly EngineerCleanup[] Confirming;

    internal DebugSnapshot(ResponseTasks tasks, IndirectRadiationResponse radiation, DebugTelemetry trace, CleanupAssignments cleanup,
        bool paths, Character? preview)
    {
        trace.Prune();
        Confirming = cleanup.DebugConfirming.ToArray();
        Jobs = tasks.DebugJobs.ToArray();
        var bots = new List<Bot>();
        var nodes = new RadiationNodeField(tasks.Radiation.Nodes);
        foreach (var npc in Character.CharacterList)
        {
            if (!npc.IsBot || npc.Removed || npc.IsDead || npc.AIController is not HumanAIController ai) { continue; }
            var manager = ai.ObjectiveManager;
            var chain = new List<string>();
            var seen = new HashSet<AIObjective>();
            for (var goal = manager.CurrentObjective; goal != null && seen.Add(goal); goal = goal.CurrentSubObjective)
            {
                chain.Add($"{ShortName(goal)} {goal.Priority:F1}");
            }
            var order = manager.CurrentOrder is { } current ? ShortName(current) : "none";
            var equipment = string.Join(", ", npc.Inventory.AllItems.Where(item => npc.HasEquippedItem(item))
                .Select(item => item.Prefab.Identifier.Value));
            var roots = manager.Objectives.Where(o => o is ResponseRoot || o.Priority > 0)
                .Select(o => $"{ShortName(o)} {o.Priority:F1}").ToArray();
            var bot = new Bot(npc, ai, chain.ToArray(), roots, order, Jobs.FirstOrDefault(j => j.Npc == npc),
                radiation.PlanningKnowledge(npc, null), RadiationRoutePlanner.DebugRisk(npc), equipment);
            bots.Add(bot);
            if (npc != preview && (!paths || bot.Known.Length == 0)) { continue; }
            var field = new RadiationRoutePlanner.Field(npc, bot.Known, nodes, bot.Risk);
            if (npc == preview && npc.CurrentHull is { } room)
            {
                bot.Current = nodes.Nearest(room, npc.WorldPosition);
                bot.Refuge = (ResponseObjectives.Executor(manager) as ThreatAvoidanceMovement)?.Plan?.Anchor;
                foreach (var node in WayPoint.WayPointList)
                {
                    if (node.CurrentHull?.Submarine == room.Submarine && RadiationNodeField.Usable(node))
                    {
                        bot.Nodes[node] = field.At(node);
                    }
                }
            }
            else if (paths && ai.PathSteering?.CurrentPath is { } path)
            {
                foreach (var node in path.Nodes.Skip(Math.Max(0, path.CurrentIndex)))
                {
                    if (!node.Removed) { bot.Nodes[node] = field.At(node); }
                }
            }
        }
        Bots = bots.ToArray();

        // RadiationThreats.Rods also performs housekeeping. Never force a gameplay sample here.
        var rods = Item.ItemList.Where(ExposedRod.IsExposed).ToDictionary(item => item, ExposedRod.Capture);
        var sources = RadiationSources.Capture(rods, recordLeaks: false).GroupBy(source => new ThreatKey(
            source.IsRod ? RadiationThreatKind.ExposedRod : RadiationThreatKind.GeigerDetected, source.Entity))
            .ToDictionary(group => group.Key, group => group.Max(source => source.Range));
        foreach (var npc in Character.CharacterList)
        {
            if (!npc.Removed && !npc.IsDead && RadiationSources.Contamination(npc) >= RadiationSources.AlertDose)
            {
                sources[new(RadiationThreatKind.GeigerDetected, npc)] = RadiationSources.ContaminatedCharacterRange;
            }
        }
        var detected = radiation.DebugThreats.ToDictionary(t => t.Key);
        var markers = new List<Marker>();
        foreach (var key in sources.Keys.Union(detected.Keys).Union(trace.Cleared.Keys))
        {
            bool physical = sources.TryGetValue(key, out float range);
            RadiationThreat? threat = detected.TryGetValue(key, out var observed) ? observed : null;
            bool cleared = !physical && threat == null;
            if (cleared) { threat = trace.Cleared[key].Threat; }
            if (!physical && key.Entity is Character { IsDead: false } && threat?.Level == RadiationLevel.Quiet) { continue; }
            if (!physical && key.Entity is not Character { IsDead: false }) { range = threat?.Profile.Radius ?? 0; }
            markers.Add(new(key, threat, range, physical, cleared,
                Bots.Where(bot => bot.Known.Any(t => t.Key == key)).ToArray()));
        }
        Markers = markers.ToArray();
    }

    private static string ShortName(AIObjective objective) => objective is ResponseRoot root
        ? $"{root.Kind} ({root.Targets.Length})" : objective.GetType().Name.Replace("AIObjective", "");
}
#endif
