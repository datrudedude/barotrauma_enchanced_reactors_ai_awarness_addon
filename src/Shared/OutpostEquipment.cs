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
            .OrderBy(item => SupplyTier(item, npc))
            .ThenBy(item => item.Prefab.Identifier != Suit)
            .ThenBy(item => Vector2.DistanceSquared(item.WorldPosition, npc.WorldPosition));

    internal static int SupplyTier(Item? item, Character npc) =>
        item?.GetRootInventoryOwner() is not Character owner || owner == npc ? 0 :
        owner.IsDead || owner.IsUnconscious ? 1 : 2;

    internal static bool WornByLiving(Item item, Character owner) =>
        !owner.IsDead && IsSuit(item) && owner.HasEquippedItem(item, InvSlotType.OuterClothes);

    internal static bool CanShare(Item item, Character owner, Character npc)
    {
        if (owner.Removed || owner.Inventory == null || owner.Inventory.Locked || owner.CurrentHull == null ||
            owner.CurrentHull.Submarine != npc.CurrentHull?.Submarine ||
            !owner.IsDead && (!owner.IsHuman || npc.AIController is not HumanAIController ai ||
                !ai.IsFriendly(owner) || !owner.IsOnFriendlyTeam(npc)) || item.NonInteractable || item.Removed ||
            item.Condition <= 0 || !item.IsInteractable(npc)) { return false; }
        if (IsSuit(item))
        {
            return IsUsableSuit(item) && (!WornByLiving(item, owner) ||
                owner.IsBot && !owner.IsPlayer && !owner.InWater && ThreatAvoidance.IsSafeFor(owner, owner.CurrentHull));
        }
        if (item.Prefab.Identifier == Crate || item.Prefab.Identifier == Tongs)
        {
            return item.OwnInventory != null && !item.OwnInventory.AllItems.Any();
        }
        return Decontamination.IsSprayer(item) || Decontamination.IsChargedTank(item) || GeigerCounter.IsCharged(item);
    }

    internal static bool ContainersAccessible(Item item, Character npc)
    {
        for (var inventory = item.ParentInventory; inventory?.Owner is Item container; inventory = container.ParentInventory)
        {
            if (inventory.Locked || container.Removed || container.NonInteractable ||
                container.GetComponent<ItemContainer>() is not { Locked: false } || !container.IsInteractable(npc))
            {
                return false;
            }
        }
        return true;
    }

    internal static bool IsAvailableTo(Item item, Character npc, bool allowDepleted = false) =>
        CanAccess(item, npc, null, allowDepleted);

    // A worn suit requires the owner's personal threat history, even when unconscious.
    internal static bool CanAccess(Item item, Character npc, ResponseTasks? tasks, bool allowDepleted = false)
    {
        if (item.Removed || !allowDepleted && item.Condition <= 0 || item.NonInteractable) { return false; }
        if (item.GetRootInventoryOwner() is Character owner)
        {
            return owner == npc || (owner.IsDead || owner.IsUnconscious) && CanShare(item, owner, npc) &&
                (!WornByLiving(item, owner) || tasks?.CanSpareSuit(owner) == true) &&
                ContainersAccessible(item, npc);
        }
        for (Inventory? inventory = item.ParentInventory; inventory?.Owner is Item container;
             inventory = container.ParentInventory)
        {
            if (!container.IsInteractable(npc) || container.GetComponent<ItemContainer>()?.Locked == true)
            {
                return false;
            }
        }
        return item.IsInteractable(npc);
    }

    internal static bool CanReachItem(Character npc, Item item, bool allowDepleted = false, ResponseTasks? tasks = null)
    {
        if (item.GetRootInventoryOwner() is Character owner && owner != npc)
        {
            // Rod confiscation uses its own rules, including restrained carriers.
            if (allowDepleted) { return (owner.IsIncapacitated || owner.IsHandcuffed) && npc.CanAccessInventory(owner.Inventory); }
            if (!CanAccess(item, npc, tasks) || !npc.CanAccessInventory(owner.Inventory)) { return false; }
            for (var inventory = item.ParentInventory; inventory?.Owner is Item container; inventory = container.ParentInventory)
            {
                if (!npc.CanAccessInventory(inventory)) { return false; }
            }
            return true;
        }
        bool available = IsAvailableTo(item, npc, allowDepleted);
        bool? interact = null;
        bool reached = available &&
            (item.GetRootInventoryOwner() == npc || (interact = npc.CanInteractWith(item.RootContainer ?? item)).Value);
        DebugTelemetry.Reach(npc, item, available, interact, reached);
        return reached;
    }

    internal static bool HasPickupRoute(Character npc, Item item)
    {
        var target = RadiationRoutePlanner.AccessPoint(item);
        if (npc.CurrentHull is not { } from || RadiationRoutePlanner.RoomOf(target) is not { } to ||
            from.Submarine != to.Submarine || npc.AIController is not HumanAIController ai ||
            ai.UnreachableHulls.Contains(to) || ai.UnsafeHulls.Contains(to) && from != to)
        {
            DebugTelemetry.RouteCheck(npc, item, "room or worker excluded", false);
            return false;
        }
        bool allowed = from == to || !ai.PathSteering.PathFinder.FindPath(npc.SimPosition,
            Submarine.GetRelativeSimPositionFromWorldPosition(target.WorldPosition, from.Submarine, to.Submarine),
            from.Submarine, startHull: from, nodeFilter: node => node.Waypoint.CurrentHull is { } room &&
                room.Submarine == from.Submarine && (room == from || !ai.UnsafeHulls.Contains(room)),
            endNodeFilter: node => node.Waypoint.CurrentHull == to).Unreachable;
        if (Diagnostics.Detailed) { DebugTelemetry.RouteCheck(npc, item, from == to ? "same room" : "path search", allowed); }
        return allowed;
    }

    internal static bool HasSuit(Character npc) =>
        npc.Inventory?.AllItems.Any(item => IsUsableSuit(item) && npc.HasEquippedItem(item)) == true;

    internal static bool EquipNearbySuit(Character npc, IEnumerable<Item> items, ProtectionGear protection, IEnumerable<Item> hazards)
    {
        if (HasSuit(npc)) { return true; }
        var tasks = protection.Tasks;
        foreach (var suit in FindSuits(items, npc, tasks))
        {
            if (tasks.IsReservedForOther(suit, npc)) { continue; }
            if (SupplyTier(suit, npc) == 2 && suit.GetRootInventoryOwner() is Character donor)
            {
                if (donor.CurrentHull != npc.CurrentHull ||
                    Vector2.DistanceSquared(npc.WorldPosition, donor.WorldPosition) > 100 * 100 ||
                    !npc.CanSeeTarget(donor) || !tasks.RequestNearbySuit(npc, suit)) { continue; }
            }
            if (CanReachItem(npc, suit, tasks: tasks)) { return protection.Equip(npc, suit, hazards); }
        }
        return false;
    }

    internal static void Stock(IReadOnlyList<Item> items, Submarine outpost)
    {
        if (Entity.Spawner is not { } spawner) { return; }
        var storage = items.Where(item => item.ParentInventory == null && item.OwnInventory != null &&
            item.Condition > 0 && !item.NonInteractable &&
            item.GetComponent<ItemContainer>()?.Locked == false)
            .Where(item => StoragePriority(item) > 0)
            .OrderByDescending(StoragePriority)
            .ToArray();
        var reservedSlots = new Dictionary<Inventory, HashSet<int>>();
        AddIfMissing(Suit, IsUsableSuit);
        AddIfMissing(Tongs, item => item.Prefab.Identifier == Tongs && item.Condition > 0);
        AddIfMissing(Crate, item => item.Prefab.Identifier == Crate && item.Condition > 0);
        AddIfMissing(Decontamination.SprayerId, item => Decontamination.IsSprayer(item) && IsSharedSupply(item));
        AddIfMissing(Decontamination.TankId, item => Decontamination.IsChargedTank(item) && IsSharedSupply(item) &&
            (item.ParentInventory?.Owner is not Item holder || holder.Prefab.Identifier != Decontamination.ShowerId));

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
                    spawner.AddItemToSpawnQueue(counter, npc.Inventory, spawnIfInventoryFull: false, ignoreLimbSlots: true);
                }
            }

            int supplied = storage.Sum(cabinet => cabinet.OwnInventory.AllItems.Count(GeigerCounter.IsCharged));
            while (supplied < 2 && TryStockCabinet(counter)) { supplied++; }
        }

        void AddIfMissing(Identifier id, System.Func<Item, bool> matches)
        {
            if (items.Any(item => item.GetRootInventoryOwner() is not Character { IsOnPlayerTeam: true } &&
                    matches(item)) || !ItemPrefab.Prefabs.TryGet(id, out var prefab))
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
                spawner.AddItemToSpawnQueue(prefab, position,
                    onSpawned: item => item.SpawnedInNonPlayerOutpostOrSubmarine = !Level.IsLoadedTeam1Outpost);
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
                if (!reservedSlots.TryGetValue(inventory, out var reserved))
                {
                    reservedSlots[inventory] = reserved = new HashSet<int>();
                }
                int slot = Enumerable.Range(0, inventory.Capacity)
                    .FirstOrDefault(index => !reserved.Contains(index) && inventory.GetItemAt(index) == null &&
                        inventory.HowManyCanBePut(prefab, index, condition: null) > 0, -1);
                if (slot < 0) { continue; }
                reserved.Add(slot);
                spawner.AddItemToSpawnQueue(prefab, inventory, spawnIfInventoryFull: false,
                    onSpawned: item =>
                    {
                        if (item.ParentInventory?.Owner == cabinet)
                        {
                            item.SpawnedInNonPlayerOutpostOrSubmarine = !Level.IsLoadedTeam1Outpost;
                        }
                    });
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
