using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed partial class DebugTelemetry
{
    private readonly Queue<(double Time, string Json)> samples = new();
    private readonly Dictionary<string, double> lastSnapshot = new();
    private readonly Dictionary<string, double> tails = new();
    private readonly Dictionary<Character, double> follow = new();
    private double nextSample, nextReview;
    private int snapshots, sampleBytes;

    private static object InventoryItem(Item item, Character? npc) => new
    {
        item.ID, type = item.Prefab.Identifier.Value, item.Condition, container = item.Container?.ID,
        holder = (item.GetRootInventoryOwner() as Entity)?.ID,
        slot = item.ParentInventory?.FindIndex(item), equipped = npc?.HasEquippedItem(item)
    };

    private object State(Character c, bool full)
    {
        var ai = c.AIController as HumanAIController;
        var manager = ai?.ObjectiveManager;
        var goal = manager?.CurrentObjective;
        var path = ai?.PathSteering?.CurrentPath;
        var hull = c.CurrentHull;
        var body = c.AnimController;
        return new
        {
            actor = Identity(c), worldX = c.WorldPosition.X, worldY = c.WorldPosition.Y,
            localX = c.Position.X, localY = c.Position.Y, submarine = c.Submarine?.ID,
            room = hull?.ID, hull?.WaterPercentage, hull?.OxygenPercentage, hull?.LethalPressure,
            fires = hull?.FireSources.Count, c.InWater, c.IsClimbing, c.IsRagdolled, c.BothHandsDisabled,
            body?.BodyInRest, body?.SimplePhysicsEnabled, body?.OnGround,
            velocityX = body?.MainLimb?.LinearVelocity.X, velocityY = body?.MainLimb?.LinearVelocity.Y,
            c.CharacterHealth?.Vitality, c.CharacterHealth?.MaxVitality, c.Oxygen, c.Stun, c.Bleeding,
            c.IsIncapacitated, c.IsHandcuffed, c.PressureProtection, c.Enabled,
            radiationSickness = c.CharacterHealth?.GetAfflictionStrengthByIdentifier("radiationsickness".ToIdentifier()),
            contamination = RadiationSources.Contamination(c),
            objective = goal?.GetType().Name, priority = goal?.Priority, subObjective = goal?.CurrentSubObjective?.GetType().Name,
            assignments = tasks.AssignmentDetails(c).ToArray(),
            roots = manager?.Objectives.Select(o => new { type = o.Identifier.Value, o.Priority,
                selected = o == goal, targets = (o as ResponseRoot)?.Targets.Select(a => a.Key.Target.ID).ToArray() }).ToArray(),
            order = manager?.CurrentOrder?.GetType().Name, forced = manager?.ForcedOrder?.GetType().Name,
            manager?.WaitTimer, ai?.SortTimer,
            path?.CurrentIndex, path?.Unreachable, nodes = path?.Nodes.Select(p => p.ID).ToArray(),
            waypoints = full ? path?.Nodes.Select(p => new { p.ID, room = p.CurrentHull?.ID,
                x = p.WorldPosition.X, y = p.WorldPosition.Y, ladder = p.Ladders != null,
                gap = p.ConnectedGap?.ID, opening = p.ConnectedGap?.Open, door = p.ConnectedDoor?.Item.ID,
                open = p.ConnectedDoor?.IsOpen }).ToArray() : null,
            selected = c.SelectedItem?.ID, secondary = c.SelectedSecondaryItem?.ID,
            inventory = full ? c.Inventory?.AllItems.Select(i => InventoryItem(i, c)).ToArray() : null,
            limbs = full ? body?.Limbs.Select(l => new { limb = l.type.ToString(), l.body?.PhysEnabled,
                x = l.WorldPosition.X, y = l.WorldPosition.Y }).ToArray() : null
        };
    }

    private object Frame(bool full)
    {
        var jobs = tasks.DebugJobs.ToArray();
        var actors = jobs.SelectMany(j => new[] { j.Npc, j.Target as Character }).OfType<Character>()
            .Concat(tasks.AssignedWorkers)
            .Concat(follow.Keys)
            .Concat(full ? Decisions.Keys.OfType<Character>() : Enumerable.Empty<Character>())
            .Concat(full ? Decisions.Values.SelectMany(d => d.Candidates.Keys) : Enumerable.Empty<Character>())
            .Distinct().Where(c => !c.Removed).ToArray();
        if (full && Diagnostics.Level == LogLevel.Diagnostic)
        {
            foreach (var actor in actors) { follow[actor] = Now + 3; }
        }
        return new { time = Now - start, units = "display units, seconds",
            actors = actors.Select(c => State(c, full)).ToArray(),
            tasks = jobs.Select(j => new { npc = j.Npc.ID, kind = j.Kind.ToString(), j.Step, target = j.Target?.ID,
                taskId = active.GetValueOrDefault(j.Npc).Task, attemptId = active.GetValueOrDefault(j.Npc).Attempt,
                transition = Diagnostics.Level == LogLevel.Diagnostic ? j.Timer?.Snapshot() : null,
                assignmentRemaining = j.Remaining,
                plannedPickups = Diagnostics.Level == LogLevel.Diagnostic
                    ? j.Plan?.Routes.Where(r => r.Travel.Pickup).Select(r => new
                    {
                        target = (r.Travel.Target as Entity)?.ID, x = r.Arrival.X, y = r.Arrival.Y,
                        distance = Microsoft.Xna.Framework.Vector2.Distance(j.Npc.WorldPosition, r.Arrival)
                    }).ToArray() : null,
                resources = j.Resources.OfType<Item>().Where(i => !i.Removed).Select(i => InventoryItem(i, j.Npc)).ToArray(),
                pickupLocations = Diagnostics.Level == LogLevel.Diagnostic
                    ? j.Resources.OfType<Item>().Where(i => !i.Removed).Select(i => Location(j.Npc, i)).ToArray() : null }),
            memory = full ? Learned.Select(k => new { npc = k.Key.Item1.ID, threatId = ThreatId(k.Key.Item2),
                k.Value.Method, age = Now - k.Value.At }).ToArray() : null };
    }

    internal void Tick()
    {
        if (Now >= nextReview)
        {
            nextReview = Now + 1;
            Prune();
            foreach (var key in jobs.Keys.Where(k => k.Item2.Removed).ToArray())
            {
                waiting.Remove(jobs[key]);
                retries.Remove(jobs[key]);
                pending.Remove(key.Item2);
                jobs.Remove(key);
            }
            foreach (var key in plans.Keys.Where(k => k.Item1.Removed || k.Item2.Removed).ToArray()) { plans.Remove(key); }
            foreach (var c in Character.CharacterList) { if (c.IsPlayer) { players.GetOrCreateValue(c); } }
            if (Diagnostics.Level == LogLevel.Diagnostic)
            {
                foreach (var pair in completed.Where(p => Now - p.Value >= 10).ToArray())
                {
                    completed.Remove(pair.Key);
                    if (unresolved.Any(k => k.Entity == pair.Key))
                    {
                        Record("threat.residual", null, pair.Key, new { elapsed = Now - pair.Value }, confidence: "Inferred");
                        Snapshot("unresolved threat after completion");
                    }
                }
                foreach (var pair in waiting.Where(p => Now - p.Value >= 15).ToArray())
                {
                    waiting.Remove(pair.Key);
                    Snapshot("no assignment after 15s", pair.Key);
                }
            }
        }
        if (Diagnostics.Level != LogLevel.Diagnostic || Now < nextSample) { return; }
        nextSample = Now + 0.1;
        while (samples.TryPeek(out var first) && Now - first.Time > 10)
        {
            sampleBytes -= samples.Dequeue().Json.Length * 2;
        }
        foreach (var tail in tails.Where(t => t.Value < Now).ToArray()) { tails.Remove(tail.Key); }
        foreach (var c in follow.Where(p => p.Value < Now || p.Key.Removed).ToArray()) { follow.Remove(c.Key); }
        if (active.Count == 0 && tails.Count == 0) { return; }
        string frame = Json(Frame(false));
        samples.Enqueue((Now, frame));
        sampleBytes += frame.Length * 2;
        while (sampleBytes > 32 * 1024 * 1024) { sampleBytes -= samples.Dequeue().Json.Length * 2; }
        foreach (string file in tails.Keys) { Writer.Append(frame, file); }
    }

    internal void Snapshot(string reason, int? taskId = null)
    {
        string key = $"{taskId}/{reason}";
        if (reason != "manual" && lastSnapshot.TryGetValue(key, out double old) && Now - old < 10) { return; }
        lastSnapshot[key] = Now;
        int snapshotId = ++snapshots;
        string file = $"snapshot_{snapshotId:D4}";
        Record("snapshot", null, null, new { reason, snapshotId }, taskId: taskId);
        Writer.Append(Json(new { snapshotId, reason, taskId, frame = Frame(true) }), file + ".json");
        if (Diagnostics.Level != LogLevel.Diagnostic) { return; }
        file += "_timeline.jsonl";
        foreach (var row in samples) { if (Now - row.Time <= 10) { Writer.Append(row.Json, file); } }
        tails[file] = Now + 3;
    }
}
