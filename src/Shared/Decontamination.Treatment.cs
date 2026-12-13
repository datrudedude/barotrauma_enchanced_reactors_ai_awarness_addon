using System;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed partial class Decontamination
{
    private sealed class Treatment(Decontamination coordinator, Character worker, AIObjectiveManager manager,
        Episode episode, Plan plan, bool shower) : AIObjective(worker, manager, priorityModifier: 1)
    {
        private static readonly InvSlotType[] Hands = { InvSlotType.LeftHand | InvSlotType.RightHand };
        private Item? origin = plan.Device.ParentInventory?.Owner as Item;
        private bool borrowed = plan.Device.GetRootInventoryOwner() != worker;
        private Controller? controller = shower ? plan.Device.GetComponent<Controller>() : null;
        private AIObjectiveGoTo? travel;
        private RadiationRoute? approved;
        private RadiationPlan? approvedPlan;
#if CLIENT && DEBUG
        internal RadiationPlan? DebugPlan => approvedPlan;
#endif
        private MovementProgress progress = new();
        private double nextTravelReview;
        private bool usedDevice;
        private bool announcedSpray;
        private double suitDeadline = Timing.TotalTimeUnpaused + 6;
        private double? noProgressSince;
        private float? previousContamination;
        private float? previousCharge;
        private Item? previousTank;
        private double nextSprayTrace;

        internal Character Worker => character;
        internal Character Target => episode.Target;
        internal AIObjectiveManager Manager => objectiveManager;
        internal Item Device { get; private set; } = plan.Device;
        internal Item? Tank { get; private set; } = plan.Tank;
        internal Item? Suit { get; private set; } = plan.Suit;
        internal bool Shower => shower;
        internal bool RouteRejected { get; private set; }
        internal bool CanWork => ResponseEligibility.CanWork(character) && !Target.Removed &&
            character.CurrentHull is { } room &&
            ThreatAvoidance.IsSafeFor(character, room) && !ResponseTasks.IsFeasible(objectiveManager.CurrentOrder) &&
            !ResponseTasks.HasPlayerOrder(character) &&
            !ThreatAvoidance.HasEmergencyWork(character) && !coordinator.cleanup.IsResponding(character);
        internal bool CanContinue => CanWork && !Device.Removed && Device.Condition > 0 &&
            OutpostEquipment.IsAvailableTo(Device, character) &&
            (Shower
                ? CanUseShower(character, Device) && Device.CurrentHull is { } showerRoom &&
                  ThreatAvoidance.IsSafeFor(character, showerRoom)
                : IsFriendly(character, Target)) &&
            Target.CurrentHull is { } targetRoom && ThreatAvoidance.IsSafeFor(character, targetRoom);

        internal Plan CurrentPlan => new(Device, Tank ?? plan.Tank, Suit);

        internal void ReplacePlan(Plan replacement)
        {
            if (Device != replacement.Device)
            {
                Device = replacement.Device;
                origin = Device.ParentInventory?.Owner as Item;
                borrowed = Device.GetRootInventoryOwner() != character;
                controller = Shower ? Device.GetComponent<Controller>() : null;
                previousTank = null;
                noProgressSince = null;
            }
            Tank = replacement.Tank;
            Suit = replacement.Suit;
            suitDeadline = Timing.TotalTimeUnpaused + 6;
            travel = null;
            approved = null;
            approvedPlan = null;
            nextTravelReview = 0;
            HumanAIController.PathSteering.ResetPath();
        }

        public override Identifier Identifier { get; set; } = ("enhancedreactorai.decon." + (shower ? "shower" : "spray")).ToIdentifier();
        public override bool AllowAutomaticItemUnequipping => false;
        public override bool KeepDivingGearOn => true;
        protected override bool AllowInAnySub => true;
        protected override float GetPriority() => Priority = !CanContinue ? 0f : Shower ? 1.9f : 1.8f;
        protected override bool CheckObjectiveState() => false;

        public override void OnDeselected()
        {
            base.OnDeselected();
            LeaveShower();
        }

        protected override void Act(float deltaTime)
        {
            if (!CanContinue)
            {
                if (!coordinator.TryReplacePlan(this)) { Abandon = true; }
                return;
            }
            ObserveTreatment();
            if (IsCompleted || Abandon) { return; }
            if (!NeedsTreatment(Target) || Shower && RadiationSources.Contamination(Target) <= 1)
            {
                Abandon = true;
                return;
            }
            if (PrepareSuit(deltaTime))
            {
#if CLIENT && DEBUG
                coordinator.DebugStep(character, "Acquire suit");
#endif
                return;
            }
            if (!LoadDevice(deltaTime))
            {
#if CLIENT && DEBUG
                coordinator.DebugStep(character, Tank != null && travel?.Target == AccessPoint(Tank) ? "Acquire tank" : "Load device");
#endif
                return;
            }
            if (Shower) { UseShower(deltaTime); }
            else { Spray(deltaTime); }
        }

        internal void ObserveTreatment()
        {
            float remaining = RadiationSources.Contamination(Target);
            bool consumed = previousTank?.Condition < previousCharge;
            bool reduced = remaining < previousContamination;
            bool hitCorpse = !Shower && Target.IsDead && Target.LastDamageSource == Device;
            previousTank = null;
            previousContamination = null;
            previousCharge = null;
            if (consumed && (reduced || hitCorpse))
            {
                usedDevice = true;
                if (reduced) { episode.Partial = true; }
                noProgressSince = null;
                if (hitCorpse && remaining <= 0 && Entity.Spawner is { } spawner)
                {
                    foreach (var emitter in RadiationSources.CorpseEmitters(Target))
                    {
                        spawner.AddEntityToRemoveQueue(emitter);
                    }
                    // Keep the target reserved until ER's native emitters actually disappear.
                    episode.Partial = true;
                }
            }
            if (usedDevice && (Shower ? remaining <= 1 : !NeedsTreatment(Target)))
            {
                coordinator.Complete(this);
                IsCompleted = true;
            }
            else if (noProgressSince is { } since && Timing.TotalTimeUnpaused - since >= 5)
            {
                Abandon = true;
            }
        }

        private bool PrepareSuit(float deltaTime)
        {
            if (Suit is not { } suit) { return false; }
            if (Timing.TotalTimeUnpaused >= suitDeadline || !OutpostEquipment.IsUsableSuit(suit) ||
                !OutpostEquipment.IsAvailableTo(suit, character))
            {
                ReleaseSuit();
                return false;
            }
            if (!OutpostEquipment.CanReachItem(character, suit))
            {
                if (GoTo(AccessPoint(suit), deltaTime, optional: true)) { return true; }
            }
            else
            {
                coordinator.protection.Equip(character, suit, Array.Empty<Item>());
            }
            ReleaseSuit();
            return false;
        }

        private void ReleaseSuit()
        {
            coordinator.Release(this, Suit);
            Suit = null;
        }

        private bool LoadDevice(float deltaTime)
        {
            if (LoadedTank(Device) is { } loaded)
            {
                return SetTank(loaded);
            }
            LeaveShower();
            previousTank = null;
            noProgressSince = null;
            if (Tank is not { } tank || !IsChargedTank(tank) || !OutpostEquipment.IsAvailableTo(tank, character) ||
                !IsLooseTank(tank) || coordinator.IsReserved(tank, this) || Room(AccessPoint(tank)) is not { } tankRoom ||
                !ThreatAvoidance.IsSafeFor(character, tankRoom))
            {
                if (coordinator.FindRefill(this) is not { } replacement || !SetTank(replacement))
                {
                    Abandon = true;
                    return false;
                }
                tank = replacement;
            }
            if (!OutpostEquipment.CanReachItem(character, tank))
            {
                GoTo(AccessPoint(tank), deltaTime);
                return false;
            }
            coordinator.Inspect(character, tank.ParentInventory);
            if (!OutpostEquipment.CanReachItem(character, Device))
            {
                if (tank.GetRootInventoryOwner() != character && !CarryTank(tank))
                {
                    Abandon = true;
                    return false;
                }
                GoTo(AccessPoint(Device), deltaTime);
                return false;
            }
            if (Device.GetComponent<ItemContainer>() is not { Locked: false } container ||
                container.Inventory.Capacity != 1 || container.Inventory.HowManyCanBePut(tank.Prefab, 0, tank.Condition) <= 0 &&
                container.Inventory.GetItemAt(0) == null)
            {
                Abandon = true;
                return false;
            }
            var old = container.Inventory.GetItemAt(0);
            old?.Drop(character);
            if (!container.Inventory.TryPutItem(tank, character))
            {
                if (old != null) { container.Inventory.TryPutItem(old, character); }
                Abandon = true;
                return false;
            }
            return true;
        }

        private bool SetTank(Item item)
        {
            if (Tank == item) { return true; }
            if (!coordinator.Reserve(this, item)) { Abandon = true; return false; }
            coordinator.Release(this, Tank);
            Tank = item;
            return true;
        }

        private bool CarryTank(Item tank)
        {
            if (character.Inventory.TryPutItem(tank, character, new[] { InvSlotType.Any })) { return true; }
            // A carried sprayer occupies both hands. Put it down while fetching a refill if the pockets are full.
            if (!Shower && Device.GetRootInventoryOwner() == character && character.HeldItems.Contains(Device))
            {
                Device.Drop(character);
            }
            return character.Inventory.TryPutItem(tank, character, new[] { InvSlotType.LeftHand, InvSlotType.RightHand });
        }

        private void UseShower(float deltaTime)
        {
            if (!OutpostEquipment.CanReachItem(character, Device))
            {
#if CLIENT && DEBUG
                coordinator.DebugStep(character, "Approach shower");
#endif
                GoTo(Device, deltaTime);
                return;
            }
            SteeringManager.Reset();
#if CLIENT && DEBUG
            coordinator.DebugStep(character, "Use shower");
#endif
            if (controller!.User != character)
            {
                if (!controller.Select(character)) { Abandon = true; return; }
                character.SelectedItem = Device;
            }
            RememberDose();
        }

        private void Spray(float deltaTime)
        {
            if (!OutpostEquipment.CanReachItem(character, Device))
            {
#if CLIENT && DEBUG
                coordinator.DebugStep(character, "Acquire sprayer");
#endif
                GoTo(AccessPoint(Device), deltaTime);
                return;
            }
            if (!character.HeldItems.Contains(Device) && !character.Inventory.TryPutItem(Device, character, Hands))
            {
                Abandon = true;
                return;
            }
            if (Device.GetComponent<RepairTool>() is not { } nozzle) { Abandon = true; return; }
            var aim = Target.AnimController.GetLimb(LimbType.Torso)?.WorldPosition ?? Target.WorldPosition;
            var from = character.AnimController.AimSourceWorldPos;
            Vector2 offset = aim - from;
            // Approach the planned working distance. At the edge of the cone the tool can
            // spend Deconsol on an intervening character without treating the patient.
            float approach = nozzle.Range * SprayApproachFraction;
            float reach = approach + 30;
            if (character.CurrentHull != Target.CurrentHull || offset.LengthSquared() > reach * reach ||
                !character.CanSeeTarget(Target))
            {
#if CLIENT && DEBUG
                coordinator.DebugStep(character, "Approach patient");
#endif
                GoTo(Target, deltaTime, closeEnough: approach);
                return;
            }
            if (Math.Abs(offset.X) < 90 && !character.InWater && !character.IsClimbing)
            {
#if CLIENT && DEBUG
                coordinator.DebugStep(character, "Adjust spray distance");
#endif
                float away = offset.X >= 0 ? -1 : 1;
                SteeringManager.SteeringManual(deltaTime, new Vector2(away, 0));
                noProgressSince ??= Timing.TotalTimeUnpaused;
                return;
            }
            SteeringManager.Reset();
            character.CursorPosition = aim - (character.Submarine?.Position ?? Vector2.Zero);
            character.SetInput(InputType.Aim, false, true);
            var barrel = Device.WorldPosition + nozzle.TransformedBarrelPos;
            var direction = Device.body.Rotation + (Device.body.Dir < 0 ? MathF.PI : 0);
            var forward = new Vector2(MathF.Cos(direction), MathF.Sin(direction));
            var line = aim - barrel;
            if (ResponseTrace.Enabled && Timing.TotalTimeUnpaused >= nextSprayTrace)
            {
                nextSprayTrace = Timing.TotalTimeUnpaused + 0.5;
                ResponseTrace.Write($"spray npc={character.ID} offset={offset} line={line} forward={forward} charge={Tank?.Condition} contamination={RadiationSources.Contamination(Target)}");
            }
            noProgressSince ??= Timing.TotalTimeUnpaused;
            if (line.LengthSquared() < 1 || Vector2.Dot(Vector2.Normalize(line), forward) < 0.985f)
            {
#if CLIENT && DEBUG
                coordinator.DebugStep(character, "Aim sprayer");
#endif
                return;
            }
#if CLIENT && DEBUG
            coordinator.DebugStep(character, "Spray patient");
#endif
            if (!announcedSpray) { announcedSpray = Say(character, "spray.started", Target); }
            RememberDose();
            character.SetInput(InputType.Shoot, false, true);
            Device.Use(deltaTime, character);
        }

        private void RememberDose()
        {
            previousTank = LoadedTank(Device);
            previousCharge = previousTank?.Condition;
            previousContamination = RadiationSources.Contamination(Target);
            noProgressSince ??= Timing.TotalTimeUnpaused;
        }

        private bool GoTo(Entity destination, float deltaTime, bool optional = false, float closeEnough = 0)
        {
            if (travel?.Target != destination)
            {
                progress = new MovementProgress();
                nextTravelReview = 0;
                travel = new AIObjectiveGoTo(destination, character, objectiveManager,
                    minimumCloseEnoughDistance: closeEnough, getDivingGearIfNeeded: false)
                {
                    AllowGoingOutside = false,
                    SpeakIfFails = false,
                    ExtraNodeFilter = node => node.Waypoint.CurrentHull is { } room && ThreatAvoidance.IsSafeFor(character, room)
                };
            }
            if (Timing.TotalTimeUnpaused >= nextTravelReview)
            {
                nextTravelReview = Timing.TotalTimeUnpaused + 0.25;
                var plan = Tank == null ? null : coordinator.Evaluate(character, Target, Shower,
                    new[] { new Plan(Device, Tank, Suit) });
                if (plan == null)
                {
                    if (ResponseTrace.Enabled) { ResponseTrace.Write($"no route npc={character.ID} to={destination.ID}"); }
                    SteeringManager.Reset();
                    HumanAIController.PathSteering.ResetPath();
                    travel = null;
                    if (!optional && coordinator.TryReplacePlan(this)) { return false; }
                    if (!optional)
                    {
                        RouteRejected = true;
                        Abandon = true;
                    }
                    return false;
                }
                approvedPlan = plan.Value.Plan;
                if (ResponseTrace.Enabled) { ResponseTrace.Write($"move npc={character.ID} room={character.CurrentHull?.ID} target={destination.ID} exposure={approvedPlan.Exposure}"); }
                approved = approvedPlan.Routes.FirstOrDefault(leg => leg.Travel.Target == destination);
                if (approved != null) { RadiationRoutePlanner.Install(HumanAIController, character, approved); }
            }
            travel.TryComplete(deltaTime);
            if (!travel.IsCompleted && !travel.Abandon && approved != null && approvedPlan != null &&
                !coordinator.planner.CheckNativePath(HumanAIController, character, Target,
                    Shower ? RouteProfile.Shower : RouteProfile.Spray, approvedPlan, approved))
            {
                nextTravelReview = Timing.TotalTimeUnpaused;
            }
            if (!travel.Abandon && !progress.IsStalled(character, destination, active: true, Timing.TotalTimeUnpaused))
            {
                return true;
            }
            travel = null;
            if (!optional) { Abandon = true; }
            return false;
        }

        private void LeaveShower()
        {
            if (controller?.User != character || character.Removed || Device.Removed) { return; }
            controller.Select(character);
            if (character.SelectedItem == Device) { character.SelectedItem = null; }
        }

        internal void Release()
        {
            LeaveShower();
            if (character.Removed || character.IsDead || Device.Removed || Shower ||
                Device.GetRootInventoryOwner() != character) { return; }
            if (borrowed && character.CurrentHull is { } room && ResponseEligibility.CanWork(character))
            {
                if (TryStore(origin) || Item.ItemList.Any(item => item != origin && TryStore(item))) { return; }
                Device.Drop(character);
                return;

                bool TryStore(Item? storage) => storage is { Removed: false, ParentInventory: null } &&
                    storage.CurrentHull == room && (storage == origin || OutpostEquipment.StoragePriority(storage) > 0) &&
                    storage.GetComponent<ItemContainer>() is { Locked: false } container &&
                    OutpostEquipment.CanReachItem(character, storage) && container.Inventory.TryPutItem(Device, character);
            }
            if (!character.Inventory.TryPutItem(Device, character, new[] { InvSlotType.Any }) &&
                character.HeldItems.Contains(Device))
            {
                Device.Drop(character);
            }
        }
    }
}
