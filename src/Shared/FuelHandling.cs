using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace EnhancedReactorAI;

// Only an actual operator request can expose an installed rod to the cleanup worker.
internal sealed class FuelRequest(Item source, Item rod, Character worker, AIObjectiveOperateItem order, bool refuel)
{
    private readonly int slot = source.OwnInventory.FindIndex(rod);
    internal Item Source => source;
    internal Item Rod => rod;
    internal Character Worker => worker;
    internal bool Refuel => refuel;
    internal bool Valid => !source.Removed && !rod.Removed && !worker.Removed && !worker.IsDead && worker.IsBot && !worker.IsPlayer &&
        !order.Abandon && worker.AIController is HumanAIController ai &&
        (ai.ObjectiveManager.CurrentObjective == order || ai.ObjectiveManager.Objectives.Contains(order) ||
            ai.ObjectiveManager.IsOrder(order)) &&
        source.CurrentHull?.Submarine == worker.CurrentHull?.Submarine && rod.Condition <= 0 &&
        rod.ParentInventory == source.OwnInventory && source.OwnInventory.FindIndex(rod) == slot &&
        (!refuel || source.OwnInventory.IsFull());

    internal void Warn(string reason) => FuelHandling.Warn(worker, source, refuel, reason);
}

internal sealed class FuelHandling(CleanupAssignments cleanup)
{
    private readonly Dictionary<Item, FuelRequest> pending = new();
    private readonly Dictionary<Item, double> hotSince = new();
    private readonly Dictionary<(Character, Item, string), double> nextWarning = new();
    private double nextUpdate;

    internal void Request(Reactor reactor, Character npc, bool refuel)
    {
        var source = reactor.Item;
        if (npc.AIController is not HumanAIController ai ||
            ai.ObjectiveManager.CurrentObjective is not AIObjectiveOperateItem order ||
            order.Component?.Item != source || source.OwnInventory == null) { return; }
        if (pending.TryGetValue(source, out var existing) && existing.Valid && (!refuel || existing.Refuel)) { return; }
        var rod = source.OwnInventory.AllItems.FirstOrDefault(i => i.Condition <= 0 && ExposedRod.IsRod(i));
        if (rod == null)
        {
            if (refuel) { Warn(npc, source, true, "full"); }
            return;
        }
        pending[source] = new FuelRequest(source, rod, npc, order, refuel);
        if (Diagnostics.Enabled)
        {
            try { DebugTelemetry.Current?.Record("reactor.unload", npc, rod, new { reactor = source.ID, refuel }); }
            catch (Exception e) { Diagnostics.Fault(e); }
        }
    }

    internal void CheckHeat(Reactor reactor, Character worker)
    {
        if (!reactor.TemperatureCritical) { hotSince.Remove(reactor.Item); return; }
        double now = Timing.TotalTimeUnpaused;
        if (hotSince.TryAdd(reactor.Item, now) || now - hotSince[reactor.Item] < 3) { return; }
        Warn(worker, reactor.Item, false, "overheat");
    }

    internal static void Warn(Character npc, Item source, bool refuel, string reason)
    {
        var service = RadiationHooks.Fuel;
        var key = (npc, source, reason);
        double now = Timing.TotalTimeUnpaused;
        if (service == null || service.nextWarning.GetValueOrDefault(key) > now) { return; }
        string id = "enhancedreactorai.reactor." + reason;
        if (!NpcSpeechLimiter.Allow(npc, id)) { return; }
        service.nextWarning[key] = now + 20;
        string message = TextManager.Get(id).Value;
        if (refuel) { message += " " + TextManager.Get("enhancedreactorai.reactor.refuel").Value; }
        npc.Speak(message, identifier: id.ToIdentifier(), minDurationBetweenSimilar: 20);
        if (Diagnostics.Enabled)
        {
            try { DebugTelemetry.Current?.Record("reactor.warning", npc, source, new { reason, refuel }); }
            catch (Exception e) { Diagnostics.Fault(e); }
        }
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        if (now < nextUpdate || pending.Count == 0) { return; }
        nextUpdate = now + 1;
        foreach (var (source, request) in pending.ToArray())
        {
            if (!request.Valid || source.CurrentHull?.Submarine is not { } sub) { pending.Remove(source); continue; }
            if (!cleanup.IsAssigned(request.Rod))
            {
                cleanup.Assign(request.Rod, sub, new[] { request.Worker }, now, sub.Info.IsOutpost, request);
            }
        }
    }

    internal void Reset()
    {
        pending.Clear();
        hotSince.Clear();
        nextWarning.Clear();
        nextUpdate = 0;
    }
}

// Both native excess-fuel and empty-rod branches use this local function. Patch
// only that function, not Item.Drop or the rest of the temperature controller.
[HarmonyPatch]
internal static class OperatorFuelDrop
{
    private static FieldInfo reactorField = null!;

    [HarmonyTargetMethod]
    private static MethodBase Target()
    {
        var method = typeof(ReactorBase).GetNestedTypes(BindingFlags.NonPublic)
            .SelectMany(AccessTools.GetDeclaredMethods)
            .Single(m => m.Name.StartsWith("<CrewAIOperate>g__DropFuel|", StringComparison.Ordinal) &&
                m.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(float), typeof(float) }));
        reactorField = AccessTools.GetDeclaredFields(method.DeclaringType).Single(f => f.FieldType == typeof(ReactorBase));
        return method;
    }

    [HarmonyPrefix]
    private static bool Drop(object __instance, Character ___character, float __0)
    {
        if (RadiationHooks.For(___character, false) == null ||
            reactorField.GetValue(__instance) is not Reactor reactor) { return true; }
        if (__0 == 0) { RadiationHooks.Fuel?.Request(reactor, ___character, false); }
        return false;
    }
}

[HarmonyPatch]
internal static class FuelOrders
{
    [HarmonyPostfix, HarmonyPatch(typeof(ReactorBase), nameof(ReactorBase.CrewAIOperate))]
    private static void Heat(ReactorBase __instance, Character __1)
    {
        if (__instance is Reactor reactor && RadiationHooks.For(__1, false) != null)
        {
            RadiationHooks.Fuel?.CheckHeat(reactor, __1);
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(AIObjectiveContainItem), "Act")]
    private static bool Load(AIObjectiveContainItem __instance, ItemContainer ___container)
    {
        if (___container?.Item.GetComponent<Reactor>() is not { } reactor || ___container.Inventory != reactor.Item.OwnInventory ||
            RadiationHooks.For(__instance.character, false) == null) { return true; }
        // Never let a refuelling trip silently clear other slots.
        __instance.RemoveEmpty = __instance.RemoveExisting = __instance.RemoveExistingWhenNecessary = false;
        if (!___container.Inventory.IsFull()) { return true; }
        if (__instance.objectiveManager.CurrentObjective is AIObjectiveOperateItem op && op.Component?.Item == reactor.Item)
        {
            RadiationHooks.Fuel?.Request(reactor, __instance.character, true);
            return false;
        }
        __instance.Abandon = true;
        return false;
    }

    internal static bool Protected(Item item) => ExposedRod.IsRod(item) &&
        (!ExposedRod.IsNew(item) || item.Container?.GetComponent<Reactor>() != null);

    // A tag-based fetch can find and take an installed rod within a single Act.
    [HarmonyPostfix, HarmonyPatch(typeof(AIObjectiveGetItem), "CheckItem")]
    private static void FilterFetch(AIObjectiveGetItem __instance, Item __0, ref bool __result)
    {
        if (__result && ExposedRod.IsRod(__0) && __0.Container?.GetComponent<Reactor>() != null &&
            RadiationHooks.For(__instance.character, false) != null) { __result = false; }
    }

    private static bool LeaveInPlace(Item item) => Protected(item) ||
        item.Prefab.Identifier == OutpostEquipment.Crate && item.ParentInventory == null &&
        ExposedRod.IsShielding(item) && item.CurrentHull is { } room &&
        Powered.PoweredList.Any(c => c is Reactor && !c.Item.Removed && c.Item.ParentInventory == null && c.Item.CurrentHull == room);

    [HarmonyPostfix, HarmonyPatch(typeof(AIObjectiveCleanupItems), "IsValidTarget", new[] { typeof(Item) })]
    private static void Cleanup(AIObjectiveCleanupItems __instance, Item __0, ref bool __result)
    {
        if (__result && LeaveInPlace(__0) && RadiationHooks.For(__instance.character, false) != null) { __result = false; }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(AIObjectiveDeconstructItems), "IsValidTarget", new[] { typeof(Item) })]
    private static void Deconstruct(AIObjectiveDeconstructItems __instance, Item __0, ref bool __result) =>
        SortRod(__instance, __0, ref __result);

    [HarmonyPostfix, HarmonyPatch(typeof(AIObjectiveLoadItem), "IsValidContainable")]
    private static void SortRod(AIObjective __instance, Item __0, ref bool __result)
    {
        if (__result && Protected(__0) && RadiationHooks.For(__instance.character, false) != null) { __result = false; }
    }

    // The native containment child can be reset when the operator unloads.
    // Don't let a stale automatic stow trip put the replacement into the
    // just-closed crate before the next native refuelling action.
    private static bool StowingReplacement(AIObjectiveMoveItem move) =>
        ExposedRod.IsNew(move.TargetItem) && move.TargetItem.GetRootInventoryOwner() == move.character &&
        move.objectiveManager.CurrentObjective is AIObjectiveOperateItem { Component: Reactor reactor } &&
        move.TargetContainer?.Item != reactor.Item && !reactor.Item.OwnInventory.AllItems.Any(ExposedRod.HasFuel);

    // A rod may activate after the native loop has already picked a target.
    internal static bool Blocked(AIObjective objective)
    {
        bool reject = objective switch
        {
            AIObjectiveCleanupItem cleanup => LeaveInPlace(cleanup.item),
            AIObjectiveDeconstructItem dismantle => Protected(dismantle.Item),
            AIObjectiveMoveItem move when move.TargetItem != null => Protected(move.TargetItem) || StowingReplacement(move),
            AIObjectiveGetItem get when get.TargetItem != null => get.TargetItem.Container?.GetComponent<Reactor>() != null &&
                ExposedRod.IsRod(get.TargetItem),
            _ => false
        };
        if (!reject || RadiationHooks.For(objective.character, false) == null) { return false; }
        if (objective is AIObjectiveMoveItem transfer) { transfer.DropIfFails = false; }
        objective.Abandon = true;
        return true;
    }
}
