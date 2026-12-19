using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private static bool NativeFireSelected(Character worker) =>
        ((HumanAIController)worker.AIController).ObjectiveManager.CurrentObjective is AIObjectiveExtinguishFire or AIObjectiveExtinguishFires;

    private sealed class UrgentFire(Character worker, Hull target, AIObjectiveManager manager)
        : AIObjectiveExtinguishFire(worker, target, manager)
    {
        protected override float GetPriority() => 95;
    }

    private void NativeFirePriority(string variant)
    {
        var hull = variant == "station" ? room : GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -50, compartment: hull);
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        // Spawning advances one frame. Do not let native selection reset the
        // loop between capturing the target and checking it after the report.
        var rod = variant is "loose" or "station" or "shielded" ? SpawnItem(RodId, 0, hull) : null;
        var crate = variant == "shielded" ? SpawnItem(CrateId, 0, hull) : null;
        var fire = new FireSource(RoomCenter(hull), hull) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            if (variant == "strong")
            {
                var urgent = new UrgentFire(worker, hull, manager);
                Check(urgent.CalculatePriority() == 95 && urgent.Priority == 95, "A higher fire bid was lowered.");
                return;
            }
            ReportFire(worker, hull);
            var loop = manager.GetObjective<AIObjectiveExtinguishFires>()!;
            loop.Reset();
            Check(loop.CalculatePriority() == 85 && loop.Priority == 85 && loop.Objectives.ContainsKey(hull),
                "The native firefighting loop did not get its floor before a rod report.");
            var child = loop.Objectives[hull];
            if (variant == "zero")
            {
                loop.Targets.Clear();
                loop.Objectives.Clear();
                var existing = child;
                loop.RemoveSubObjective(ref existing);
                Check(loop.CalculatePriority() == 0, "An empty native loop was revived.");
                return;
            }
            if (rod == null) { return; }
            rod.AddTag(Active);
            ReportRodAt(worker, rod, hull, rod.WorldPosition);
            if (crate != null)
            {
                Check(crate.OwnInventory.TryPutItem(rod, null) && crate.HasTag(Shielding), "Could not shield the rod.");
            }
            Check(loop.CalculatePriority() == 85, $"Unexpected {variant} fire priority.");
            Check(loop.Objectives[hull] == child && loop.ReportedTargets.Contains(hull) && !child.Abandon,
                "A native fire target or report was replaced.");
            if (crate == null)
            {
                RunPluginUpdate();
                Check(AssignmentFor(worker, hull) == null && AssignmentFor(worker, rod) == null &&
                    CleanupObjective(worker) == null && rod.ParentInventory == null,
                    "The addon dispatched a firefighter or started pickup in the flames.");
            }
        }
        finally { fire.Remove(); }
    }

    private void FireBeforeCleanup(bool bothBusy)
    {
        var (worker, backup, rod, crate) = ContestedRod();
        RunPluginUpdate();
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var original = AssignmentFor(worker, rod);
        Check(CleanupObjective(worker) != null && manager.CurrentObjective.Priority == 80, "No competing cleanup.");
        var target = NearbyRoom(worker.CurrentHull);
        var fire = new FireSource(RoomCenter(target), target) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            if (bothBusy)
            {
                AutonomousTravel(backup, 65);
                ReportFire(backup, target);
                var other = ((HumanAIController)backup.AIController).ObjectiveManager;
                other.SortObjectives();
                Check(NativeFireSelected(backup) && other.CurrentObjective.Priority == 85,
                    "The backup was not busy with native firefighting before assignment.");
            }
            ReportFire(worker, target);
            manager.SortObjectives();
            var loop = manager.GetObjective<AIObjectiveExtinguishFires>()!;
            Check(manager.CurrentObjective == loop && loop.Priority >= 85 && loop.Targets.Contains(target),
                "The native fire bid did not outrank cleanup.");
            RunPluginUpdate();
            Check(AssignmentFor(worker, target) == null && CleanupObjective(worker) == null && rod.ParentInventory == null,
                "A second fire job or simultaneous pickup was started.");
            if (!bothBusy)
            {
                Check(CleanupObjective(backup) != null, "A free teammate did not take over the safe pickup.");
                return;
            }
            for (int i = 0; i < 8; i++)
            {
                Check(original != null && AssignmentFor(worker, rod) == original && AssignmentFor(backup, rod) == null &&
                    Field(original, "Running") is false, "Cleanup bounced between two firefighters.");
                RunPluginUpdate();
            }
        }
        finally { fire.Remove(); }
        // Native fire loops can learn about the all-clear on different frames.
        // A handoff to the first available worker is now legitimate.
        Until(() => rod.GetRootInventoryOwner() == worker || rod.GetRootInventoryOwner() == backup, 6,
            "Neither firefighter resumed pickup after the fire.");
        Until(() => rod.ParentInventory == crate.OwnInventory && crate.HasTag(Shielding), 12,
            "The resumed cleanup did not contain the rod.");
    }

    private void NativeAir()
    {
        var start = LongDeck()[0].CurrentHull;
        var target = Hull.HullList.First(h => h.Submarine == start.Submarine && h.RoomName == "roomname.reactorroom");
        var worker = SpawnCharacter("engineer", 0, compartment: start);
        var ai = (HumanAIController)worker.AIController;
        var emitter = SpawnItem("irradiator".ToIdentifier(), 0, start);
        var fire = new FireSource(RoomCenter(target), target) { DamagesCharacters = false, DamagesItems = false };
        float prior = target.Oxygen;
        try
        {
            target.Oxygen = target.Volume * 0.04f;
            ReportFire(worker, target);
            var loop = ai.ObjectiveManager.GetObjective<AIObjectiveExtinguishFires>()!;
            loop.Reset();
            var original = loop.CalculatePriority();
            SeedEmitter(worker, emitter, start, start.Submarine, "Low");
            Check(original == 85 && ai.NeedsDivingGear(target, out _) && loop.CalculatePriority() == original,
                "A distant report changed ordinary fire urgency.");
            var policy = Property(Field(ModUpdate.Target, "tasks"), "Radiation")!;
            var child = loop.Objectives[target];
            Check(policy.GetType().GetMethod("BeginStep", InternalInstance)!.Invoke(policy, new object[] { loop }) is true &&
                child.CurrentSubObjective == null, "The addon dispatched an air trip for a native job.");
        }
        finally { target.Oxygen = prior; fire.Remove(); }
    }

    private void NativeLeak(bool small)
    {
        var hull = LongDeck()[0].CurrentHull;
        var upper = Hull.HullList.First(h => h.Submarine == hull.Submarine && h.RoomName == "roomname.airlockaccess");
        var point = Deck(upper)[1];
        var wall = Structure.WallList.Where(w => w.Submarine == hull.Submarine && w.IsHorizontal &&
            w.WorldRect.Left < point.WorldPosition.X && w.WorldRect.Right > point.WorldPosition.X &&
            w.WorldPosition.Y > hull.WorldPosition.Y && w.WorldPosition.Y < point.WorldPosition.Y)
            .MinBy(w => Math.Abs(w.WorldPosition.Y - (hull.WorldPosition.Y + upper.WorldPosition.Y) * 0.5f))!;
        int section = wall.FindSectionIndex(point.WorldPosition, world: true, clamp: true);
        float prior = wall.SectionDamage(section);
        var worker = SpawnCharacter("mechanic", 0, compartment: hull);
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var tool = SpawnItem("weldingtool".ToIdentifier(), 0, hull);
        Check(worker.Inventory.TryPutItem(tool, worker, CharacterInventory.AnySlot), "No welder.");
        var emitter = SpawnItem("irradiator".ToIdentifier(), 0, upper);
        void Damage(float amount) => wall.SetDamage(section, amount, null, createNetworkEvent: false,
            createExplosionEffect: false, createWallDamageProjectiles: false);
        try
        {
            Damage(wall.MaxHealth * (small ? 0.31f : 0.8f));
            var gap = wall.Sections[section].gap;
            var loop = new AIObjectiveFixLeaks(worker, manager);
            Check(gap is { Open: > 0 } && loop.AddTarget(gap), "Missing real breach.");
            loop.Reset();
            float native = loop.CalculatePriority();
            Check(small ? native == 0 : native is > 0 and < 22, $"Uncontrolled native bid: {native}.");
            SeedEmitter(worker, emitter, upper, hull.Submarine, "Low");
            Check(loop.CalculatePriority() == native, "Radiation awareness changed the native repair bid.");
        }
        finally { Damage(prior); }
    }

    private void NativeWelder()
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("mechanic", 0, compartment: hull);
        var ai = (HumanAIController)worker.AIController;
        var emitter = SpawnItem("irradiator".ToIdentifier(), 0, hull);
        var task = new Emergency(worker, ai.ObjectiveManager);
        ai.ObjectiveManager.AddObjective(task);
        ai.ObjectiveManager.SortObjectives();
        Check(ai.ObjectiveManager.CurrentObjective == task, "No native repair objective.");
        var welder = SpawnItem("weldingtool".ToIdentifier(), 0, hull);
        var tools = Hands.Select(_ => SpawnItem("wrench".ToIdentifier(), 0, hull)).ToArray();
        string Pickup()
        {
            for (int i = 0; i < Hands.Length; i++)
            {
                Check(worker.Inventory.TryPutItem(tools[i], worker, new[] { Hands[i] }), "Cannot prepare both hands.");
            }
            Check(ai.TakeItem(welder, worker.Inventory, equip: true), "Native welder pickup failed.");
            return string.Join(",", Hands.Select(h => worker.Inventory.GetItemInLimbSlot(h)?.ID));
        }
        string before = Pickup();
        welder.Drop(worker);
        SeedEmitter(worker, emitter, hull, hull.Submarine, "Low");
        Check(Pickup() == before, "The addon intercepted native welder pickup.");
    }

    private void InterruptedGear(bool personal)
    {
        var shelf = Item.ItemList.First(i => i.Submarine == Submarine.MainSub &&
            i.Prefab.Identifier == "coilgunammoshelf".ToIdentifier() && i.CurrentHull?.RoomName == "roomname.armory");
        var hull = shelf.CurrentHull;
        float x = shelf.WorldPosition.X - hull.WorldPosition.X;
        var worker = SpawnCharacter("engineer", x, compartment: hull);
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        HoldPosition(worker);
        var crate = SpawnItem(CrateId, x, hull);
        var spare = SpawnItem(RodId, x, hull);
        Check(crate.OwnInventory.TryPutItem(spare, null) && shelf.OwnInventory.TryPutItem(crate, null), "Cannot stock crate.");
        var tongs = SpawnItem(TongsId, x, hull);
        var belt = SpawnItem("toolbelt".ToIdentifier(), x, hull);
        Check(worker.Inventory.TryPutItem(belt, worker, belt.AllowedSlots), "Cannot equip belt.");
        if (personal) { Check(belt.OwnInventory.TryPutItem(tongs, worker), "Cannot stow personal tongs."); }
        Advance(1.25f);
        manager.ClearForcedOrder();
        manager.WaitTimer = 0;
        var remote = LongDeck()[0].CurrentHull;
        var rod = SpawnItem(SpentRodId, 0, remote);
        ReportRodAt(worker, rod, remote, rod.WorldPosition);
        Until(() => worker.HeldItems.Contains(crate) && worker.HeldItems.Contains(tongs), 5, "No active crate trip with tongs.");
        AutonomousTravel(worker, 95);
        RunPluginUpdate();
        Check(CleanupObjective(worker) == null && !worker.HeldItems.Any() && crate.ParentInventory == null &&
            spare.ParentInventory == crate.OwnInventory && crate.HasTag(Shielding) && belt.ParentInventory == worker.Inventory &&
            tongs.ParentInventory == (personal ? belt.OwnInventory : null), "Interrupted cleanup left occupied hands or lost gear.");
    }

    private void MerchantPostRisk()
    {
        var merchant = SpawnCharacter("assistant", 0);
        merchant.CampaignInteractionType = CampaignMode.InteractionType.Store;
        var ai = (HumanAIController)merchant.AIController;
        var shop = merchant.MerchantIdentifier = "scenario-store".ToIdentifier();
        var wait = new AIObjectiveGoTo(room, merchant, ai.ObjectiveManager, repeat: true) { IsWaitOrder = true };
        ai.ObjectiveManager.SetForcedOrder(wait);
        float normal = wait.Priority;
        var remote = DistantPlayerRoom();
        var visitor = SpawnCharacter("captain", 0, true, remote);
        var rod = SpawnItem(RodId, 0, remote);
        Check(visitor.Inventory.TryPutItem(rod, visitor, Hands), "Cannot hold test rod.");
        rod.AddTag(Active);
        ReportRodAt(merchant, rod, remote, visitor.WorldPosition);
        RunPluginUpdate();
        Check(ai.AllowCampaignInteraction() && wait.Priority == normal, "A distant alert closed a safe shop.");
        merchant.TeleportTo(RoomCenter(remote));
        visitor.TeleportTo(RoomCenter(room));
        Advance(Step);
        ReportRodAt(merchant, rod, room, visitor.WorldPosition);
        RunPluginUpdate();
        Check(!ai.AllowCampaignInteraction() && wait.Priority == 0 && ai.ObjectiveManager.ForcedOrder == wait,
            "The merchant returned to a dangerous post.");
        Check(merchant.MerchantIdentifier == shop && merchant.CampaignInteractionType == CampaignMode.InteractionType.None &&
            GameMain.Server!.EntityEventManager.Events.Any(e => e.Entity == merchant &&
                e.Data is Character.AssignCampaignInteractionEventData), "No server-side trade revocation event.");
        rod.Remove();
        RunPluginUpdate();
        Check(ai.AllowCampaignInteraction() && merchant.MerchantIdentifier == shop &&
            merchant.CampaignInteractionType == CampaignMode.InteractionType.Store &&
            ai.ObjectiveManager.ForcedOrder == wait && wait.Priority == normal,
            "The original post or interaction was not restored.");
    }

    private void MerchantOrderReplacement()
    {
        var merchant = SpawnCharacter("assistant", 0);
        merchant.CampaignInteractionType = CampaignMode.InteractionType.Store;
        var ai = (HumanAIController)merchant.AIController;
        var manager = ai.ObjectiveManager;
        var wait = new AIObjectiveGoTo(room, merchant, manager, repeat: true) { IsWaitOrder = true };
        manager.SetForcedOrder(wait);
        var visitor = SpawnCharacter("captain", -50, true);
        var rod = SpawnItem(RodId, -50);
        Check(visitor.Inventory.TryPutItem(rod, visitor, Hands), "No held rod.");
        rod.AddTag(Active);
        RunPluginUpdate();
        Check(!ai.AllowCampaignInteraction() && wait.Priority == 0, "The merchant did not close.");
        var other = new AIObjectiveGoTo(merchant, merchant, manager, repeat: true) { OverridePriority = 75 };
        manager.SetForcedOrder(other);
        Check(other.Priority == 75, "A non-post order was suppressed.");
        rod.Remove();
        RunPluginUpdate();
        Check(manager.ForcedOrder == other && ai.AllowCampaignInteraction(), "The addon restored a stale order.");
    }
}
