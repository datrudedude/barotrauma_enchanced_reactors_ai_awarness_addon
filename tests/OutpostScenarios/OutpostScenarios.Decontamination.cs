using System.Collections;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private static readonly Identifier ShowerId = "deconshower".ToIdentifier();
    private static readonly Identifier SprayerId = "sprayer".ToIdentifier();
    private static readonly Identifier DeconsolId = "deconsoltank".ToIdentifier();

    private enum LadderCase { Worker, Patient, Ascent, Moving, NoLanding }

    private void LadderTreatment(LadderCase scenario)
    {
        RemoveDecontaminationSupplies();
        // Select by the seeded outpost's geometry. The upper exit starts below its floor,
        // while the tall, narrow shaft has no ground waypoint in range of its top rung.
        var rung = WayPoint.WayPointList.First(p => p.Ladders != null && p.CurrentHull?.Submarine == outpost &&
            (scenario switch
            {
                LadderCase.Ascent => p.CurrentHull.WorldRect.Width == 864 && p.WorldPosition.Y < RoomCenter(p.CurrentHull).Y,
                LadderCase.NoLanding => p.CurrentHull.WorldRect.Width == 256 && p.WorldPosition.Y - RoomCenter(p.CurrentHull).Y > 230,
                _ => p.CurrentHull.WorldRect.Width > 1000 && p.WorldPosition.Y - RoomCenter(p.CurrentHull).Y is > 140 and < 180
            }));
        var hull = rung.CurrentHull;
        float x = rung.WorldPosition.X - hull.WorldPosition.X;
        var worker = SpawnCharacter("engineer", x, compartment: hull);
        float spacing = scenario == LadderCase.NoLanding ? 75 : 115;
        var patient = SpawnCharacter("assistant", x + spacing, compartment: hull);
        var floor = RoomCenter(hull) + new Vector2(x, 45);
        patient.TeleportTo(floor + new Vector2(spacing, 0));
        worker.TeleportTo(floor);
        HoldPosition(worker);
        HoldPosition(patient);
        var sprayer = SpawnItem(SprayerId, x, hull);
        var tank = SpawnItem(DeconsolId, x, hull);
        Check(sprayer.OwnInventory.TryPutItem(tank, worker) &&
            worker.Inventory.TryPutItem(sprayer, worker, Hands), "Could not equip the loaded sprayer.");
        if (scenario == LadderCase.NoLanding)
        {
            // The worker can fall into the docked submarine during counter startup.
            Contaminate(patient, 40);
            SeedPatientKnowledge(worker, patient);
        }
        else
        {
            var observer = SpawnCharacter("assistant", x + spacing, player: true, compartment: hull);
            observer.TeleportTo(floor + new Vector2(spacing, 0));
            var counter = CarryCounter(observer);
            Contaminate(patient, 40);
            Until(() => Knows(worker, patient), 5, "The worker did not learn about the patient.");
            counter.Remove();
            observer.Remove();
        }
        ((HumanAIController)worker.AIController).ObjectiveManager.ClearForcedOrder();
        Until(() => TreatmentOf(worker) != null, 3, "The worker did not accept treatment.");
        var job = TreatmentOf(worker);
        var coordinator = Field(ModUpdate.Target, "decontamination");
        var reservations = (IDictionary)Field(Field(ModUpdate.Target, "tasks"), "reservations")!;
        bool patientClimbs = scenario is LadderCase.Patient or LadderCase.NoLanding;
        var climber = patientClimbs ? patient : worker;
        if (patientClimbs) { worker.TeleportTo(floor - new Vector2(spacing, 0)); }
        climber.TeleportTo(scenario == LadderCase.Patient ? floor + new Vector2(0, 35) : rung.WorldPosition);
        climber.SelectedSecondaryItem = rung.Ladders.Item;
        Check(rung.Ladders.Select(climber) && climber.IsClimbing, "The NPC did not mount the ladder.");
        float charge = tank.Condition;
        if (scenario == LadderCase.NoLanding)
        {
            Until(() => TreatmentOf(worker) == null, 2, "The unreachable patient kept the sprayer reserved.");
            Check(Property(job, "NoSprayPosition") is true && tank.Condition == charge && !Announced(worker, "spray.started"),
                "No landing should defer this patient without firing.");
            Check(!reservations.Contains(sprayer) && !reservations.Contains(tank) &&
                !((IDictionary)Field(coordinator, "retries")!).Contains((worker, sprayer)),
                "A blocked landing left supplies reserved or put the device on cooldown.");
            Advance(3);
            Check(TreatmentOf(worker) == null && tank.Condition == charge, "The same pair retried too early.");
            return;
        }
        bool sawMove = false;
        bool moved = false;
        bool treatedOnLadder = false;
        Until(() =>
        {
            sawMove |= Field(job, "landing") != null;
            if (Field(job, "landing") != null)
            {
                Check(reservations[sprayer] == job && reservations[tank] == job, "The landing trip lost its supplies.");
            }
            if (scenario == LadderCase.Moving && sawMove && !moved)
            {
                patient.TeleportTo(floor - new Vector2(180, 0));
                moved = true;
            }
            if (worker.IsClimbing) { Check(tank.Condition == charge && !Announced(worker, "spray.started"), "The sprayer fired while climbing."); }
            treatedOnLadder |= patient.IsClimbing && ContaminationOf(patient) < 40 && tank.Condition < charge;
            return ContaminationOf(patient) <= 0 || TreatmentOf(worker) != job;
        }, 25, null);
        Check((patientClimbs ? treatedOnLadder : sawMove) && ContaminationOf(patient) <= 0 && tank.Condition < charge,
            $"Treatment failed. Landing {Field(job, "landing")}, climbing {worker.IsClimbing}, remaining {ContaminationOf(patient)}.");
    }

    private void RadiationPlannerModel()
    {
        var type = ModAssembly.GetType("EnhancedReactorAI.RadiationRoutePlanner", throwOnError: true)!;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var combine = type.GetMethod("CombineThreat", flags)!;
        var protection = type.GetMethod("ProtectionFactor", flags)!;
        double Threat(double environment, double task, double tool) =>
            (double)combine.Invoke(null, new object[] { environment, task, tool })!;
        double factor = (double)protection.Invoke(null, new object[] { 0.6, 0.25, 0.6, 1.0 })!;
        Check(Math.Abs(Threat(50, 100, 0.5) * factor - 75) < 0.00001,
            "The example from the subjective threat specification did not produce 75.");
        Check(Threat(50, 0, 1) == 50 && Threat(0, 100, 0) == 100 && Threat(0, 0, 0.5) == 0,
            "A task tool reduced unrelated exposure or introduced exposure without a source.");

        double Residual(double gear, double vulnerability) => Threat(0, 100, 0.95) *
            (double)protection.Invoke(null, new object[] { gear, 0d, vulnerability, 1d })!;
        Check(Residual(0.5, 0) < Residual(0, 0) && Residual(0, 0) < Residual(0, 0.5),
            "Residual character exposure must reflect equipment and vulnerability.");

        var source = SpawnItem(SpentRodId, 0);
        var nearby = SpawnItem(SpentRodId, 20);
        var second = SpawnItem(SpentRodId, 40);
        var otherRoom = GetSubmarineRoom();
        var distant = SpawnItem(SpentRodId, 0, otherRoom);
        var threatType = ModAssembly.GetType("EnhancedReactorAI.RadiationThreat", throwOnError: true)!;
        var keyType = ModAssembly.GetType("EnhancedReactorAI.ThreatKey", throwOnError: true)!;
        var placeType = ModAssembly.GetType("EnhancedReactorAI.ThreatPlace", throwOnError: true)!;
        var kindType = ModAssembly.GetType("EnhancedReactorAI.RadiationThreatKind", throwOnError: true)!;
        var levelType = ModAssembly.GetType("EnhancedReactorAI.RadiationLevel", throwOnError: true)!;
        var known = Array.CreateInstance(threatType, 4);
        known.SetValue(NewThreat(source, room, "High"), 0);
        known.SetValue(NewThreat(nearby, room, "Low"), 1);
        known.SetValue(NewThreat(second, room, "Medium"), 2);
        known.SetValue(NewThreat(distant, otherRoom, "Extreme"), 3);
        var fieldType = type.GetNestedType("ThreatField", BindingFlags.NonPublic)!;
        var field = Activator.CreateInstance(fieldType, BindingFlags.Instance | BindingFlags.NonPublic, null,
            new object[] { known, source }, null);
        var level = fieldType.GetMethod("Level", BindingFlags.Instance | BindingFlags.NonPublic)!;
        double LevelAt(Hull? location, bool carried = false, bool withTongs = false) =>
            (double)level.Invoke(field, new object?[] { location, carried, withTongs })!;
        Check(LevelAt(room) == 6 && LevelAt(otherRoom) == 8 && LevelAt(null) == 0,
            "Threats were summed within an exposure category or counted outside their known compartment.");
        Check(LevelAt(otherRoom, carried: true, withTongs: true) == 10 && LevelAt(null, carried: true, withTongs: true) == 2,
            "A carried source was omitted from a new compartment or from the exterior.");

        var patient = SpawnCharacter("assistant", 0);
        var player = SpawnCharacter("assistant", 50, player: true);
        var corpse = SpawnCharacter("assistant", -50, compartment: otherRoom);
        corpse.Kill(CauseOfDeathType.Unknown, null);
        known.SetValue(NewThreat(patient, room, "High"), 0);
        known.SetValue(NewThreat(player, room, "Extreme"), 1);
        known.SetValue(NewThreat(corpse, otherRoom, "High"), 3);
        var profileType = ModAssembly.GetType("EnhancedReactorAI.RouteProfile", throwOnError: true)!;
        foreach (string name in new[] { "Shower", "Spray" })
        {
            var profile = profileType.GetField(name, flags)!.GetValue(null)!;
            field = Activator.CreateInstance(fieldType, BindingFlags.Instance | BindingFlags.NonPublic, null,
                new object[] { known, patient, profile }, null);
            Check(Math.Abs(LevelAt(room) - 2.4) < 1e-6 && Math.Abs(LevelAt(otherRoom) - 0.2) < 1e-6,
                $"{name} should retain the medium rod and 5% of the strongest character in each room.");
        }

        object? NewThreat(Entity emitter, Hull location, string severity)
        {
            var key = Activator.CreateInstance(keyType, new object?[]
                { Enum.Parse(kindType, emitter is Character ? "GeigerDetected" : "ExposedRod"), emitter, null, Point.Zero });
            var place = Activator.CreateInstance(placeType, new object[] { location, Vector2.Zero });
            return Activator.CreateInstance(threatType, new[] { key, place, 750f, Enum.Parse(levelType, severity) });
        }
    }

    private void CharacterRadiationRoute(bool shower)
    {
        RemoveDecontaminationSupplies();
        RemoveEmergencyGear();
        var worker = SpawnCharacter("engineer", -75);
        var patient = shower ? worker : SpawnCharacter("assistant", 65);
        HoldPosition(worker);
        if (!shower) { HoldPosition(patient); }
        var supplyRoom = room.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .Where(hull => hull.Submarine == outpost && hull.WorldRect.Width >= 160 && hull.WaterPercentage < 5)
            .OrderBy(hull => Vector2.DistanceSquared(hull.WorldPosition, room.WorldPosition)).First();
        var bystander = SpawnCharacter("assistant", 0, compartment: supplyRoom);
        HoldPosition(bystander);
        var device = SpawnItem(shower ? ShowerId : SprayerId, 80);
        if (shower) { device.GetComponent<Holdable>().AttachToWall(); }
        var tank = SpawnItem(DeconsolId, 15, supplyRoom);
        ReportCharacter(worker, patient);
        ((HumanAIController)worker.AIController).ObjectiveManager.ClearForcedOrder();
        Until(() => Property(TreatmentOf(worker), "Tank") == tank, 5, "No treatment reserved the remote tank.");
        var job = TreatmentOf(worker);
        ReportCharacter(worker, bystander);
        Until(() => Field(job, "approvedPlan") != null, 4, "The worker did not plan the tank trip.");
        var previous = Field(job, "approvedPlan");
        Until(() => Field(job, "approvedPlan") != previous, 3, "The route was not reviewed after the new report.");
        Check(TreatmentOf(worker) == job && Property(Field(job, "approvedPlan"), "Exposure") is double exposure && exposure > 0 && double.IsFinite(exposure) &&
            Knows(worker, bystander), "A contaminated bystander changed the assignment or left no residual exposure.");
        Until(() => ContaminationOf(patient) <= (shower ? 1 : 0) && TreatmentOf(worker) == null, 60,
            "The worker did not finish treatment after the second report.");
        Check(tank.Condition < tank.MaxCondition, "Treatment did not use the reserved tank.");
    }

    private void ReportCharacter(Character worker, Character emitter, Submarine? scope = null)
    {
        Contaminate(emitter, 80);
        SeedPatientKnowledge(worker, emitter, scope, "Extreme", Vector2.Zero);
    }

    private void SeedPatientKnowledge(Character worker, Character emitter, Submarine? scope = null,
        string level = "Medium", Vector2? offset = null)
    {
        SeedEmitter(worker, emitter, emitter.CurrentHull, scope ?? outpost, level, offset);
    }

    private void SeedEmitter(Character worker, Entity emitter, Hull location, Submarine scope, string level, Vector2? offset = null)
    {
        Type ModType(string name) => ModAssembly.GetType("EnhancedReactorAI." + name, throwOnError: true)!;
        var key = Activator.CreateInstance(ModType("ThreatKey"), Enum.Parse(ModType("RadiationThreatKind"), "GeigerDetected"),
            emitter, null, Point.Zero);
        var place = Activator.CreateInstance(ModType("ThreatPlace"), location,
            offset ?? (emitter.WorldPosition - location.WorldPosition));
        RadiationResponse!.GetType().GetMethod("Observe", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(RadiationResponse, new object?[] { key, place, scope, new[] { worker },
                Enum.Parse(ModType("RadiationLevel"), level), 200f, Timing.TotalTimeUnpaused, null });
        Check(Knows(worker, emitter), "The worker missed a source report.");
    }

    private void TreatmentEnvironment()
    {
        // The spent rod is active on spawn. Keep the worker out of sight during SpawnItem's native frame.
        var worker = SpawnCharacter("assistant", 0, compartment: DistantPlayerRoom());
        var patient = SpawnCharacter("captain", 40, player: true);
        var other = SpawnCharacter("assistant", -40, player: true);
        var hazard = SpawnItem(SpentRodId, 50);
        worker.TeleportTo(RoomCenter(room));
        HoldPosition(worker);
        var coordinator = Field(ModUpdate.Target, "decontamination")!;
        var gate = coordinator.GetType().GetMethod("RadiationBlocker", BindingFlags.NonPublic | BindingFlags.Instance)!;
        bool Blocked() => gate.Invoke(coordinator, new object[] { worker, patient, true }) != null;
        SeedPatientKnowledge(worker, patient, outpost, "Extreme");
        SeedPatientKnowledge(worker, other, outpost, "High");
        hazard.AddTag(Active);
        Check(!Knows(worker, hazard), "The worker already knew about the unreported rod.");
        Check(!Blocked(), "A character or unknown source blocked treatment.");
        SeedEmitter(worker, hazard, room, outpost, "Medium");
        Check(!Blocked(), "Medium must remain eligible.");
        SeedEmitter(worker, hazard, room, outpost, "High");
        Check(Blocked(), "High background did not block treatment.");
        SeedEmitter(worker, hazard, room, outpost, "Extreme");
        Check(Blocked(), "Extreme background did not block treatment.");
    }

    private void ProtectedPassengerTreatment(bool withRod)
    {
        RemoveDecontaminationSupplies();
        var compartment = GetSubmarineRoom();
        var passenger = SpawnCharacter("assistant", -75, compartment: compartment);
        var patient = SpawnCharacter("assistant", 70, compartment: compartment);
        var engineer = SpawnCharacter("engineer", -125, compartment: compartment);
        var passengerStart = passenger.WorldPosition;
        var engineerStart = engineer.WorldPosition;
        passenger.IsEscorted = true;
        passenger.TeamID = CharacterTeamType.FriendlyNPC;
        foreach (var npc in new[] { passenger, patient, engineer }) { HoldPosition(npc); }
        var suit = SpawnItem(SuitId, -75, compartment);
        Check(passenger.Inventory.TryPutItem(suit, passenger, new[] { InvSlotType.OuterClothes }),
            "Could not equip the passenger's protective suit.");
        var sprayer = SpawnItem(SprayerId, -75, compartment);
        var tank = SpawnItem(DeconsolId, -75, compartment);
        Check(sprayer.OwnInventory.TryPutItem(tank, user: null), "Could not load the test sprayer.");
        var observer = SpawnCharacter("assistant", -85, player: true, compartment: compartment);
        var counter = CarryCounter(observer);
        Contaminate(patient, 40);
        Item? rod = null;
        if (withRod)
        {
            var carrier = SpawnCharacter("captain", -130, player: true, compartment: compartment);
            carrier.GodMode = true;
            rod = SpawnItem(SpentRodId, -130, compartment);
            rod.AddTag(Active);
            Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not equip the separate source.");
        }
        Until(() => Knows(passenger, patient) && Knows(engineer, patient), 6,
            "The candidates did not learn about the same patient.");
        if (rod != null) { Until(() => Knows(passenger, rod), 5, "The passenger did not learn about the carried rod."); }
        counter.Remove();
        ((HumanAIController)engineer.AIController).ObjectiveManager.ClearForcedOrder();
        ((HumanAIController)passenger.AIController).ObjectiveManager.ClearForcedOrder();
        if (rod != null)
        {
            for (int i = 0; i < 5; i++) { RunPluginUpdate(); }
            Check(TreatmentOf(passenger) == null && TreatmentOf(engineer) == null && tank.Condition == tank.MaxCondition,
                "A known carried rod did not block treatment in the patient's compartment.");
            rod.Remove();
        }
        // Retreat after the rod disappears can reverse the route costs before the first bid.
        void PositionCandidates()
        {
            if (TreatmentOf(passenger) != null || TreatmentOf(engineer) != null) { return; }
            passenger.TeleportTo(passengerStart);
            engineer.TeleportTo(engineerStart);
        }
        Until(() => Property(TreatmentOf(passenger), "Target") == patient, 8,
            "The protected passenger did not get the treatment assignment.", withRod ? PositionCandidates : null);
        Check(TreatmentOf(engineer) == null, "The unprotected engineer was assigned instead of the passenger.");
        Until(() => tank.Condition < tank.MaxCondition && ContaminationOf(patient) < 40, 20,
            "The passenger did not deliver treatment.");
    }

    private void ShowerDecontamination()
    {
        RemoveDecontaminationSupplies();
        var subject = SpawnCharacter("assistant", 0);
        var observer = SpawnCharacter("assistant", -100, player: true);
        HoldPosition(subject);
        var shower = SpawnItem(ShowerId, 80);
        shower.GetComponent<Holdable>().AttachToWall();
        var supplyRoom = room.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .Where(hull => hull.Submarine == outpost && hull.WorldRect.Width >= 160 && hull.WaterPercentage < 5)
            .OrderBy(hull => Vector2.DistanceSquared(hull.WorldPosition, room.WorldPosition)).First();
        var cabinet = SpawnItem("mediumsteelcabinet".ToIdentifier(), 0, supplyRoom);
        var tank = SpawnItem(DeconsolId, 15, supplyRoom);
        Check(cabinet.OwnInventory.TryPutItem(tank, user: null), "Could not store the separate shower tank.");
        tank.Condition = 5f;
        var counter = CarryCounter(observer);
        Contaminate(subject, 40);
        Until(() => Knows(subject, subject), 4, "The subject did not learn of their contamination.");
        counter.Remove();
        ((HumanAIController)subject.AIController).ObjectiveManager.SetForcedOrder(null);
        Until(() => tank.Condition <= 0 && TreatmentOf(subject) == null, 45,
            "The subject did not load the shower, consume the partial tank, and release the job.");
        Check(tank.ParentInventory == shower.OwnInventory && ContaminationOf(subject) is > 1 and < 30,
            $"The partial shower did not leave a treated but contaminated subject ({ContaminationOf(subject)}).");
        Check(Announced(subject, "self.detected") && !Announced(subject, "shower.finished"),
            "A partial shower should only announce the contamination.");
        var refill = SpawnItem(DeconsolId, -85);
        Until(() => ContaminationOf(subject) <= 1 && TreatmentOf(subject) == null, 25,
            "The subject did not resume the shower after new Deconsol arrived.");
        Check(refill.Condition < refill.MaxCondition && refill.ParentInventory == shower.OwnInventory &&
            tank.ParentInventory == null && shower.GetComponent<Controller>().User == null,
            "The shower did not consume the replacement, discard the empty tank, and release the controller.");
        Check(!Knows(subject, subject), "Shower completion did not clear the source from radiation knowledge.");
        Until(() => Announced(subject, "shower.finished"), 2, "The patient did not announce a completed shower.");
        HoldPosition(subject);
        CarryCounter(observer);
        Contaminate(subject, 40);
        Until(() => Knows(subject, subject), 5, "A new contamination did not start a new alert after the shower.");
    }

    private void PassengerShowerRoute()
    {
        Hull start = GetSubmarineRoom();
        var passenger = SpawnCharacter("assistant", 0, compartment: start);
        passenger.TeamID = CharacterTeamType.FriendlyNPC;
        passenger.IsEscorted = true;
        HoldPosition(passenger);
        var ai = (HumanAIController)passenger.AIController;
        var idle = ai.ObjectiveManager.GetObjective<AIObjectiveIdle>();
        idle.Behavior = AIObjectiveIdle.BehaviorType.StayInHull;
        idle.TargetHull = start;
        // A filtered run starts immediately after round creation, before native paths settle.
        (Hull End, Hull Blocked) FindTankRoute() => start.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .Where(hull => hull.Submarine == start.Submarine && hull.WaterPercentage < 5 && hull.WorldRect.Width > 100)
            .SelectMany(end => FindPath(end).Nodes.Select(point => point.CurrentHull).OfType<Hull>()
                .Where(hull => hull != start && hull != end && hull.WorldRect.Width > 100).Distinct()
                .Select(blocked => (End: end, Blocked: blocked)))
            .FirstOrDefault(pair => !FindPath(pair.End).Unreachable && FindPath(pair.End, pair.Blocked).Unreachable);
        var route = FindTankRoute();
        for (int attempt = 0; route.End == null && attempt < 20; attempt++)
        {
            Advance(0.25f);
            route = FindTankRoute();
        }
        if (route.End == null) { throw new InvalidOperationException("No tank route with a mandatory intermediate hull after 5 seconds."); }
        var (tankRoom, intermediate) = route;
        var witness = SpawnCharacter("assistant", -30, compartment: intermediate);
        HoldPosition(witness);
        EquipRadio(witness, intermediate, 31);
        EquipRadio(passenger, start, 31);
        var observer = SpawnCharacter("assistant", 30, player: true, compartment: start);
        var counter = CarryCounter(observer);
        var shower = SpawnItem(ShowerId, 65, start);
        shower.GetComponent<Holdable>().AttachToWall();
        var tank = SpawnItem(DeconsolId, 0, tankRoom);
        Contaminate(passenger, 40);
        Until(() => Knows(passenger, passenger), 4, "The passenger did not recognize their own contamination.");
        counter.Remove();
        ai.ObjectiveManager.ClearForcedOrder();
        Until(() => Property(TreatmentOf(passenger), "Tank") == tank, 6, null);
        if (Property(TreatmentOf(passenger), "Tank") != tank)
        {
            var decon = Field(ModUpdate.Target, "decontamination")!;
            var getPlan = decon.GetType().GetMethod("FindPlan", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var blocker = decon.GetType().GetMethod("AssignmentBlocker", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var canUseShower = decon.GetType().GetMethod("CanUseShower", BindingFlags.Static | BindingFlags.NonPublic)!;
            Check(false, $"The passenger did not reserve the tank while its route was safe. " +
                $"Blocker={blocker.Invoke(decon, new object[] { passenger })}, " +
                $"shower={canUseShower.Invoke(null, new object[] { passenger, shower })}, " +
                $"plan={getPlan.Invoke(decon, new object?[] { passenger, passenger, true, null, null })}, " +
                $"objective={ai.ObjectiveManager.CurrentObjective?.GetType().Name}, " +
                $"unreachable={ai.UnreachableHulls.Contains(tankRoom)}, tracks={DescribeRadiationTracks()}, " +
                $"rooms={string.Join(", ", FindPath(tankRoom).Nodes.Select(node => node.CurrentHull).Distinct().Select(hull =>
                    hull == null ? "outside" : $"{hull.ID}/O2={hull.OxygenPercentage}/P={hull.LethalPressure}/unsafe={ai.UnsafeHulls.Contains(hull)}"))}.");
        }
        var job = TreatmentOf(passenger);
        var path = FindPath(tankRoom);
        ai.PathSteering.SetPath(path.Nodes.Last().SimPosition, path);
        var rod = SpawnItem(SpentRodId, 0, intermediate);
        rod.AddTag(Active);
        Until(() => Knows(passenger, rod) && TreatmentOf(passenger) != job, 4,
            "Learning of a rod along the route did not release the unsafe shower assignment.");
        Check(passenger.CurrentHull != intermediate && tank.GetRootInventoryOwner() != passenger,
            "The passenger crossed the hazardous compartment to pick up the remote tank.");
        var localTank = SpawnItem(DeconsolId, -45, start);
        Until(() => ContaminationOf(passenger) <= 1, 25, "The passenger did not resume treatment using the safe supply.");
        Check(localTank.ParentInventory?.Owner == shower && tank.ParentInventory == null,
            "The shower did not use the tank with a safe route.");

        SteeringPath FindPath(Hull end, Hull? blocked = null) =>
            ai.PathSteering.PathFinder.FindPath(passenger.SimPosition,
                Submarine.GetRelativeSimPositionFromWorldPosition(RoomCenter(end), start.Submarine, end.Submarine),
                start.Submarine, startHull: start,
                nodeFilter: node => node.Waypoint.CurrentHull is { } room &&
                    room.Submarine == start.Submarine && room != blocked && room.OxygenPercentage > 35 &&
                    room.WaterPercentage < 50 && room.LethalPressure <= 0 && !ai.UnsafeHulls.Contains(room),
                endNodeFilter: node => node.Waypoint.CurrentHull == end);
    }

    private void PassengerSprayTreatment()
    {
        Hull compartment = GetSubmarineRoom();
        var passenger = SpawnCharacter("engineer", 115, compartment: compartment);
        var patient = SpawnCharacter("assistant", 60, compartment: compartment);
        var crew = SpawnCharacter("assistant", -55, compartment: compartment);
        foreach (var escorted in new[] { passenger, patient })
        {
            escorted.IsEscorted = true;
            escorted.TeamID = CharacterTeamType.FriendlyNPC;
        }
        HoldPosition(passenger);
        HoldPosition(patient);
        HoldPosition(crew);
        var sprayer = SpawnItem(SprayerId, -55, compartment);
        var tank = SpawnItem(DeconsolId, -45, compartment);
        Check(sprayer.OwnInventory.TryPutItem(tank, user: null), "Could not load the sprayer.");
        var observer = SpawnCharacter("assistant", -120, player: true, compartment: compartment);
        var counter = CarryCounter(observer);
        Contaminate(patient, 40);
        Until(() => Knows(crew, patient) && Knows(passenger, patient), 5,
            "The passenger and the crew member did not receive the same contamination warning.");
        counter.Remove();
        ((HumanAIController)passenger.AIController).ObjectiveManager.ClearForcedOrder();
        Until(() => Property(TreatmentOf(passenger), "Target") == patient, 5,
            "The available passenger did not accept the other passenger for treatment.");
        Check(TreatmentOf(crew) == null, "The crew member ignored a forced order to spray.");
        Until(() => tank.Condition < tank.MaxCondition && ContaminationOf(patient) < 40, 20,
            "The passenger did not deliver a treatment dose to the other passenger.");
    }

    private void SprayDecontamination()
    {
        RemoveDecontaminationSupplies();
        var worker = SpawnCharacter("engineer", -85);
        var subject = SpawnCharacter("assistant", 55);
        var observer = SpawnCharacter("assistant", -135, player: true);
        HoldPosition(worker);
        HoldPosition(subject);
        var sprayer = SpawnItem(SprayerId, -55);
        var incompatible = SpawnItem("ethanol".ToIdentifier(), -75);
        Check(sprayer.OwnInventory.TryPutItem(incompatible, worker), "Could not load the incompatible scenario tank.");
        var tank = SpawnItem(DeconsolId, -100);
        tank.Condition = 5f;
        var counter = CarryCounter(observer);
        Contaminate(subject, 40);
        Until(() => Knows(worker, subject), 5, "The engineer did not learn which NPC was contaminated.");
        counter.Remove();
        ((HumanAIController)worker.AIController).ObjectiveManager.SetForcedOrder(null);
        Until(() => tank.Condition <= 0 && TreatmentOf(worker) == null, 20,
            "The engineer did not replace the first tank and suspend work when it emptied.");
        Check(incompatible.ParentInventory == null && ContaminationOf(subject) is > 0 and < 30,
            $"The first tank did not drop the incompatible load and reduce contamination ({ContaminationOf(subject)}).");
        Check(Announced(worker, "spray.started") && !Announced(worker, "spray.finished"),
            "The engineer did not give the correct announcements for a partial dose.");
        var refill = SpawnItem(DeconsolId, -85);
        Until(() => ContaminationOf(subject) <= 0 && TreatmentOf(worker) == null, 25,
            "The engineer did not complete treatment after refilling the sprayer.");
        Check(refill.Condition < refill.MaxCondition && tank.ParentInventory == null && !Knows(worker, subject) &&
            sprayer.GetRootInventoryOwner() != worker, "The completed job did not clear the threat or put equipment away.");
        Until(() => Announced(worker, "spray.finished"), 2, "The engineer did not announce completed treatment.");
    }

    private void DoorSpray(bool close, bool stepBack = false)
    {
        RemoveDecontaminationSupplies();
        RemoveEmergencyGear();
        var gap = Gap.GapList.Where(g => g.Submarine == Submarine.MainSub && g.IsRoomToRoom && g.IsHorizontal &&
            g.ConnectedDoor is { Impassable: false } && g.linkedTo.OfType<Hull>().Count() == 2 &&
            g.linkedTo.OfType<Hull>().All(h => h.WorldRect.Width > 185 && h.WaterPercentage < 5 &&
                Math.Abs(RoomCenter(h).Y - g.WorldPosition.Y) < 40))
            .OrderByDescending(g => g.linkedTo.OfType<Hull>().Min(h => h.WorldRect.Width)).First();
        var rooms = gap.linkedTo.OfType<Hull>().OrderBy(h => h.WorldPosition.X).ToArray();
        var door = gap.ConnectedDoor;
        bool original = door.IsOpen;
        try
        {
            bool open = true;
            bool SetDoor(bool condition)
            {
                door.ShouldBeOpen = door.IsOpen = open;
                door.OpenState = open ? 1 : 0;
                return condition;
            }
            // Override the submarine's automatic door circuit for the duration of this check.
            Until(() => SetDoor(gap.Open >= 0.99f), 3, "Door did not open.");
            float x = gap.WorldPosition.X - rooms[0].WorldPosition.X - 70;
            var worker = SpawnCharacter("engineer", x, compartment: rooms[0]);
            HoldPosition(worker);
            var patient = SpawnCharacter("captain", gap.WorldPosition.X - rooms[1].WorldPosition.X + 65,
                player: true, compartment: rooms[1]);
            worker.TeamID = patient.TeamID;
            var device = SpawnItem(SprayerId, x, rooms[0]);
            var tank = SpawnItem(DeconsolId, x, rooms[0]);
            Check(device.OwnInventory.TryPutItem(tank, worker) && worker.Inventory.TryPutItem(device, worker, Hands),
                "Could not equip the sprayer.");
            ReportCharacter(worker, patient, Submarine.MainSub);
            ((HumanAIController)worker.AIController).ObjectiveManager.ClearForcedOrder();
            Until(() => SetDoor(tank.Condition < tank.MaxCondition && ContaminationOf(patient) < 79), 6,
                "No dose across the opening.");
            Check(worker.CurrentHull != patient.CurrentHull, "The worker crossed the door to spray.");
            if (close)
            {
                open = false;
                Until(() => SetDoor(gap.Open <= 0.01f), 2, "Door did not close.");
                float charge = tank.Condition;
                Until(() => SetDoor(false), 0.3f, null);
                Check(gap.Open <= 0.01f && tank.Condition == charge, "Spent charge through a closed door.");
                open = true;
            }
            if (stepBack)
            {
                var job = TreatmentOf(worker);
                float charge = tank.Condition;
                worker.TeleportTo(new Vector2(gap.WorldPosition.X + 24, worker.WorldPosition.Y));
                Check(worker.CurrentHull == patient.CurrentHull, "Worker did not enter the patient's compartment.");
                Until(() => SetDoor(worker.CurrentHull == rooms[0] && tank.Condition < charge), 5,
                    "Worker failed to spray after stepping back through the door.");
                Check(TreatmentOf(worker) == job, "Stepping back lost the assignment.");
            }
            Until(() => SetDoor(ContaminationOf(patient) <= 0 && !Knows(worker, patient)), 16, "Spray did not finish.");
        }
        finally
        {
            door.ShouldBeOpen = door.IsOpen = original;
            door.OpenState = original ? 1 : 0;
        }
    }

    private void KnownCorpse(bool delayedEmitter)
    {
        ResetRadiationResponse();
        var worker = SpawnCharacter("assistant", -70);
        var other = SpawnCharacter("assistant", -110);
        HoldPosition(worker);
        HoldPosition(other);
        var patient = SpawnCharacter("captain", 0, player: true);
        ReportCharacter(worker, patient);
        Check(Knows(other, patient), "The second listener did not receive the living report.");
        var known = KnowledgeOf(other, patient);
        var distant = Hull.HullList.Where(h => h.Submarine == outpost && h.WaterPercentage < 5 && h.WorldRect.Width > 180)
            .OrderByDescending(h => Vector2.DistanceSquared(h.WorldPosition, room.WorldPosition)).First();
        patient.TeleportTo(RoomCenter(distant));
        Advance(0.1f);
        patient.Kill(CauseOfDeathType.Unknown, null);
        Decontaminate(patient);
        Advance(0.5f);
        Check(KnownRoom(worker, patient) == distant && KnownRoom(other, patient) == distant &&
            ReferenceEquals(known, KnowledgeOf(other, patient)) && Property(Property(known, "PlanningPlace"), "Room") == distant,
            "Death lost the existing location report.");
        if (delayedEmitter)
        {
            var item = new Item(ItemPrefab.Prefabs["corpseirradiator2".ToIdentifier()], patient.Position, patient.Submarine);
            items.Add(item);
            Check(patient.Inventory.TryPutItem(item, patient, new[] { InvSlotType.HealthInterface }), "Missing corpse emitter.");
        }
        Advance(2.5f);
        Check(Knows(worker, patient) == delayedEmitter && Knows(other, patient) == delayedEmitter,
            "Corpse memory does not match the actual emitter.");
    }

    private enum PlayerCase { Rod, Tongs, Collapse, Wakes, MidDeath, Awake, Unconscious, Visitor, Dies, Left, Right, Blocked, Inaccessible }

    private void PlayerSpray(PlayerCase mode)
    {
        RemoveDecontaminationSupplies();
        RemoveEmergencyGear();
        bool body = mode is PlayerCase.Left or PlayerCase.Right;
        var rung = WayPoint.WayPointList.First(p => p.Ladders != null && p.CurrentHull?.Submarine == outpost &&
            p.CurrentHull.WorldRect.Width > 1000 && p.WorldPosition.Y - RoomCenter(p.CurrentHull).Y is > 140 and < 180);
        var hull = body ? rung.CurrentHull : room;
        float x = body ? rung.WorldPosition.X - hull.WorldPosition.X : 50;
        float side = mode == PlayerCase.Right ? 1 : -1;
        var worker = SpawnCharacter("engineer", x + side * 135, compartment: hull);
        HoldPosition(worker);
        var patient = SpawnCharacter("captain", x, player: true, compartment: hull);
        if (mode != PlayerCase.Visitor) { worker.TeamID = patient.TeamID; }
        var device = SpawnItem(SprayerId, x + side * 120, hull);
        var tank = SpawnItem(DeconsolId, x + side * 120, hull);
        Check(device.OwnInventory.TryPutItem(tank, worker) && worker.Inventory.TryPutItem(device, worker, Hands),
            "Could not prepare the player's treatment.");
        Item? emitter = null;
        if (body)
        {
            KillPatient();
            Advance(3);
            patient.AnimController.BodyInRest = true;
        }
        else
        {
            Contaminate(patient, 40);
            if (mode == PlayerCase.Unconscious) { patient.Oxygen = -40; }
        }
        Character? observer = null;
        if (mode == PlayerCase.Left)
        {
            // The observer falls through the hatch before a fresh pulse can reach the body.
            SeedPatientKnowledge(worker, patient);
        }
        else
        {
            observer = SpawnCharacter("assistant", x - side * 90, player: true, compartment: hull);
            var counter = CarryCounter(observer);
            Until(() => Knows(worker, patient), 5, "Missing player contamination report.");
            counter.Remove();
        }
        if (mode != PlayerCase.Rod) { ((HumanAIController)worker.AIController).ObjectiveManager.ClearForcedOrder(); }
        if (mode is PlayerCase.Rod or PlayerCase.Tongs)
        {
            if (mode == PlayerCase.Tongs)
            {
                Until(() => tank.Condition < tank.MaxCondition && ContaminationOf(patient) < 37, 5, "No initial dose.");
            }
            var rod = SpawnItem(SpentRodId, x, hull);
            rod.AddTag(Active);
            var grip = mode == PlayerCase.Rod ? rod : SpawnItem(TongsId, x, hull);
            Check(patient.Inventory.TryPutItem(grip, patient, Hands) &&
                (grip == rod || grip.OwnInventory.TryPutItem(rod, patient)), "Could not equip the patient's rod.");
            if (mode == PlayerCase.Rod) { ((HumanAIController)worker.AIController).ObjectiveManager.ClearForcedOrder(); }
            float charge = tank.Condition;
            Advance(2);
            Check(TreatmentOf(worker) == null && tank.Condition == charge, "The worker sprayed a rod carrier.");
            rod.Remove();
            Until(() => tank.Condition < charge, 10, "Treatment did not resume after removing the rod.");
            return;
        }
        if (mode == PlayerCase.Visitor)
        {
            Advance(3);
            Check(TreatmentOf(worker) == null && tank.Condition == tank.MaxCondition &&
                ContaminationOf(patient) > 0, "An allied visitor was treated as crew.");
            return;
        }
        Until(() => Property(TreatmentOf(worker), "Target") == patient, 5, "No treatment for the captain.");
        var job = TreatmentOf(worker);
        if (mode == PlayerCase.Dies) { KillPatient(); }
        if (mode is PlayerCase.Collapse or PlayerCase.Wakes or PlayerCase.MidDeath)
        {
            Until(() => tank.Condition < tank.MaxCondition && ContaminationOf(patient) < 37, 5, "No initial dose.");
            if (mode == PlayerCase.MidDeath) { KillPatient(); }
            else
            {
                patient.Oxygen = -40;
                Until(() => patient.IsUnconscious, 1, "The player did not collapse.");
                float charge = tank.Condition;
                Until(() => tank.Condition < charge, 4, "Spraying stopped after collapse.");
                if (mode == PlayerCase.Wakes)
                {
                    patient.Oxygen = 100;
                    Until(() => !patient.IsUnconscious, 2, "Player did not wake.");
                }
            }
            Check(TreatmentOf(worker) == job, "The posture change replaced the assignment.");
        }
        if (mode is PlayerCase.Blocked or PlayerCase.Inaccessible)
        {
            // Keep the bystander between the nozzle and the patient while the worker adjusts aim.
            var origin = patient.WorldPosition;
            worker.TeleportTo(origin - new Vector2(145, 0));
            observer!.TeleportTo(origin - new Vector2(35, 0));
            bool changedAim = false;
            Until(() =>
            {
                changedAim |= (int)Field(job, "aimIndex")! != 0;
                if (mode == PlayerCase.Inaccessible)
                {
                    if (Vector2.Distance(worker.WorldPosition, origin - new Vector2(145, 0)) > 8)
                    {
                        worker.TeleportTo(origin - new Vector2(145, 0));
                    }
                }
                return TreatmentOf(worker) != job || changedAim && mode == PlayerCase.Blocked;
            }, 8, null);
            Check(changedAim && tank.Condition == tank.MaxCondition && observer.LastDamageSource != device,
                "The worker used Deconsol through a bystander or never adjusted aim.");
            if (mode == PlayerCase.Inaccessible)
            {
                Check(TreatmentOf(worker) == null && Knows(worker, patient) && ContaminationOf(patient) > 0,
                    "The blocked worker did not defer the patient.");
                return;
            }
            observer.TeleportTo(origin + new Vector2(125, 0));
        }
        Until(() =>
        {
            if (mode == PlayerCase.Unconscious) { patient.Oxygen = -40; }
            return TreatmentOf(worker) != job;
        }, 25, null);
        Until(() => Announced(worker, "spray.finished"), 2, null);
        Check(ContaminationOf(patient) <= 0 && emitter?.Removed != false && !Knows(worker, patient) &&
            tank.Condition < tank.MaxCondition && tank.Condition > 75 && Announced(worker, "spray.finished"),
            $"Incomplete treatment, contamination {ContaminationOf(patient)}, tank {tank.Condition}, " +
            $"rest {patient.AnimController.BodyInRest}, emitter removed {emitter?.Removed}, source {patient.LastDamageSource}.");

        void KillPatient()
        {
            patient.Kill(CauseOfDeathType.Unknown, null);
            emitter = new Item(ItemPrefab.Prefabs["corpseirradiator2".ToIdentifier()], patient.Position, patient.Submarine);
            items.Add(emitter);
            Check(patient.Inventory.TryPutItem(emitter, patient, new[] { InvSlotType.HealthInterface }), "Missing emitter.");
        }
    }

    private void CorpseDecontamination()
    {
        RemoveDecontaminationSupplies();
        var worker = SpawnCharacter("engineer", -85);
        var subject = SpawnCharacter("assistant", 55);
        HoldPosition(worker);
        subject.Kill(CauseOfDeathType.Unknown, null);
        var emitter = new Item(ItemPrefab.Prefabs["corpseirradiator2".ToIdentifier()], subject.Position, subject.Submarine);
        items.Add(emitter);
        Check(subject.Inventory.TryPutItem(emitter, subject, new[] { InvSlotType.HealthInterface }),
            "Could not put the ER emitter on the corpse.");
        var sprayer = SpawnItem(SprayerId, -55);
        var tank = SpawnItem(DeconsolId, -80);
        Check(sprayer.OwnInventory.TryPutItem(tank, worker), "Could not load the scenario sprayer.");
        // Place the counter beyond the patient on the side opposite the sprayer after the ragdoll falls.
        Advance(0.75f);
        var observer = SpawnCharacter("assistant", subject.WorldPosition.X - room.WorldPosition.X + 80, player: true);
        var counter = CarryCounter(observer);
        Until(() => Knows(worker, subject), 5, failure: null);
        TraceCounter("corpse", worker, observer, counter, subject);
        Check(Knows(worker, subject), "The engineer did not recognize the contaminated corpse. " +
            $"Observer-to-corpse distance at timeout: {Vector2.Distance(observer.WorldPosition, subject.WorldPosition):F1}.");
        counter.Remove();
        ((HumanAIController)worker.AIController).ObjectiveManager.SetForcedOrder(null);
        Until(() => emitter.Removed && TreatmentOf(worker) == null, 20,
            "The engineer did not decontaminate the radiating corpse.");
        Check(tank.Condition < tank.MaxCondition && !Knows(worker, subject),
            "The corpse was cleared without a dose or remained in radiation knowledge.");
    }

    private void MutualDecontamination()
    {
        RemoveDecontaminationSupplies();
        // This scenario starts with two complete treatment kits and tests mutual treatment in one room.
        RemoveEmergencyGear();
        var first = SpawnCharacter("engineer", -75);
        var second = SpawnCharacter("assistant", 75);
        var observer = SpawnCharacter("assistant", -155, player: true);
        HoldPosition(first);
        HoldPosition(second);
        var counter = CarryCounter(observer);
        Contaminate(first, 42);
        Until(() => Knows(second, first), 5, "The second NPC did not learn which character emitted.");
        // Give the second reading its own counter history and keep it outside the other emitter's range.
        counter.Remove();
        observer.TeleportTo(RoomCenter(room) + new Vector2(190, 0));
        Contaminate(second, 42);
        counter = CarryCounter(observer);
        Until(() => Knows(first, second), 5, "The first NPC did not learn which character emitted.");
        observer.Remove();
        counter.Remove();
        foreach (var npc in new[] { first, second })
        {
            var sprayer = SpawnItem(SprayerId, npc == first ? -75 : 75);
            var tank = SpawnItem(DeconsolId, npc == first ? -75 : 75);
            Check(sprayer.OwnInventory.TryPutItem(tank, npc) &&
                npc.Inventory.TryPutItem(sprayer, npc, new[] { InvSlotType.Any }), "Could not equip a mutual treatment kit.");
        }
        ((HumanAIController)first.AIController).ObjectiveManager.ClearForcedOrder();
        ((HumanAIController)second.AIController).ObjectiveManager.ClearForcedOrder();
        Until(() =>
        {
            KeepInTreatmentArea();
            return TreatmentOf(first) != null && TreatmentOf(second) != null;
        }, 4,
            "The contaminated NPCs waited instead of offering mutual treatment.");
        Until(() =>
        {
            KeepInTreatmentArea();
            return ContaminationOf(first) <= 0 && ContaminationOf(second) <= 0;
        }, 20, null);
        Check(ContaminationOf(first) <= 0 && ContaminationOf(second) <= 0,
            $"The two NPCs did not finish mutual treatment ({ContaminationOf(first)}, {ContaminationOf(second)} contamination remains).");

        // Keep this fixture focused on reciprocal assignments and spray effects rather than moving-target navigation.
        void KeepInTreatmentArea()
        {
            KeepInPlace(first, -75);
            KeepInPlace(second, 75);
        }

        void KeepInPlace(Character npc, float offset)
        {
            Vector2 position = RoomCenter(room) + new Vector2(offset, 0);
            if (npc.CurrentHull != room || Math.Abs(npc.WorldPosition.X - position.X) > 25 || npc.IsClimbing)
            {
                npc.TeleportTo(position);
            }
        }
    }

    private void DecontaminationHandoff()
    {
        RemoveDecontaminationSupplies();
        var engineer = SpawnCharacter("engineer", -195);
        var helper = SpawnCharacter("assistant", -65);
        var subject = SpawnCharacter("assistant", 70);
        var observer = SpawnCharacter("assistant", 120, player: true);
        foreach (var npc in new[] { engineer, helper, subject }) { HoldPosition(npc); }
        var sprayer = SpawnItem(SprayerId, -55);
        var tank = SpawnItem(DeconsolId, -55);
        Check(sprayer.OwnInventory.TryPutItem(tank, user: null), "Could not prepare the shared sprayer.");
        var counter = CarryCounter(observer);
        Contaminate(subject, 65);
        Until(() => Knows(engineer, subject) && Knows(helper, subject), 5, "The responders did not hear the warning.");
        counter.Remove();
        observer.Remove();
        ((HumanAIController)engineer.AIController).ObjectiveManager.ClearForcedOrder();
        ((HumanAIController)helper.AIController).ObjectiveManager.ClearForcedOrder();
        Until(() => Property(TreatmentOf(helper), "Target") == subject, 5,
            "The assistant with lower subjective threat did not get the treatment assignment.", () =>
            {
                if (TreatmentOf(engineer) != null || TreatmentOf(helper) != null) { return; }
                engineer.TeleportTo(RoomCenter(room) + new Vector2(-195, 0));
                helper.TeleportTo(RoomCenter(room) + new Vector2(-65, 0));
            });
        Check(TreatmentOf(engineer) == null, "Two responders accepted the same treatment.");
        HoldPosition(helper);
        Until(() => TreatmentOf(helper) == null && Property(TreatmentOf(engineer), "Target") == subject, 8,
            "The engineer did not take over when the assistant received an order.");
        var fire = new FireSource(RoomCenter(room), room) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            Until(() => TreatmentOf(engineer) == null, 2, "Fire did not interrupt the engineer's treatment.");
            Check(ContaminationOf(subject) > 0, "An interrupted treatment was reported as completed.");
        }
        finally { fire.Remove(); }
    }

    private void DecontaminationStock()
    {
        RemoveDecontaminationSupplies();
        var stock = ModAssembly.GetType("EnhancedReactorAI.OutpostEquipment", throwOnError: true)!
            .GetMethod("Stock", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cabinet = SpawnItem("mediumsteelcabinet".ToIdentifier(), -70);
        cabinet.AddTag("engcab".ToIdentifier());
        var sprayer = SpawnItem(SprayerId, 0);
        Stock();
        var tanks = cabinet.OwnInventory.AllItems.Where(item => item.Prefab.Identifier == DeconsolId).ToArray();
        Check(tanks.Length == 1 && !cabinet.OwnInventory.AllItems.Any(item => item.Prefab.Identifier == SprayerId),
            "An empty sprayer should cause only a tank to be stocked.");
        sprayer.Remove();
        Stock();
        Check(cabinet.OwnInventory.AllItems.Count(item => item.Prefab.Identifier == SprayerId) == 1 &&
            cabinet.OwnInventory.AllItems.Count(item => item.Prefab.Identifier == DeconsolId) == 1,
            "An existing loose tank should cause only a sprayer to be stocked.");
        Stock();
        Check(cabinet.OwnInventory.AllItems.Count(item => item.Prefab.Identifier == SprayerId ||
            item.Prefab.Identifier == DeconsolId) == 2, "Stock duplicated the starter kit.");

        void Stock()
        {
            var supplies = cabinet.OwnInventory.AllItems.Append(cabinet).Append(sprayer).Where(item => !item.Removed).ToArray();
            stock.Invoke(null, new object[] { supplies, outpost });
            Entity.Spawner.Update(createNetworkEvents: false);
            items.AddRange(cabinet.OwnInventory.AllItems.Where(item => !items.Contains(item)));
        }
    }

    private static float ContaminationOf(Character subject) => subject.CharacterHealth.GetAfflictionStrengthByIdentifier(Contamination);

    private static bool Announced(Character speaker, string line) =>
        typeof(Character).GetField("prevAiChatMessages", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(speaker) is IDictionary sent &&
        sent.Contains(("enhancedreactorai.decon." + line).ToIdentifier());

    private object? TreatmentOf(Character worker) =>
        (Field(Field(ModUpdate.Target, "decontamination"), "jobs") as IDictionary)?[worker];

    private void RemoveDecontaminationSupplies()
    {
        Advance(4);
        foreach (Item item in Item.ItemList.Where(item => item.Submarine == outpost &&
            (item.Prefab.Identifier == ShowerId || item.Prefab.Identifier == SprayerId ||
             item.Prefab.Identifier == DeconsolId)).ToArray())
        {
            if (!item.Removed) { item.Remove(); }
        }
    }
}
