using System;
using System.Collections.Generic;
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
        private bool borrowed = plan.Device.GetRootInventoryOwner() != worker;
        private Controller? controller = shower ? plan.Device.GetComponent<Controller>() : null;
        private AIObjectiveGoTo? travel;
        private const float SpraySpacing = 90;
        private WayPoint? landing;
        private readonly Dictionary<WayPoint, Vector2> missedLandings = new();
        private bool ladderApproach;
        private bool retryLanding;
        private RadiationRoute? approved;
        private RadiationPlan? approvedPlan;
        internal RadiationPlan? DebugPlan => approvedPlan;
        internal TravelTimer Timer { get; } = new(worker);

        private void Arrived(Entity item)
        {
            if (Timer.Resource == item) { Timer.End("arrived"); }
        }
        private double nextTravelReview;
        private bool usedDevice;
        private double? noProgressSince;
        private double? doorBlockedSince;
        private float? previousContamination;
        private float? previousCharge;
        private Item? previousTank;
        private double nextSprayTrace;
        private double nextAdjustment;
        private int aimIndex;
        private int crossDirection;
        private LimbType contactLimb;
        private bool loggedDose;
        private Vector2 aimCorrection;
        private bool corpseContact;
        private int? interactionId;
        private enum Posture { Awake, Unconscious, Dead }
        private static Posture State(Character target) => target.IsDead ? Posture.Dead :
            target.IsUnconscious ? Posture.Unconscious : Posture.Awake;
        private Posture posture = State(episode.Target);
        private string? lastPositionReason;
        internal string? FailureReason { get; private set; }
        private static readonly LimbType[] AimPoints = { LimbType.Torso, LimbType.Waist, LimbType.Head };

        internal Character Worker => character;
        internal Character Target => episode.Target;
        internal AIObjectiveManager Manager => objectiveManager;
        internal Item Device { get; private set; } = plan.Device;
        internal Item? Tank { get; private set; } = plan.Tank;
        internal Item? Suit { get; private set; } = plan.Suit;
        internal bool Shower => shower;
        internal bool RouteRejected { get; private set; }
        internal bool NoSprayPosition { get; private set; }
        internal bool CanWork => IsNpc(character) && ResponseEligibility.CanWork(character) && !Target.Removed &&
            character.CurrentHull is { } room &&
            ThreatAvoidance.IsSafeFor(character, room) && !ResponseTasks.IsFeasible(objectiveManager.CurrentOrder) &&
            !ResponseTasks.HasPlayerOrder(character) &&
            !ThreatAvoidance.HasEmergencyWork(character) && !coordinator.cleanup.IsResponding(character);
        internal bool CanContinue => CanWork && coordinator.RadiationBlocker(character, Target) == null && !Device.Removed && Device.Condition > 0 &&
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
                borrowed = Device.GetRootInventoryOwner() != character;
                controller = Shower ? Device.GetComponent<Controller>() : null;
                previousTank = null;
                noProgressSince = null;
            }
            Tank = replacement.Tank;
            Suit = replacement.Suit;
            landing = null;
            missedLandings.Clear();
            ladderApproach = false;
            retryLanding = false;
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
        protected override float GetPriority() => Priority = !CanContinue ? 0f :
            ResponseObjectives.Priority(character, objectiveManager, Shower ? 1.9f : 1.8f);
        protected override bool CheckObjectiveState() => false;

        public override void OnDeselected()
        {
            base.OnDeselected();
            LeaveShower();
        }

        protected override void Act(float deltaTime)
        {
            coordinator.ReviewPickups(character);
            if (!CanContinue)
            {
                if (!coordinator.TryReplacePlan(this)) { FailureReason = "treatment conditions invalid"; Abandon = true; }
                return;
            }
            ObserveTreatment();
            if (IsCompleted || Abandon) { return; }
            if (!coordinator.NeedsTreatment(Target) || Shower && RadiationSources.Contamination(Target) <= 1)
            {
                FailureReason = "patient no longer contaminated";
                Abandon = true;
                return;
            }
            if (coordinator.radiation.AwaitingCorpseEmitter(Target)) { return; }
            if (PrepareSuit(deltaTime))
            {
                coordinator.DebugStep(character, "Acquire suit");
                return;
            }
            if (!LoadDevice(deltaTime))
            {
                coordinator.DebugStep(character, Tank != null && travel?.Target == AccessPoint(Tank) ? "Acquire tank" : "Load device");
                return;
            }
            if (Shower) { UseShower(deltaTime); }
            else { Spray(deltaTime); }
        }

        internal void ObserveTreatment()
        {
            if (!Shower && posture != State(Target)) { ResetPosture(); }
            float remaining = RadiationSources.Contamination(Target);
            bool consumed = previousTank?.Condition < previousCharge;
            bool reduced = remaining < previousContamination;
            bool hitCorpse = corpseContact && Target.IsDead;
            if (Diagnostics.Enabled && previousTank != null)
            {
                try
                {
                    DebugTelemetry.Current?.Record("treatment.result", character, Target, new
                    {
                        interactionId, Shower, device = Device.ID, tank = previousTank.ID,
                        previousCharge, charge = previousTank.Condition, consumed, previousContamination,
                        remaining, reduced, hitCorpse, actualHit = "Unknown", expected = "less contamination"
                    });
                    if (consumed && !reduced && !hitCorpse)
                    {
                        DebugTelemetry.Current?.Failure("treatment.chargeWithoutReduction", character, Target);
                    }
                }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            interactionId = null;
            corpseContact = false;
            if (!Shower && consumed && (!loggedDose || remaining <= 0 || Timing.TotalTimeUnpaused >= nextSprayTrace))
            {
                LogSpray($"ray=#{Target.ID}/{contactLimb} dose {previousCharge:F2}->{previousTank?.Condition:F2}, " +
                    $"contamination {previousContamination:F2}->{remaining:F2}, progress={hitCorpse || reduced}", force: true);
                loggedDose = true;
            }
            previousTank = null;
            previousContamination = null;
            previousCharge = null;
            if (consumed && (reduced || hitCorpse && remaining <= 0))
            {
                usedDevice = true;
                nextAdjustment = 0;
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
            if (usedDevice && (Shower ? remaining <= 1 : !coordinator.NeedsTreatment(Target)))
            {
                coordinator.Complete(this);
                IsCompleted = true;
            }
            else if (noProgressSince is { } since && Timing.TotalTimeUnpaused - since >= 5)
            {
                if (Shower) { Abandon = true; }
                else { DeferSpray(); }
            }
        }

        private bool PrepareSuit(float deltaTime)
        {
            if (Suit is not { } suit) { return false; }
            if (!OutpostEquipment.IsUsableSuit(suit) ||
                !OutpostEquipment.CanAccess(suit, character, coordinator.protection.Tasks))
            {
                ReleaseSuit();
                return false;
            }
            if (!OutpostEquipment.CanReachItem(character, suit, tasks: coordinator.protection.Tasks))
            {
                if (GoTo(AccessPoint(suit), deltaTime, optional: true)) { return true; }
            }
            else
            {
                Arrived(suit);
                bool equipped = coordinator.protection.Equip(character, suit, Array.Empty<Item>());
                DebugTelemetry.Received(character, suit, "treatment suit", equipped);
            }
            ReleaseSuit();
            return false;
        }

        private void ReleaseSuit()
        {
            if (Timer.Step == TravelStep.Suit) { Timer.End("suit unavailable"); }
            coordinator.Release(this, Suit);
            Suit = null;
        }

        private bool LoadDevice(float deltaTime)
        {
            if (LoadedTank(Device) is { } loaded)
            {
                if (Timer.Step == TravelStep.Tank) { Timer.End("tank loaded"); }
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
                GoTo(AccessPoint(tank), deltaTime, tankPickup: true);
                return false;
            }
            Arrived(tank);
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
            Arrived(Device);
            if (Device.GetComponent<ItemContainer>() is not { Locked: false } container ||
                container.Inventory.Capacity != 1 || container.Inventory.HowManyCanBePut(tank.Prefab, 0, tank.Condition) <= 0 &&
                container.Inventory.GetItemAt(0) == null)
            {
                Abandon = true;
                return false;
            }
            var old = container.Inventory.GetItemAt(0);
            old?.Drop(character);
            bool inserted = container.Inventory.TryPutItem(tank, character);
            DebugTelemetry.Received(character, tank, "load tank", inserted);
            if (!inserted || tank.ParentInventory != container.Inventory)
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
            if (Timer.Step == TravelStep.Tank) { Timer.End("tank replaced"); }
            coordinator.Release(this, Tank);
            Tank = item;
            return true;
        }

        private bool CarryTank(Item tank)
        {
            bool stored = character.Inventory.TryPutItem(tank, character, new[] { InvSlotType.Any });
            DebugTelemetry.Received(character, tank, "carry tank", stored);
            if (stored && tank.ParentInventory == character.Inventory) { return true; }
            // A carried sprayer occupies both hands. Put it down while fetching a refill if the pockets are full.
            if (!Shower && Device.GetRootInventoryOwner() == character && character.HeldItems.Contains(Device))
            {
                Device.Drop(character);
            }
            bool held = character.Inventory.TryPutItem(tank, character, new[] { InvSlotType.LeftHand, InvSlotType.RightHand });
            DebugTelemetry.Received(character, tank, "hold tank", held);
            return held && character.HeldItems.Contains(tank);
        }

        private void UseShower(float deltaTime)
        {
            if (!OutpostEquipment.CanReachItem(character, Device))
            {
                coordinator.DebugStep(character, "Approach shower");
                GoTo(Device, deltaTime);
                return;
            }
            SteeringManager.Reset();
            Arrived(Device);
            coordinator.DebugStep(character, "Use shower");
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
                coordinator.DebugStep(character, "Acquire sprayer");
                GoTo(AccessPoint(Device), deltaTime);
                return;
            }
            Arrived(Device);
            if (!character.HeldItems.Contains(Device))
            {
                bool equipped = character.Inventory.TryPutItem(Device, character, Hands);
                DebugTelemetry.Received(character, Device, "sprayer", equipped);
                if (!equipped || !character.HeldItems.Contains(Device))
                {
                    Abandon = true;
                    return;
                }
            }
            if (Device.GetComponent<RepairTool>() is not { } nozzle) { Abandon = true; return; }
            var aim = Target.AnimController.GetLimb(AimPoints[aimIndex])?.WorldPosition ??
                Target.AnimController.GetLimb(LimbType.Torso)?.WorldPosition ?? Target.WorldPosition;
            var from = character.AnimController.AimSourceWorldPos;
            Vector2 offset = aim - from;
            // Approach the planned working distance. At the edge of the cone the tool can
            // spend Deconsol on an intervening character without treating the patient.
            float approach = nozzle.Range * SprayApproachFraction;
            bool prone = !Target.IsClimbing && (Target.IsDead || Target.IsUnconscious);
            float reach = prone ? nozzle.Range * 0.8f : approach + 30;
            bool across = character.CurrentHull != Target.CurrentHull;
            bool near = offset.LengthSquared() <= reach * reach;
            var opening = across && near ? Passage(character.CurrentHull, Target.CurrentHull) : null;
            bool inReach = near && (across ? opening is { Open: > 0 } &&
                Submarine.CheckVisibility(Submarine.GetRelativeSimPositionFromWorldPosition(from, character.Submarine, null),
                    Submarine.GetRelativeSimPositionFromWorldPosition(aim, character.Submarine, null)) == null :
                prone || character.CanSeeTarget(Target));
            if (Diagnostics.Detailed)
            {
                PositionDecision(character.IsClimbing ? "Climbing" : !near ? "OutOfRange" : !inReach ? "Blocked" :
                    across ? "AcrossOpening" : "InRange", offset, reach);
            }
            if (!inReach && opening?.ConnectedDoor != null && !character.IsClimbing)
            {
                // A powered door can briefly close between doses. Keep the kit while it cycles.
                doorBlockedSince ??= Timing.TotalTimeUnpaused;
                if (Timing.TotalTimeUnpaused - doorBlockedSince < 0.75)
                {
                    SteeringManager.Reset();
                    coordinator.DebugStep(character, "Wait for opening");
                    return;
                }
            }
            else { doorBlockedSince = null; }
            if (character.IsClimbing || (Target.IsClimbing && !inReach))
            {
                MoveToLanding(aim, reach, deltaTime);
                return;
            }
            if (!inReach && (opening != null || landing != null || retryLanding || travel?.Target == Target && travel.IsCompleted))
            {
                MoveToLanding(aim, reach, deltaTime);
                return;
            }
            landing = null;
            retryLanding = false;
            if (!inReach)
            {
                coordinator.DebugStep(character, "Approach patient");
                GoTo(Target, deltaTime, closeEnough: approach);
                return;
            }
            if (travel?.Target == Target || travel?.Target is WayPoint) { travel = null; }
            if (Timer.Step is TravelStep.Patient or TravelStep.Landing) { Timer.End("arrived"); }
            // After a climb the hands can settle at a different height. Leave room for the
            // barrel offset without backing out of range of a high target.
            double now = Timing.TotalTimeUnpaused;
            episode.Misses.RemoveAll(miss => now >= miss.Until ||
                Vector2.DistanceSquared(miss.Patient, Target.WorldPosition) > 30 * 30);
            if (crossDirection == 0 && episode.Misses.Any(miss =>
                Vector2.DistanceSquared(miss.Worker, character.WorldPosition) < 35 * 35))
            {
                if (Target.IsClimbing || character.InWater || episode.Misses.Any(miss =>
                    (miss.Worker.X - Target.WorldPosition.X) * offset.X > 0))
                {
                    DeferSpray();
                    return;
                }
                crossDirection = offset.X >= 0 ? 1 : -1;
            }
            if (crossDirection != 0)
            {
                if (crossDirection * offset.X > -SpraySpacing)
                {
                    noProgressSince ??= now;
                    SteeringManager.SteeringManual(deltaTime, new Vector2(crossDirection, 0));
                    return;
                }
                crossDirection = 0;
                nextAdjustment = 0;
            }
            float spacing = SpraySpacing;
            if (Target.IsClimbing || ladderApproach ||
                noProgressSince is { } since && Timing.TotalTimeUnpaused - since >= 0.5)
            {
                float available = HorizontalRangeSquared(reach, offset.Y);
                if (available >= spacing * spacing) { spacing = Math.Min(125, MathF.Sqrt(available)); }
                else if (Target.IsClimbing) { DeferSpray(); return; }
            }
            if (Math.Abs(offset.X) < spacing && !character.InWater)
            {
                coordinator.DebugStep(character, "Adjust spray distance");
                float away = offset.X >= 0 ? -1 : 1;
                SteeringManager.SteeringManual(deltaTime, new Vector2(away, 0));
                noProgressSince ??= Timing.TotalTimeUnpaused;
                return;
            }
            SteeringManager.Reset();
            character.CursorPosition = aim + aimCorrection - (character.Submarine?.Position ?? Vector2.Zero);
            character.SetInput(InputType.Aim, false, true);
            var barrel = Device.WorldPosition + nozzle.TransformedBarrelPos;
            var direction = Device.body.Rotation + (Device.body.Dir < 0 ? MathF.PI : 0);
            var forward = new Vector2(MathF.Cos(direction), MathF.Sin(direction));
            noProgressSince ??= now;
            // A resting ragdoll disables its limb fixtures. Reactivate only the nearby patient.
            if (Target.IsDead && (Target.AnimController.BodyInRest ||
                Target.AnimController.GetLimb(LimbType.Torso)?.body.PhysEnabled == false))
            {
                Target.AnimController.BodyInRest = false;
            }
            if (nextAdjustment == 0) { nextAdjustment = now + 0.5; }
            if (now >= nextAdjustment)
            {
                nextAdjustment = now + 0.5;
                aimCorrection = Vector2.Zero;
                aimIndex = (aimIndex + 1) % AimPoints.Length;
                if (aimIndex == 0)
                {
                    episode.Misses.Add((character.WorldPosition, Target.WorldPosition, now + 5));
                    LogSpray("no progress at three aim points, change side", force: true);
                }
                else { LogSpray("no progress, change aim", force: true); }
                return;
            }
            var hit = FirstContact(barrel, forward, nozzle);
            // Distant NPCs use a single character collider instead of individual limbs.
            var contact = hit is Limb limb ? limb.character : hit as Character;
            if (Diagnostics.Detailed)
            {
                try
                {
                    interactionId = DebugTelemetry.Current?.Interaction();
                    DebugTelemetry.Current?.Record("spray.projection", character, Target, new
                    {
                        interactionId, device = Device.ID, barrel.X, barrel.Y, aimX = aim.X, aimY = aim.Y,
                        directionX = forward.X, directionY = forward.Y, collider = hit?.GetType().Name,
                        contact = contact?.ID, limb = (hit as Limb)?.type.ToString(), willUse = contact == Target
                    }, confidence: "Calculated");
                }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            if (contact != Target)
            {
                // Correct the lateral error measured at the patient's depth, including the nozzle offset.
                var line = aim - barrel;
                float depth = Vector2.Dot(line, forward);
                if (depth > 0 && depth * depth > line.LengthSquared() * 0.90f)
                {
                    aimCorrection = Vector2.Clamp(aimCorrection + (line - depth * forward) * 0.15f,
                        new Vector2(-35), new Vector2(35));
                }
                if (now >= nextSprayTrace)
                {
                    LogSpray(contact != null ? $"blocked by #{contact.ID}" : $"ray={hit?.GetType().Name ?? "clear"} line={line} forward={forward}");
                }
                coordinator.DebugStep(character, "Aim sprayer");
                return;
            }
            coordinator.DebugStep(character, "Spray patient");
            if (!episode.SprayAnnounced) { episode.SprayAnnounced = Say(character, "spray.started", Target); }
            contactLimb = (hit as Limb)?.type ?? LimbType.None;
            RememberDose();
            // Use once. A second input-driven use could fire after the patient has moved.
            Device.Use(deltaTime, character);
            if (Diagnostics.Detailed)
            {
                try { DebugTelemetry.Current?.Record("spray.useReturned", character, Target, new { interactionId, actualHit = "Unknown" }); }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            corpseContact = Target.IsDead && Target.LastDamageSource == Device;
        }

        private object? FirstContact(Vector2 barrel, Vector2 forward, RepairTool nozzle)
        {
            var start = Submarine.GetRelativeSimPositionFromWorldPosition(barrel, character.Submarine, null);
            var end = start + FarseerPhysics.ConvertUnits.ToSimUnits(forward * nozzle.Range);
            var mask = Physics.CollisionCharacter | Physics.CollisionWall | Physics.CollisionRepairableWall |
                Physics.CollisionLevel | Physics.CollisionItem | Physics.CollisionItemBlocking | Physics.CollisionPlatform;
            return Submarine.PickBody(start, end, null, mask, ignoreSensors: true,
                customPredicate: fixture => fixture.Body.UserData switch
                {
                    Limb part => part.character != character && !part.IsSevered,
                    Character other => other != character,
                    Item item => item != Device && item.GetRootInventoryOwner() != character &&
                        (nozzle.HitItems || item.GetComponent<Door>() != null),
                    PhysicsBody or Gap or string or null => false,
                    _ => true
                }, allowInsideFixture: true)?.UserData;
        }

        private void LogSpray(string message, bool force = false)
        {
            double now = Timing.TotalTimeUnpaused;
            if (!force && now < nextSprayTrace) { return; }
            nextSprayTrace = now + 0.5;
            if (ResponseTrace.Enabled)
            {
                ResponseTrace.Write(() => $"spray npc={character.ID} target={Target.ID} aim={AimPoints[aimIndex]} offset={Target.WorldPosition - character.WorldPosition} {message}");
            }
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Log(character, Target, $"Spray {PatientState(Target)} aim={AimPoints[aimIndex]} pos={character.Position} {message}");
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
        }

        private sealed class TreatmentTravel : AIObjectiveGoTo
        {
            internal TreatmentTravel(Entity destination, Character npc, AIObjectiveManager manager, float closeEnough = 0,
                bool closer = false)
                : base(destination, npc, manager, minimumCloseEnoughDistance: closeEnough, getDivingGearIfNeeded: false)
            {
                AllowGoingOutside = false;
                IgnoreIfTargetDead = false;
                SpeakIfFails = false;
                ExtraNodeFilter = node => node.Waypoint.CurrentHull is { } room && ThreatAvoidance.IsSafeFor(npc, room);
                if (closer) { CloseEnough = 20; }
                if (destination is WayPoint point)
                {
                    endNodeFilter = node => node.Waypoint == point;
                    CloseEnough = 20;
                }
            }
        }

        private static Gap? Passage(Hull? from, Hull? to)
        {
            if (from == null || to == null || from.Submarine != to.Submarine) { return null; }
            foreach (var gap in from.ConnectedGaps)
            {
                if (gap.IsHorizontal && gap.linkedTo.Contains(to)) { return gap; }
            }
            return null;
        }

        private static float HorizontalRangeSquared(float reach, float height) =>
            (reach - 10) * (reach - 10) - height * height;

        private void MoveToLanding(Vector2 aim, float reach, float deltaTime)
        {
            ladderApproach |= character.IsClimbing || Target.IsClimbing;
            coordinator.DebugStep(character, ladderApproach ? "Move off ladder" : "Find spray position");
            noProgressSince = null;
            if (retryLanding && Timing.TotalTimeUnpaused < nextTravelReview) { return; }
            if (landing == null || travel?.Target != landing || Timing.TotalTimeUnpaused >= nextTravelReview)
            {
                nextTravelReview = Timing.TotalTimeUnpaused + 0.25;
                // Reaching a waypoint does not guarantee a clear shot from the worker's actual position.
                if (landing != null && travel?.Target == landing && travel.IsCompleted && !character.IsClimbing)
                {
                    missedLandings[landing] = aim;
                }
                var selected = landing != null && IsSuitable(landing) ? Choose(new[] { landing }) : null;
                selected ??= Choose(WayPoint.WayPointList.Where(IsSuitable)
                    .OrderBy(point => Vector2.DistanceSquared(character.WorldPosition, point.WorldPosition)));
                if (selected == null)
                {
                    // The native path's start node can change as the worker grabs the ladder.
                    // Confirm a failed search on the next review before releasing the kit.
                    if (retryLanding) { DeferSpray(); }
                    retryLanding = true;
                    return;
                }
                retryLanding = false;
                if (landing != selected.Value.Choice || travel?.Target != landing)
                {
                    landing = selected.Value.Choice;
                    travel = new TreatmentTravel(landing, character, objectiveManager);
                    HumanAIController.PathSteering.ResetPath();
                }
                Approve(selected.Value.Plan, landing, TravelStep.Landing);
            }
            if (!Follow(travel, landing, deltaTime)) { DeferSpray(); }

            bool IsSuitable(WayPoint point) => !point.Removed && point.CurrentHull is { } hull &&
                (hull == Target.CurrentHull || Passage(hull, Target.CurrentHull) is { Open: > 0 }) &&
                point.SpawnType == SpawnType.Path && ThreatAvoidance.IsGroundWaypoint(point) &&
                (!missedLandings.TryGetValue(point, out var missed) || Vector2.DistanceSquared(missed, aim) > 30 * 30) &&
                (!Target.IsClimbing || HorizontalRangeSquared(reach, aim.Y - point.WorldPosition.Y) >= SpraySpacing * SpraySpacing) &&
                Vector2.DistanceSquared(point.WorldPosition, aim) <= reach * reach && ThreatAvoidance.IsSafeFor(character, hull) &&
                Submarine.CheckVisibility(point.SimPosition,
                    Submarine.GetRelativeSimPositionFromWorldPosition(aim, point.Submarine, null)) == null;

            (WayPoint Choice, RadiationPlan Plan)? Choose(IEnumerable<WayPoint> points) =>
                coordinator.planner.Choose(character, Target, character.CurrentHull?.Submarine, RouteProfile.Spray,
                    points.Select(point => new RadiationRoutePlanner.Variant<WayPoint>(point,
                        new[] { new RadiationTravel(point, TravelStep.Landing, point) })), room => ThreatAvoidance.IsSafeFor(character, room));
        }

        private void DeferSpray()
        {
            SteeringManager.Reset();
            HumanAIController.PathSteering.ResetPath();
            LogSpray("no reachable position", force: true);
            NoSprayPosition = true;
            Abandon = true;
        }

        private void ResetPosture()
        {
            var previous = posture;
            posture = State(Target);
            aimCorrection = Vector2.Zero;
            crossDirection = aimIndex = 0;
            loggedDose = retryLanding = ladderApproach = false;
            nextAdjustment = nextTravelReview = 0;
            noProgressSince = null;
            doorBlockedSince = null;
            episode.Misses.Clear();
            missedLandings.Clear();
            landing = null;
            if (travel?.Target == Target || travel?.Target is WayPoint) { travel = null; }
            if (posture == Posture.Dead)
            {
                // Loss of the living affliction on death is not a successful dose.
                previousContamination = null;
                usedDevice = false;
            }
            if (!Diagnostics.Enabled) { return; }
            try
            {
                DebugTelemetry.Current?.Record("treatment.posture", character, Target,
                    new { previous = previous.ToString(), current = posture.ToString() });
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }

        private void PositionDecision(string reason, Vector2 offset, float reach)
        {
            if (lastPositionReason == reason) { return; }
            lastPositionReason = reason;
            try
            {
                var gap = Diagnostics.Level == LogLevel.Diagnostic && character.CurrentHull != Target.CurrentHull
                    ? Passage(character.CurrentHull, Target.CurrentHull)
                    : null;
                DebugTelemetry.Current?.Record("spray.position", character, Target, new
                {
                    reason, workerRoom = character.CurrentHull?.ID, patientRoom = Target.CurrentHull?.ID,
                    distance = offset.Length(), reach, door = gap?.ConnectedDoor?.Item.ID, opening = gap?.Open
                }, confidence: "Calculated");
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }

        private void RememberDose()
        {
            previousTank = LoadedTank(Device);
            previousCharge = previousTank?.Condition;
            previousContamination = RadiationSources.Contamination(Target);
            noProgressSince ??= Timing.TotalTimeUnpaused;
        }

        private bool GoTo(Entity destination, float deltaTime, bool optional = false, float closeEnough = 0, bool tankPickup = false)
        {
            var step = optional ? TravelStep.Suit : tankPickup ? TravelStep.Tank : destination == Target ? TravelStep.Patient :
                Shower ? TravelStep.Shower : TravelStep.Sprayer;
            if (travel?.Target != destination || approved?.Travel.Step != step)
            {
                nextTravelReview = 0;
                travel = new TreatmentTravel(destination, character, objectiveManager, closeEnough);
            }
            else if (travel.IsCompleted && destination != Target && destination is not WayPoint)
            {
                DebugTelemetry.Approach(character, destination, "treatment equipment outside reach");
                travel = new TreatmentTravel(destination, character, objectiveManager, closeEnough, closer: true);
            }
            if (Timing.TotalTimeUnpaused >= nextTravelReview)
            {
                nextTravelReview = Timing.TotalTimeUnpaused + 0.25;
                var plan = Tank == null ? null : coordinator.Evaluate(character, Target, Shower,
                    new[] { new Plan(Device, Tank, Suit) });
                if (plan == null)
                {
                    if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"no route npc={character.ID} to={destination.ID}"); }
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
                Approve(plan.Value.Plan, destination, step);
            }
            if (Follow(travel, destination, deltaTime)) { return true; }
            travel = null;
            if (!optional && destination == Target && !Shower)
            {
                retryLanding = true;
                nextTravelReview = 0;
            }
            else if (!optional && !coordinator.TryReplacePlan(this)) { FailureReason = "equipment travel failed"; Abandon = true; }
            return false;
        }

        private void Approve(RadiationPlan route, Entity destination, TravelStep step)
        {
            approvedPlan = route;
            if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"move npc={character.ID} room={character.CurrentHull?.ID} target={destination.ID} exposure={approvedPlan.Exposure}"); }
            approved = approvedPlan.Routes.FirstOrDefault(leg => leg.Travel.Step == step);
            if (approved != null) { RadiationRoutePlanner.Install(HumanAIController, character, approved); }
        }

        private bool Follow(AIObjectiveGoTo movement, Entity destination, float deltaTime)
        {
            if (approved == null) { Timer.End("missing route"); return false; }
            // Treatment progress is measured while applying a dose, not during a separate trip.
            noProgressSince = null;
            Timer.Start(approved);
            movement.TryComplete(deltaTime);
            if (!movement.IsCompleted && !movement.Abandon && approvedPlan != null &&
                !coordinator.planner.CheckNativePath(HumanAIController, character, Target,
                    Shower ? RouteProfile.Shower : RouteProfile.Spray, approvedPlan, approved))
            {
                nextTravelReview = Timing.TotalTimeUnpaused;
            }
            string? failure = Timer.Expired ? "transition timeout" : movement.Abandon ? "movement abandoned" :
                Timer.Progress.IsStalled(character, destination, active: true, Timing.TotalTimeUnpaused) ? "movement stalled" : null;
            if (failure == null) { return true; }
            Timer.End(failure);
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
            Timer.End("released");
            // The coordinator can cancel a trip before GoTo reviews the unsafe route.
            // Do not let idle movement inherit it or clear a successor's steering.
            if (!IsCompleted && travel != null && !character.Removed && !character.IsDead &&
                !character.IsPlayer && Manager.CurrentObjective == this)
            {
                HumanAIController.PathSteering.ResetPath();
                SteeringManager.Reset();
            }
            LeaveShower();
            if (character.Removed || character.IsDead || Device.Removed || Shower ||
                Device.GetRootInventoryOwner() != character) { return; }
            if (borrowed || coordinator.protection.Tasks.Retained(character, Device)) { return; }
            if (!character.Inventory.TryPutItem(Device, character, new[] { InvSlotType.Any }) &&
                character.HeldItems.Contains(Device))
            {
                Device.Drop(character);
            }
        }
    }
}
