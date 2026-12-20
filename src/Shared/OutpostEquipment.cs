using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal static class OutpostEquipment
{
    internal static readonly Identifier Crate = "fuelrodcrate".ToIdentifier();
    internal static readonly Identifier Tongs = "fuelrodtongs".ToIdentifier();
    private static readonly Identifier Suit = "hazmatsuit1".ToIdentifier();
    internal static readonly Identifier PressureSuit = "hazmatsuit2".ToIdentifier();
    private static readonly Identifier Oxygen = "oxygensource".ToIdentifier();
    private static readonly Identifier StockContents = "enhancedreactorai.stockcontents".ToIdentifier();

    internal static bool IsInSubmarine(Item item, Submarine submarine) =>
        item.GetRootInventoryOwner() is Character owner
            ? owner.CurrentHull?.Submarine == submarine
            : (item.RootContainer ?? item).CurrentHull?.Submarine == submarine;

    internal static bool IsSuit(Item item) =>
        item.Prefab.Identifier == Suit || item.Prefab.Identifier == PressureSuit;

    internal static bool IsUsableSuit(Item item) =>
        IsSuit(item) && item.Condition > 0 &&
        item.OwnInventory?.AllItems.Any(tank => tank.HasTag(Oxygen) && tank.Condition > 0) == true;

    internal static IEnumerable<Item> FindSuits(IEnumerable<Item> items, Character npc, ResponseTasks tasks) =>
        items.Where(item => IsUsableSuit(item) && tasks.CanPlan(item, npc))
            .OrderBy(item => item.Prefab.Identifier != Suit)
            .ThenBy(item => Vector2.DistanceSquared(item.WorldPosition, npc.WorldPosition));

    // Run the native interaction
    // only at contact, with a concrete target (never a tag search or a fallback item).
    internal static bool Acquire(Character npc, Item item, bool equip = true, bool wear = false)
    {
        if (npc.AIController is not HumanAIController ai || !CanReachItem(npc, item)) { return false; }
        var get = new AIObjectiveGetItem(npc, item, ai.ObjectiveManager, equip)
        {
            ItemFilter = candidate => candidate == item && IsAvailableTo(candidate, npc),
            Wear = wear, EquipSlotType = wear ? InvSlotType.OuterClothes : null,
            TakeWholeStack = false, StoreUnequipped = false
        };
        get.TryComplete(0);
        return item.GetRootInventoryOwner() == npc && (!equip || npc.HasEquippedItem(item));
    }

    internal static bool IsAvailableTo(Item item, Character npc, bool allowDepleted = false) =>
        AccessRejection(item, npc, allowDepleted) == null;

    internal static string? AccessRejection(Item item, Character npc, bool allowDepleted = false)
    {
        if (item.Removed) { return "removed"; }
        if (!allowDepleted && item.Condition <= 0) { return "broken"; }
        if (item.NonInteractable) { return "non-interactable"; }
        if (item.GetRootInventoryOwner() is Character owner)
        {
            return owner == npc ? null : "other carrier";
        }
        for (Inventory? inventory = item.ParentInventory; inventory?.Owner is Item container;
             inventory = container.ParentInventory)
        {
            if (!container.IsInteractable(npc)) { return "storage inaccessible"; }
            if (container.GetComponent<ItemContainer>()?.Locked == true) { return "storage locked"; }
        }
        return item.IsInteractable(npc) ? null : "item inaccessible";
    }

    internal static bool CanReachItem(Character npc, Item item, bool allowDepleted = false)
    {
        if (item.GetRootInventoryOwner() is Character owner && owner != npc)
        {
            // Rod confiscation uses its own rules, including restrained carriers.
            if (allowDepleted) { return (owner.IsIncapacitated || owner.IsHandcuffed) && npc.CanAccessInventory(owner.Inventory); }
            return false;
        }
        bool available = IsAvailableTo(item, npc, allowDepleted);
        bool? interact = null;
        bool reached = available &&
            (item.GetRootInventoryOwner() == npc || (interact = npc.CanInteractWith(item.RootContainer ?? item)).Value);
        DebugTelemetry.Reach(npc, item, available, interact, reached);
        return reached;
    }

    internal static bool CanApproach(Character npc, Item item)
    {
        var target = RadiationRoutePlanner.AccessPoint(item);
        if (npc.CurrentHull is not { } from || RadiationRoutePlanner.RoomOf(target) is not { } to ||
            from.Submarine != to.Submarine || npc.AIController is not HumanAIController ai ||
            ai.UnreachableHulls.Contains(to) || ai.UnsafeHulls.Contains(to) && from != to)
        {
            DebugTelemetry.RouteCheck(npc, item, "room or worker excluded", false);
            return false;
        }
        return true;
    }

    internal static bool HasSuit(Character npc) =>
        npc.Inventory?.AllItems.Any(item => IsUsableSuit(item) && npc.HasEquippedItem(item)) == true;

    internal static void Stock(IEnumerable<Item> candidates, Submarine outpost)
    {
        // Stock is optional. A malformed inventory must not interrupt the rest
        // of the outpost update, even if it fails while collecting the snapshot.
        try
        {
            var items = candidates.Where(item => !item.Removed && IsInSubmarine(item, outpost)).ToArray();
            QueueStock(items, outpost);
        }
        catch (System.Exception error) { StockFailure(outpost, "queue", error); }
    }

    private static void StockFailure(Submarine outpost, string stage, System.Exception error)
    {
        if (!Diagnostics.Enabled) { return; }
        Diagnostics.Guard(() => DebugTelemetry.Current?.Record("outpost.stockFailed", null, outpost,
            new { stage, type = error.GetType().Name }));
    }

    // Only called for our new station supplies, never on a general inventory
    // change. Recheck the destination because the spawn queue runs later.
    private static void MarkStock(Submarine outpost, Item? item, Entity? owner)
    {
        try
        {
            if (item == null || item.Removed || outpost.Removed || !outpost.Info.IsOutpost ||
                Level.Loaded?.StartOutpost != outpost || Level.IsLoadedTeam1Outpost ||
                owner is { Removed: true } || item.ParentInventory?.Owner != owner ||
                item.GetRootInventoryOwner() is Character { IsOnPlayerTeam: true } ||
                !IsInSubmarine(item, outpost)) { return; }

            // Match native outpost issue and AutoItemPlacer. The prefab's
            // AllowStealingAlways exception is applied by Item.AllowStealing.
            item.SpawnedInNonPlayerOutpostOrSubmarine = true;
            item.AllowStealing = outpost.Info.OutpostGenerationParams?.AllowStealing == true ||
                owner is Item parent && (parent.AllowStealing || parent.Prefab.AllowStealingContainedItems);
            if (Diagnostics.Detailed)
            {
                Diagnostics.Guard(() => DebugTelemetry.Current?.Record("outpost.ownership", null, item,
                    new { owner = owner?.ID, item.AllowStealing, item.Illegitimate }));
            }

            if (item.GetComponent<ItemContainer>() is not { } container) { return; }
            foreach (var child in container.Inventory.AllItems) { MarkStock(outpost, child, item); }

            // ER suits queue their oxygen tank separately during construction.
            // Observe only that initial insertion in this same spawner pass.
            if (!IsSuit(item) || Entity.Spawner?.IsInSpawnQueue(info =>
                info is EntitySpawner.ItemSpawnInfo queued && queued.Inventory == container.Inventory) != true) { return; }
            double spawnedAt = Timing.TotalTimeUnpaused;
            container.OnContainedItemsChanged.Register(StockContents, changed =>
            {
                try
                {
                    changed.OnContainedItemsChanged.Deregister(StockContents);
                    if (Timing.TotalTimeUnpaused != spawnedAt) { return; }
                    var tank = changed.Inventory.AllItems.FirstOrDefault(i => i.HasTag(Oxygen));
                    MarkStock(outpost, tank, item);
                }
                catch (System.Exception error) { StockFailure(outpost, "contents", error); }
            });
        }
        catch (System.Exception error) { StockFailure(outpost, "placement", error); }
    }

    private static void QueueStock(IReadOnlyList<Item> items, Submarine outpost)
    {
        if (Entity.Spawner is not { } spawner) { return; }
        var storage = items.Where(item => item.ParentInventory == null && item.OwnInventory != null &&
            item.Condition > 0 && !item.NonInteractable &&
            item.GetComponent<ItemContainer>()?.Locked == false)
            .Where(item => StoragePriority(item) > 0)
            .OrderByDescending(StoragePriority)
            .ToArray();
        var reservedSlots = new Dictionary<(Inventory, int), (ItemPrefab Prefab, int Count)>();
        const int target = 3;
        int suits = items.Count(item => IsUsableSuit(item) && !PlayerOwned(item));
        int tongs = items.Count(item => item.Prefab.Identifier == Tongs && item.Condition > 0 && !PlayerOwned(item));
        int counters = storage.Sum(cabinet => cabinet.OwnInventory.AllItems.Count(GeigerCounter.IsCharged));
        // Give each kind a chance before taking shared slots for spares.
        StockRound(1);
        AddIfMissing(Crate, item => item.Prefab.Identifier == Crate && item.Condition > 0);
        AddIfMissing(Decontamination.SprayerId, item => Decontamination.IsSprayer(item) && IsSharedSupply(item));
        AddIfMissing(Decontamination.TankId, item => Decontamination.IsChargedTank(item) && IsSharedSupply(item) &&
            (item.ParentInventory?.Owner is not Item holder || holder.Prefab.Identifier != Decontamination.ShowerId));
        for (int round = 2; round <= target; round++) { StockRound(round); }

        if (ItemPrefab.Prefabs.TryGet(GeigerCounter.Id, out var counter))
        {
            var residents = outpost.Info.GetOutpostNPCs().ToHashSet();
            foreach (var npc in Character.CharacterList.Where(npc => OutpostResponse.IsStaff(npc, outpost, residents) &&
                (npc.HasJob("engineer") || GeigerCounter.IsSecurity(npc))))
            {
                if (npc.Inventory.AllItems.Any(item => item.Prefab.Identifier == GeigerCounter.Id)) { continue; }
                int slot = GeigerCounter.FreeSlot(npc.Inventory, counter);
                if (slot >= 0)
                {
                    spawner.AddItemToSpawnQueue(counter, npc.Inventory, spawnIfInventoryFull: false, ignoreLimbSlots: true,
                        onSpawned: item => MarkStock(outpost, item, npc));
                }
            }
        }

        static bool PlayerOwned(Item item) => item.GetRootInventoryOwner() is Character { IsOnPlayerTeam: true };

        void StockRound(int round)
        {
            TopUp(Suit, suits, round);
            TopUp(Tongs, tongs, round);
            TopUp(GeigerCounter.Id, counters, round);
        }

        void TopUp(Identifier id, int existing, int round)
        {
            // Each existing item already covers one round. Queue individual
            // items, not a batch that requires all remaining slots at once.
            if (existing >= round) { return; }
            bool available = ItemPrefab.Prefabs.TryGet(id, out var prefab);
            bool queued = available && TryStockCabinet(prefab!);
            if (Diagnostics.Enabled)
            {
                Diagnostics.Guard(() => DebugTelemetry.Current?.Record("outpost.stock", null, outpost,
                    new { item = id.Value, existing, round, result = queued ? "queued" : available ? "no slot" : "missing prefab" }));
            }
        }

        void AddIfMissing(Identifier id, System.Func<Item, bool> matches)
        {
            if (items.Any(item => !PlayerOwned(item) && matches(item)) || !ItemPrefab.Prefabs.TryGet(id, out var prefab))
            {
                return;
            }
            if (TryStockCabinet(prefab)) { return; }

            // The crate does not fit ordinary cabinets. Use a dry room with station storage
            // when a suitable shelf is unavailable.
            if (id == Crate && storage.FirstOrDefault(item => item.CurrentHull is
                { WaterPercentage: < 5, LethalPressure: <= 0 } hull && hull.Submarine == outpost)
                ?.CurrentHull is { } room)
            {
                var position = new Vector2(room.WorldPosition.X, room.WorldRect.Y - room.WorldRect.Height + 40);
                spawner.AddItemToSpawnQueue(prefab, position, onSpawned: item => MarkStock(outpost, item, null));
            }
        }

        static bool IsSharedSupply(Item item)
        {
            if (item.NonInteractable || item.GetRootInventoryOwner() is Character) { return false; }
            for (Inventory? inventory = item.ParentInventory; inventory?.Owner is Item container;
                 inventory = container.ParentInventory)
            {
                if (container.Removed || container.NonInteractable ||
                    container.GetComponent<ItemContainer>() is not { Locked: false }) { return false; }
            }
            return true;
        }

        bool TryStockCabinet(ItemPrefab prefab)
        {
            foreach (Item cabinet in storage)
            {
                var inventory = cabinet.OwnInventory;
                if (cabinet.Removed || inventory == null) { continue; }
                // Match the native choice: top up a compatible stack before
                // opening an empty slot. Queued items aren't in the inventory yet.
                int slot = -1;
                for (int index = 0; index < inventory.Capacity; index++)
                {
                    var reserved = reservedSlots.GetValueOrDefault((inventory, index));
                    if (reserved.Count > 0 && reserved.Prefab != prefab) { continue; }
                    if (inventory.HowManyCanBePut(prefab, index, condition: prefab.Health) <= reserved.Count) { continue; }
                    if (reserved.Count > 0 || inventory.GetItemAt(index) != null)
                    {
                        slot = index;
                        break;
                    }
                    if (slot < 0) { slot = index; }
                }
                if (slot < 0) { continue; }
                reservedSlots[(inventory, slot)] = (prefab, reservedSlots.GetValueOrDefault((inventory, slot)).Count + 1);
                spawner.AddItemToSpawnQueue(prefab, inventory, spawnIfInventoryFull: false,
                    onSpawned: item => MarkStock(outpost, item, cabinet));
                return true;
            }
            return false;
        }
    }

    internal static int StoragePriority(Item item)
    {
        if (item.HasTag("reactorcab".ToIdentifier()) || item.HasTag("engcab".ToIdentifier())) { return 3; }
        if (item.HasTag("fuelcratecontainer".ToIdentifier()) || item.HasTag("ammoboxcontainer".ToIdentifier())) { return 2; }
        return !item.HasTag("securecontainer".ToIdentifier()) &&
            (item.HasTag("locker".ToIdentifier()) || item.HasTag("suppliescontainer".ToIdentifier())) ? 1 : 0;
    }
}
