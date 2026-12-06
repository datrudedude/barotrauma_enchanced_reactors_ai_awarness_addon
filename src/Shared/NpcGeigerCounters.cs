using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class NpcGeigerCounters(IndirectRadiationResponse radiation, RadiationThreats threats, CleanupAssignments cleanup)
{
    private const double SearchInterval = 5;
    private const double SearchTimeout = 12;
    private readonly GeigerSuspicion suspicion = new();
    private readonly Dictionary<Character, CounterUse> users = new();
    private readonly Dictionary<Character, Pickup> pickups = new();
    private readonly Dictionary<Character, double> retryPickupAt = new();
    private double nextUpdate;
    private double nextSearch;

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        if (now < nextUpdate || !radiation.SupportsCounters) { return; }
        nextUpdate = now + 1;

        var station = Level.Loaded?.StartOutpost;
        var residents = station?.Info.GetOutpostNPCs().ToHashSet();
        var eligible = Character.CharacterList.Where(npc => npc.IsBot && npc.Inventory != null && ResponseEligibility.CanWork(npc) &&
            npc.AIController is HumanAIController && npc.CurrentHull?.Submarine is { Removed: false } sub &&
            (sub == station ? OutpostResponse.IsStaff(npc, sub, residents!) :
                SubmarineRodResponse.IsPlayerSubmarine(sub) && SubmarineRodResponse.CanRespond(npc))).ToHashSet();
        foreach (var (npc, state) in users.ToArray())
        {
            if (eligible.Contains(npc) && CounterInInventory(npc) == state.Counter) { continue; }
            ReleaseSwitch(npc, state);
            users.Remove(npc);
        }
        foreach (var (npc, pickup) in pickups.ToArray())
        {
            bool failedTravel = now >= pickup.Expires || pickup.Goal.Abandon && !pickup.Goal.IsCompleted;
            if (!eligible.Contains(npc) || !CanSearch(npc) || !CanCollect(npc, pickup.Item) ||
                failedTravel || GeigerCounter.FreeSlot(npc.Inventory, pickup.Item.Prefab) < 0)
            {
                if (failedTravel) { retryPickupAt[npc] = now + SearchTimeout; }
                StopPickup(npc);
                continue;
            }
            if (!OutpostEquipment.CanReachItem(npc, pickup.Item)) { continue; }
            int slot = GeigerCounter.FreeSlot(npc.Inventory, pickup.Item.Prefab);
            if (!npc.Inventory.TryPutItem(pickup.Item, slot, allowSwapping: false, allowCombine: false, user: npc))
            {
                retryPickupAt[npc] = now + SearchTimeout;
            }
            StopPickup(npc);
        }

        bool sampled = false;
        Item[]? available = null;
        foreach (var npc in eligible)
        {
            if (CounterInInventory(npc) is { } counter)
            {
                if (!sampled) { suspicion.Sample(); sampled = true; }
                if (!users.TryGetValue(npc, out var state))
                {
                    users.Add(npc, state = new CounterUse(counter, now + Random.Shared.NextDouble() * 45));
                }
                Scan(npc, npc.CurrentHull!, state, now);
                continue;
            }
            if (now < nextSearch || now < retryPickupAt.GetValueOrDefault(npc) || pickups.ContainsKey(npc) || !CanSearch(npc) ||
                !ItemPrefab.Prefabs.TryGet(GeigerCounter.Id, out var prefab) || GeigerCounter.FreeSlot(npc.Inventory, prefab) < 0)
            {
                continue;
            }
            available ??= Item.ItemList.Where(GeigerCounter.IsCharged).ToArray();
            var target = available.Where(item => !pickups.Values.Any(pickup => pickup.Item == item) && CanCollect(npc, item))
                .OrderBy(item => Vector2.DistanceSquared(npc.WorldPosition, (item.RootContainer ?? item).WorldPosition)).FirstOrDefault();
            if (target == null) { continue; }
            var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
            var goal = new AIObjectiveGoTo(target.RootContainer ?? target, npc, manager, getDivingGearIfNeeded: false)
            {
                PriorityGetter = () => 3f,
                AllowGoingOutside = false,
                SpeakIfFails = false
            };
            pickups.Add(npc, new Pickup(target, goal, now + SearchTimeout));
            manager.AddObjective(goal);
            manager.SortObjectives();
        }
        if (now >= nextSearch)
        {
            nextSearch = now + SearchInterval;
            foreach (var npc in retryPickupAt.Keys.Where(npc => npc.Removed || retryPickupAt[npc] <= now).ToArray()) { retryPickupAt.Remove(npc); }
        }
    }

    internal void Reset()
    {
        foreach (var (npc, use) in users) { ReleaseSwitch(npc, use); }
        users.Clear();
        foreach (var npc in pickups.Keys.ToArray()) { StopPickup(npc); }
        retryPickupAt.Clear();
        suspicion.Reset();
        nextUpdate = 0;
        nextSearch = 0;
    }

    private bool CanSearch(Character npc)
    {
        if ((!npc.HasJob("engineer") && !npc.HasJob("medicaldoctor") && !GeigerCounter.IsSecurity(npc)) ||
            CounterInInventory(npc) != null || cleanup.IsResponding(npc) || ThreatAvoidance.HasEmergencyWork(npc)) { return false; }
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        if (manager.CurrentOrder != null) { return false; }
        return manager.CurrentObjective is not { Abandon: false, IsCompleted: false } current || current is AIObjectiveIdle ||
            pickups.GetValueOrDefault(npc)?.Goal == current;
    }

    private bool CanCollect(Character npc, Item item)
    {
        if (!GeigerCounter.IsCharged(item) || item.GetRootInventoryOwner() is Character ||
            !OutpostEquipment.IsAvailableTo(item, npc)) { return false; }
        Item source = item.RootContainer ?? item;
        return (source == item || OutpostEquipment.StoragePriority(source) > 0) && source.CurrentHull is { } room &&
            room.Submarine == npc.CurrentHull?.Submarine && ThreatAvoidance.IsSafeFor(npc, room) &&
            !radiation.IsKnownDanger(npc, room) && !((HumanAIController)npc.AIController).UnreachableHulls.Contains(room);
    }

    private void StopPickup(Character npc)
    {
        if (pickups.Remove(npc, out var pickup)) { pickup.Goal.Abandon = true; }
    }

    private void Scan(Character npc, Hull room, CounterUse use, double now)
    {
        bool known = radiation.HasKnownSourceNearby(npc, room) || threats.Rods.Values.Any(source =>
            source.Carrier != npc && source.Room?.Submarine == room.Submarine && ExposedRod.IsNear(npc, source.Rod) &&
            npc.CanSeeTarget(ExposedRod.GetSource(source.Rod)));
        if (known) { use.KeepOnUntil = now + 6; }
        suspicion.ObserveUrgentCues(npc, use.CurrentCues);
        bool urgent = use.CurrentCues.Any(cue => !use.PreviousCues.Contains(cue));
        (use.CurrentCues, use.PreviousCues) = (use.PreviousCues, use.CurrentCues);

        bool switchedOn = GeigerCounter.IsSwitchedOn(use.Counter);
        if (use.OwnsSwitch && !switchedOn) { use.OwnsSwitch = false; }
        if (use.MeasurementRoom != room || !radiation.IsCounterActive(npc, use.Counter))
        {
            use.MeasurementRoom = room;
            use.MeasurementSince = now;
        }
        if (!known && use.PreviousCues.Count == 0 && now - use.MeasurementSince >= 3 &&
            radiation.WasCounterQuiet(npc, use.Counter, now - 3))
        {
            use.QuietRoom = room;
            use.QuietUntil = now + 15;
        }
        bool cautious = use.PreviousCues.Count != 0 || (use.QuietRoom != room || now >= use.QuietUntil) &&
            suspicion.HasEnvironmentalCue(npc, room);
        if (cautious && !use.Cautious)
        {
            if (use.OwnsSwitch) { use.ScanUntil = Math.Max(use.ScanUntil, use.ScanStarted + 12); }
            else { use.NextScan = Math.Min(use.NextScan, now + Pause(cautious: true)); }
        }
        use.Cautious = cautious;

        if (switchedOn && !use.OwnsSwitch) { return; }
        if (urgent) { use.ScanUntil = Math.Max(use.ScanUntil, now + 12); }
        if (use.OwnsSwitch)
        {
            if (now >= use.KeepOnUntil && now >= use.ScanUntil && GeigerCounter.SetSwitch(use.Counter, false))
            {
                use.OwnsSwitch = false;
                use.NextScan = now + Pause(cautious);
            }
            return;
        }
        if ((urgent || now < use.KeepOnUntil || now >= use.NextScan) && GeigerCounter.SetSwitch(use.Counter, true))
        {
            use.OwnsSwitch = true;
            use.ScanStarted = now;
            use.ScanUntil = now + (cautious ? 12 : 6);
        }
    }

    private static double Pause(bool cautious) => cautious ? Random.Shared.Next(20, 36) : Random.Shared.Next(45, 76);

    private static Item? CounterInInventory(Character npc) =>
        npc.Inventory.AllItems.FirstOrDefault(item => item.ParentInventory == npc.Inventory && GeigerCounter.IsCharged(item));

    private static void ReleaseSwitch(Character npc, CounterUse use)
    {
        if (use.OwnsSwitch && !use.Counter.Removed &&
            (use.Counter.GetRootInventoryOwner() is not Character owner || owner == npc))
        {
            GeigerCounter.SetSwitch(use.Counter, false);
        }
    }

    private sealed record Pickup(Item Item, AIObjectiveGoTo Goal, double Expires);

    private sealed class CounterUse(Item counter, double nextScan)
    {
        internal Item Counter { get; } = counter;
        internal double NextScan = nextScan;
        internal double ScanStarted;
        internal double ScanUntil;
        internal double KeepOnUntil;
        internal bool OwnsSwitch;
        internal bool Cautious;
        internal Hull? MeasurementRoom;
        internal double MeasurementSince;
        internal Hull? QuietRoom;
        internal double QuietUntil;
        internal HashSet<Entity> CurrentCues = new();
        internal HashSet<Entity> PreviousCues = new();
    }
}
