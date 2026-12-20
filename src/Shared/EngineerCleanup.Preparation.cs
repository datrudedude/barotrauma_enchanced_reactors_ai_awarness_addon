using System;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedReactorAI;

internal sealed partial class EngineerCleanup
{
    internal FuelRequest? PendingUnload { get; set; }
    private Item? fetching;
    private bool triedSuit, triedTongs;

    // A failed optional detour must not cancel disposal or disqualify the crate.
    internal bool SkipFailedTool()
    {
        if (fetching is not { } tool || Protection == null) { return false; }
        if (OutpostEquipment.IsSuit(tool)) { triedSuit = true; }
        else { triedTongs = true; }
        Protection.Tasks.ReleaseItem(this, tool);
        fetching = null;
        DebugStep = "Optional equipment unreachable";
        return true;
    }

    private bool PrepareTool(bool suit, Action<ISpatialEntity> move)
    {
        if (Protection == null || (suit ? triedSuit : triedTongs)) { return true; }
        var tasks = Protection.Tasks;
        if (fetching == null)
        {
            Item? target = suit ? tasks.Radiation.UnloadSuit(engineer, Rod) :
                Item.ItemList.Where(item => item.Prefab.Identifier == OutpostEquipment.Tongs &&
                    item.OwnInventory?.CanBePut(Rod) == true && tasks.CanPlan(item, engineer) &&
                    !tasks.IsReservedForOther(item, engineer) && OutpostEquipment.CanApproach(engineer, item))
                    .OrderByDescending(item => item.GetRootInventoryOwner() == engineer)
                    .ThenBy(item => Microsoft.Xna.Framework.Vector2.DistanceSquared(engineer.WorldPosition,
                        RadiationRoutePlanner.AccessPoint(item).WorldPosition)).FirstOrDefault();
            if (target != null && tasks.Reserve(engineer, this, target)) { fetching = target; }
        }
        if (fetching is { } tool)
        {
            DebugStep = suit ? "Get protection for unloading" : "Get tongs for unloading";
            if (OutpostEquipment.IsAvailableTo(tool, engineer) && OutpostEquipment.CanApproach(engineer, tool))
            {
                if (!OutpostEquipment.CanReachItem(engineer, tool))
                {
                    move(RadiationRoutePlanner.AccessPoint(tool));
                    return false;
                }
                if (suit)
                {
                    if (engineer.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes) == null &&
                        !engineer.InWater) { Protection.Equip(engineer, tool); }
                }
                else if (tool.OwnInventory?.CanBePut(Rod) == true && tasks.EquipForJob(engineer, tool, destination))
                {
                    tongs = tool;
                }
                if (Diagnostics.Enabled)
                {
                    try { DebugTelemetry.Received(engineer, tool, suit ? "suit" : "tongs", engineer.HasEquippedItem(tool)); }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
            }
            if (tool != tongs) { tasks.ReleaseItem(this, tool); }
            fetching = null;
        }
        if (suit) { triedSuit = true; }
        else { triedTongs = true; }
        return true;
    }

    private bool AllowExtraction(bool withTongs)
    {
        if (PendingUnload is not { } request) { return true; }
        string? refusal = !request.Valid || !engineer.CanInteractWith(request.Source) ||
            !engineer.CanAccessInventory(request.Source.OwnInventory) ||
            request.Source.CurrentHull is not { FireSources.Count: 0 } ? "access" :
            !CanUseChoice || crate != null && !crate.Inventory.CanBePut(Rod) ? "storage" :
            Protection?.Tasks.Radiation.CanExtract(engineer, Rod, withTongs) != true ? "risk" : null;
        if (refusal == null) { return true; }
        request.Warn(refusal);
        MarkFailed();
        return false;
    }

    private static Item? SpareRod(Inventory inventory) =>
        inventory.AllItems.FirstOrDefault(item => ExposedRod.IsNew(item) &&
            inventory.GetItemsAt(inventory.FindIndex(item)).Count() == 1);

    private bool MakeSpace(double now, Item box, ItemContainer container, Action<ISpatialEntity> move, Action stop)
    {
        if (crateOpenUntil is { } deadline && now >= deadline) { return FailCrate(); }
        if (!engineer.CanInteractWith(box))
        {
            move(box);
            return true;
        }
        return LoadCrate(now, box, container, stop, freeingSlot: true);
    }
}
