using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

// A single low-priority errand. Unlike an emergency loan it must leave a spare
// aboard, and it must never displace a tool or breathing equipment.
internal sealed class ReactorSupplies(ResponseTasks tasks, IndirectRadiationResponse radiation)
{
    private const string Need = "reactor supply";
    private static readonly bool[] SuitFirst = { true, false };
    private const ResponseTaskKind Kind = ResponseTaskKind.ReactorSupply;
    private readonly Dictionary<Character, (Item Item, PickupTravel Trip)> picking = new();
    private readonly Dictionary<(Character, Item), double> failed = new();
    private double nextUpdate;

    private static bool Operator(Character npc) => npc.AIController is HumanAIController ai &&
        (npc.HasJob("engineer") || ai.ObjectiveManager.CurrentOrders.Any(o =>
            o.Objective is AIObjectiveOperateItem { Component: Reactor, Abandon: false } op && op.Option != "shutdown"));

    private static bool Matches(Item item, bool suit) => !item.Removed && (suit ?
        OutpostEquipment.IsUsableSuit(item) : item.Prefab.Identifier == OutpostEquipment.Tongs &&
            item.Condition > 0 && item.OwnInventory != null && !item.OwnInventory.AllItems.Any());

    private static bool EquippedOrStored(Character npc, bool suit) =>
        npc.Inventory.FindItem(i => suit ? OutpostEquipment.IsSuit(i) : i.Prefab.Identifier == OutpostEquipment.Tongs,
            recursive: true) != null;

    private static Inventory? Storage(Character npc, Item item)
    {
        var bag = npc.Inventory.GetItemInLimbSlot(InvSlotType.Bag)?.OwnInventory;
        return bag != null && npc.CanAccessInventory(bag) && bag.CanBePut(item) ? bag : null;
    }

    private static bool CanWear(Character npc) =>
        !npc.InWater && npc.CurrentHull is { LethalPressure: <= 0 } room &&
        npc.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes) == null &&
        npc.AIController is HumanAIController ai && !ai.NeedsDivingGear(room, out _, ai.ObjectiveManager);

    private bool Available(Character npc, Item item, bool suit) => Matches(item, suit) &&
        item.GetRootInventoryOwner() is not Character &&
        (item.RootContainer == null || OutpostEquipment.StoragePriority(item.RootContainer) > 0) &&
        !tasks.IsReservedForOther(item, npc) && tasks.CanPlan(item, npc) && OutpostEquipment.CanApproach(npc, item);

    private bool Enough(Character npc, Item target, bool suit) => npc.CurrentHull!.Submarine.Info.IsOutpost ||
        Item.ItemList.Any(i => i != target && Available(npc, i, suit));

    private bool Eligible(Character npc) => npc.IsBot && !npc.IsPlayer && npc.CurrentHull != null &&
        ResponseEligibility.CanWork(npc) && Operator(npc) && !radiation.NeedsSelfTreatment(npc) &&
        !tasks.HasKnownThreat(npc) && !ThreatAvoidance.HasEmergencyWork(npc);

    private bool CanTravel(Character npc)
    {
        if (!Eligible(npc)) { return false; }
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        return !ResponseTasks.IsFeasible(manager.CurrentOrder) &&
            (manager.CurrentObjective is null or ResponseRoot { Kind: Kind } ||
             ResponseObjectives.Background(npc, manager, manager.CurrentObjective));
    }

    internal void Search(IEnumerable<Character> crew)
    {
        double now = Timing.TotalTimeUnpaused;
        foreach (var key in failed.Keys.Where(k => failed[k] <= now).ToArray()) { failed.Remove(key); }
        Item[]? gear = null;
        foreach (var npc in crew)
        {
            if (picking.ContainsKey(npc) || !Eligible(npc)) { continue; }
            bool travel = CanTravel(npc);
            if (!travel && ((HumanAIController)npc.AIController).ObjectiveManager.CurrentObjective is not
                AIObjectiveOperateItem { Component: Reactor }) { continue; }
            gear ??= Item.ItemList.Where(i => Matches(i, false) || Matches(i, true)).ToArray();
            foreach (bool suit in SuitFirst)
            {
                if (EquippedOrStored(npc, suit)) { continue; }
                var target = gear.Where(i => !failed.ContainsKey((npc, i)) && Available(npc, i, suit) &&
                        (Storage(npc, i) != null || suit && CanWear(npc)))
                    .OrderBy(i => Vector2.DistanceSquared(npc.WorldPosition, RadiationRoutePlanner.AccessPoint(i).WorldPosition))
                    .FirstOrDefault();
                if (target == null || !Enough(npc, target, suit)) { continue; }
                if (!travel)
                {
                    if (!OutpostEquipment.CanReachItem(npc, target)) { continue; }
                    Collect(npc, target);
                }
                else
                {
                    tasks.Personal(npc, Need, Kind, () => CanTravel(npc) && Available(npc, target, suit) &&
                            !EquippedOrStored(npc, suit), () => Start(npc, target), () => ResponseObjectives.CounterPriority, target);
                }
                break;
            }
        }
    }

    private bool Start(Character npc, Item target)
    {
        bool suit = OutpostEquipment.IsSuit(target);
        if (!CanTravel(npc) || !Available(npc, target, suit) || !Enough(npc, target, suit)) { return false; }
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var trip = new PickupTravel(RadiationRoutePlanner.AccessPoint(target), npc, manager, closer: false)
            { OverridePriority = ResponseObjectives.CounterPriority };
        if (!tasks.Reserve(npc, trip, target)) { return false; }
        if (!tasks.TryStart(npc, Kind, trip, () => Stop(npc, "interrupted")))
        {
            tasks.Release(trip);
            return false;
        }
        picking.Add(npc, (target, trip));
        tasks.Describe(npc, target, "Collect reactor gear");
        ResponseObjectives.Activate(npc, trip);
        return true;
    }

    internal void Update()
    {
        if (picking.Count == 0 || Timing.TotalTimeUnpaused < nextUpdate) { return; }
        nextUpdate = Timing.TotalTimeUnpaused + 0.25;
        foreach (var (npc, (item, trip)) in picking.ToArray())
        {
            if (npc.Removed || !CanTravel(npc) || item.Removed || !Available(npc, item, OutpostEquipment.IsSuit(item)) ||
                trip.Target != RadiationRoutePlanner.AccessPoint(item)) { Stop(npc, "supply changed"); continue; }
            if (tasks.Radiation.GettingProtection(npc)) { continue; }
            if (OutpostEquipment.CanReachItem(npc, item))
            {
                Stop(npc, Collect(npc, item) ? "stored" : "stock or slot unavailable");
            }
            else if (trip.Abandon || trip.IsCompleted)
            {
                failed[(npc, item)] = Timing.TotalTimeUnpaused + 12;
                Stop(npc, "not in reach");
            }
        }
    }

    private bool Collect(Character npc, Item item)
    {
        bool suit = OutpostEquipment.IsSuit(item);
        bool enough = Enough(npc, item, suit);
        var bag = Storage(npc, item);
        bool acquired = false;
        if (enough && !EquippedOrStored(npc, suit) &&
            (item.ParentInventory == null || npc.CanAccessInventory(item.ParentInventory)))
        {
            radiation.InspectInventory(npc, item.ParentInventory);
            acquired = bag != null ? bag.TryPutItem(item, npc) && item.ParentInventory == bag :
                suit && CanWear(npc) && OutpostEquipment.Acquire(npc, item, wear: true);
        }
        if (!acquired) { failed[(npc, item)] = Timing.TotalTimeUnpaused + 12; }
        if (Diagnostics.Enabled)
        {
            try { DebugTelemetry.Current?.Record("reactor.reserve", npc, item,
                new { suit, enough, bag = bag != null, acquired }, response: Kind); }
            catch (Exception e) { Diagnostics.Fault(e); }
        }
        return acquired;
    }

    private void Stop(Character npc, string reason)
    {
        if (!picking.Remove(npc, out var job)) { return; }
        tasks.FinishPersonal(npc, Need);
        tasks.Release(job.Trip);
        tasks.End(npc, job.Trip, reason);
    }

    internal void Reset()
    {
        foreach (var npc in picking.Keys.ToArray()) { Stop(npc, "reset"); }
        failed.Clear();
        nextUpdate = 0;
    }
}
