using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class OutpostResponse
{
    private const float UpdateInterval = 0.25f;
    private const float WarningSeconds = 2f;
    private const float ConfirmedExposure = 3f;
    private const float PursuitSeconds = 35f;
    private const float AttributionAfterDrop = 12f;
    private static readonly Identifier Warning = "enhancedreactorai.warning".ToIdentifier();
    private static readonly Identifier[] WarningLines =
    {
        Warning,
        "enhancedreactorai.warning.crate".ToIdentifier(),
        "enhancedreactorai.warning.leave".ToIdentifier()
    };

    private readonly Dictionary<Item, Incident> incidents = new();
    private readonly Dictionary<Character, Suspect> suspects = new();
    private readonly Dictionary<Character, NpcTask> tasks = new();
    private readonly Dictionary<Character, EngineerCleanup> cleanups = new();
    private readonly Dictionary<Character, AIObjectiveGoTo> merchantOrders = new();
    private readonly Dictionary<Item, double> safeAgain = new();
    private readonly RadiationCasualties casualties = new();
    private readonly ThreatEvents events;
    private readonly RadiationThreats threats;
    private readonly ThreatAvoidance avoidance;
    private readonly ProtectionGear protection;
    private readonly FirefighterPreference firefighterPreference;
    private readonly CleanupAssignments cleanupAssignments;
    private readonly IndirectRadiationResponse radiation;
    private Submarine? outpost;
    private float untilUpdate;
    private double lastUpdateAt;
    private double nextStockAttempt;
    private bool stockAttempted;

    internal OutpostResponse(ThreatEvents events, RadiationThreats threats, ThreatAvoidance avoidance,
        FirefighterPreference firefighterPreference, CleanupAssignments cleanupAssignments, ProtectionGear protection,
        IndirectRadiationResponse radiation)
    {
        this.events = events;
        this.threats = threats;
        this.avoidance = avoidance;
        this.protection = protection;
        this.firefighterPreference = firefighterPreference;
        this.cleanupAssignments = cleanupAssignments;
        this.radiation = radiation;
        events.Raised += React;
    }

    internal void Update(float deltaTime)
    {
        untilUpdate -= deltaTime;
        if (untilUpdate > 0f) { return; }
        untilUpdate = UpdateInterval;
        double now = Timing.TotalTimeUnpaused;
        if (now == lastUpdateAt) { return; }
        float elapsed = (float)Math.Clamp(now - lastUpdateAt, 0, 0.5);
        lastUpdateAt = now;

        var session = GameMain.GameSession;
        Submarine? station = Level.IsLoadedOutpost ? Level.Loaded?.StartOutpost : null;
        if (session is not { RoundEnding: false } || station?.Info.IsOutpost != true)
        {
            if (outpost != null) { Reset(); }
            return;
        }
        if (outpost != station)
        {
            Reset();
            outpost = station;
            // Let normal NPC inventories and auto-filled cabinets initialize first.
            nextStockAttempt = now + 3;
        }

        var stationThreats = threats.Rods.Values.Where(rod => rod.Room?.Submarine == station).ToArray();
        Item[] activeRods = stationThreats.Select(rod => rod.Rod).ToArray();
        Item[]? items = null;
        if (!stockAttempted && now >= nextStockAttempt && Entity.Spawner != null)
        {
            items = GetStationItems(station);
            OutpostEquipment.Stock(items, station);
            stockAttempted = true;
        }
        foreach (Item removed in incidents.Keys.Where(rod => rod.Removed).ToArray())
        {
            incidents.Remove(removed);
            safeAgain.Remove(removed);
        }
        var exposed = activeRods.ToHashSet();
        foreach (Item rod in incidents.Keys.Where(rod => !exposed.Contains(rod)).ToArray())
        {
            if (safeAgain.TryAdd(rod, now + 3)) { continue; }
            if (now >= safeAgain[rod])
            {
                incidents.Remove(rod);
                safeAgain.Remove(rod);
            }
        }
        foreach (var entry in suspects.ToArray())
        {
            if (entry.Key.Removed || entry.Key.IsDead || entry.Key.IsHandcuffed || now >= entry.Value.Expires)
            {
                suspects.Remove(entry.Key);
            }
        }
        if (activeRods.Length == 0 && suspects.Count == 0 && tasks.Count == 0 && cleanups.Count == 0 &&
            !avoidance.HasTasks(AvoidanceMode.OutpostRod))
        {
            firefighterPreference.Reset(FireScope.Outpost);
            RestoreMerchantOrders(Array.Empty<Character>());
            UpdateCasualties(session.Campaign, now);
            return;
        }

        items ??= GetStationItems(station);
        var residents = station.Info.GetOutpostNPCs().ToHashSet();
        Character[] staff = Character.CharacterList.Where(npc => IsStaff(npc, station, residents)).ToArray();
        firefighterPreference.Update(FireScope.Outpost, stationThreats.Select(rod => rod.Room).OfType<Hull>()
            .Where(room => room.FireSources.Count != 0).ToHashSet(), staff.Where(npc => !npc.IsEscorted));
        items = items.Where(item => !firefighterPreference.IsSuitReserved(item)).ToArray();
        Character[] possibleVictims = activeRods.Length == 0 ? Array.Empty<Character>() :
            Character.CharacterList.Where(npc => npc.IsBot && !npc.Removed && !npc.IsDead &&
                !npc.IsInstigator && (npc.TeamID == CharacterTeamType.FriendlyNPC || IsMerchant(npc)) &&
                npc.CurrentHull?.Submarine == station).ToArray();
        foreach (var source in stationThreats)
        {
            Item rod = source.Rod;
            safeAgain.Remove(rod);
            if (!incidents.TryGetValue(rod, out var incident))
            {
                incidents.Add(rod, incident = new Incident(new(source.Description.Key, events)));
            }
            TrackCarrier(source, incident, staff, session.Campaign, now, elapsed);
            TrackVictimContacts(source, incident, possibleVictims, now);
        }
        UpdateCasualties(session.Campaign, now);

        AssignEngineers(activeRods, staff, items, station, now);
        // The worker must be able to collect the suit selected before picking up the rod.
        if (cleanups.Count != 0)
        {
            items = items.Where(item => !cleanupAssignments.ReservesSuit(item)).ToArray();
        }
        var addressedSuspects = new HashSet<Character>();
        foreach (Character npc in staff)
        {
            if (firefighterPreference.HasFireWork(npc))
            {
                StopTask(npc);
                SuspendMerchantOrder(npc);
                continue;
            }
            if (cleanups.ContainsKey(npc))
            {
                SuspendMerchantOrder(npc);
                continue;
            }
            if (npc.IsSecurity && RespondAsGuard(npc, activeRods, items, addressedSuspects, now)) { continue; }
            Retreat(npc, station, activeRods, items, now);
        }
        foreach (Character npc in tasks.Keys.Concat(avoidance.Responders(AvoidanceMode.OutpostRod))
            .Where(npc => !staff.Contains(npc)).ToArray())
        {
            StopTask(npc);
        }
        RestoreMerchantOrders(staff);
    }

    internal void Reset(bool keepStock = false)
    {
        foreach (var npc in tasks.Keys.ToArray()) { StopCleanupMovement(npc); }
        foreach (var cleanup in cleanups.Values) { cleanupAssignments.Release(cleanup); }
        avoidance.Reset(AvoidanceMode.OutpostRod);
        foreach (var suspect in suspects.Values) { suspect.Expires = 0; }
        tasks.Clear();
        cleanups.Clear();
        incidents.Clear();
        suspects.Clear();
        safeAgain.Clear();
        casualties.Clear();
        firefighterPreference.Reset(FireScope.Outpost);
        RestoreMerchantOrders(Array.Empty<Character>());
        if (keepStock) { return; }
        outpost = null;
        stockAttempted = false;
    }

    private static Item[] GetStationItems(Submarine station) =>
        Item.ItemList.Where(item => !item.Removed && OutpostEquipment.IsInSubmarine(item, station)).ToArray();

    internal static bool IsStaff(Character npc, Submarine station, HashSet<Character> residents) =>
        npc.IsBot && (residents.Contains(npc) || npc.TeamID == CharacterTeamType.FriendlyNPC || IsMerchant(npc)) &&
        !npc.Removed && !npc.IsIncapacitated &&
        !npc.IsHandcuffed && npc.Inventory != null && npc.CurrentHull?.Submarine == station &&
        npc.AIController is HumanAIController;

    private static bool IsMerchant(Character npc) => npc.CampaignInteractionType == CampaignMode.InteractionType.Store;

    private void SuspendMerchantOrder(Character npc)
    {
        if (IsMerchant(npc) && npc.AIController is HumanAIController ai &&
            ai.ObjectiveManager.ForcedOrder is AIObjectiveGoTo { IsWaitOrder: true } order &&
            merchantOrders.TryAdd(npc, order))
        {
            ai.ObjectiveManager.ClearForcedOrder();
            ai.ObjectiveManager.WaitTimer = 0;
        }
    }

    private void RestoreMerchantOrders(Character[] staff)
    {
        foreach (var (npc, order) in merchantOrders.ToArray())
        {
            if (staff.Contains(npc) &&
                (tasks.TryGetValue(npc, out var task) && !task.Objective.Abandon ||
                 avoidance.Get(npc, AvoidanceMode.OutpostRod) is { Goal.Abandon: false } ||
                 cleanups.ContainsKey(npc) || firefighterPreference.HasFireWork(npc)))
            {
                continue;
            }
            merchantOrders.Remove(npc);
            if (!npc.Removed && !npc.IsDead && IsMerchant(npc) && npc.AIController is HumanAIController ai &&
                ai.ObjectiveManager.ForcedOrder == null && !order.Abandon && !order.IsCompleted)
            {
                ai.ObjectiveManager.SetForcedOrder(order);
            }
        }
    }

    private void TrackCarrier(ExposedRod source, Incident incident, Character[] staff,
        CampaignMode? campaign, double now, float elapsed)
    {
        Item rod = source.Rod;
        Character? holder = source.Carrier;
        Character[] nearby = staff.Where(npc => npc != holder && ExposedRod.IsNear(npc, rod)).ToArray();
        if (holder != null)
        {
            // Station personnel recovering the rod do not become the responsible carrier.
            if (!holder.IsOnPlayerTeam ||
                cleanups.TryGetValue(holder, out var cleanup) && cleanup.Rod == rod) { return; }
            // Transfer of possession interrupts attribution until the new holder is witnessed.
            if (incident.Carrier != holder)
            {
                incident.Carrier = null;
                incident.Exposure = 0;
                incident.WarnedAt = null;
            }
            if (holder.IsDead || !holder.HeldItems.Contains(rod.RootContainer ?? rod))
            {
                return;
            }
            var observer = nearby.Where(npc => npc.CanSeeTarget(holder))
                .OrderByDescending(npc => npc.IsSecurity)
                .ThenBy(npc => Vector2.DistanceSquared(npc.WorldPosition, holder.WorldPosition))
                .FirstOrDefault();
            if (observer != null)
            {
                incident.Carrier = holder;
                incident.LastWitnessed = now;
                if (incident.WarnedAt == null)
                {
                    incident.WarnedAt = now;
                    events.Publish(new ThreatWitnessed(incident.Responsibility.Key, observer));
                }
            }
        }
        if (incident.Carrier is not { Removed: false, IsDead: false } carrier ||
            incident.WarnedAt == null || nearby.Length == 0 ||
            now - incident.LastWitnessed > AttributionAfterDrop)
        {
            return;
        }

        // Exposure here is a gameplay threshold: time and proximity to a witnessed source.
        // The underlying mod remains responsible for applying radiation and protection.
        bool severe = rod.Prefab.Identifier.Value == "fulguriumfuelrodvolatile_er" &&
            nearby.Any(npc => ExposedRod.IsNear(npc, rod, 0.35f));
        incident.Exposure += nearby.Any(npc => ExposedRod.IsNear(npc, rod, 0.5f)) ? elapsed * 2f : elapsed;
        if (!severe && (now - incident.WarnedAt < WarningSeconds || incident.Exposure < ConfirmedExposure))
        {
            return;
        }
        incident.Responsibility.Confirm(carrier, campaign);
        if (suspects.TryGetValue(carrier, out var response))
        {
            response.Rod = rod;
            response.Expires = now + PursuitSeconds;
        }
    }

    private void TrackVictimContacts(ExposedRod source, Incident incident, Character[] victims, double now)
    {
        Item rod = source.Rod;
        var holder = source.Carrier;
        RadiationCasualties.Culpability? cause = incident.Carrier is { IsPlayer: true } carrier &&
            now - incident.LastWitnessed <= AttributionAfterDrop &&
            (holder == null || holder == carrier || !holder.IsOnPlayerTeam && incident.Responsibility.IsConfirmed(carrier))
            ? new(carrier, rod, incident.Responsibility)
            : null;
        float range = source.Description.Range;
        var sourcePosition = source.Description.Place!.Value.WorldPosition;
        foreach (Character victim in victims)
        {
            if (victim == holder || !ExposedRod.IsNear(victim, rod)) { continue; }
            float proximity = Vector2.DistanceSquared(victim.WorldPosition, sourcePosition) / (range * range);
            casualties.RecordContact(victim, proximity, cause);
        }
    }

    private void React(ThreatEvent occurrence)
    {
        switch (occurrence)
        {
            case ThreatWitnessed witness when witness.Threat.Kind == RadiationThreatKind.ExposedRod:
                var line = WarningLines[Random.Shared.Next(WarningLines.Length)];
                witness.Observer.Speak(TextManager.Get(line).Value, identifier: Warning, minDurationBetweenSimilar: 5);
                break;
            case ViolationConfirmed violation when violation.Incident.Key.Kind == RadiationThreatKind.ExposedRod:
                violation.Responsible.IsCriminal = true;
                suspects.TryAdd(violation.Responsible, new Suspect());
                break;
            case ThreatDeathAttributed death when death.Incident.Key.Kind == RadiationThreatKind.ExposedRod &&
                death.Incident.Key.Entity is Item rod && suspects.TryGetValue(death.Responsible, out var response):
                double now = Timing.TotalTimeUnpaused;
                if (response.Expires >= now) { break; }
                response.Rod = rod;
                response.Expires = now + PursuitSeconds;
                break;
        }
    }

    private void UpdateCasualties(CampaignMode? campaign, double now)
    {
        if (!casualties.HasSamples) { return; }
        var sources = RadiationInterference.Capture();
        casualties.Update(now, sources.HasOtherSource, (victim, contact) =>
            contact.Incident.AttributeDeath(contact.Carrier, victim, campaign));
    }

    private bool RespondAsGuard(Character guard, Item[] rods, Item[] items,
        HashSet<Character> addressedSuspects, double now)
    {
        var ai = (HumanAIController)guard.AIController;
        if (ai.Ceasefire) { return false; }
        var activeCombat = ai.ObjectiveManager.Objectives.OfType<AIObjectiveCombat>()
            .FirstOrDefault(goal => !goal.Abandon && !goal.IsCompleted);
        if (activeCombat is { Mode: not AIObjectiveCombat.CombatMode.Retreat } &&
            activeCombat.Enemy is { } existingTarget)
        {
            if (!suspects.ContainsKey(existingTarget)) { return true; }
            addressedSuspects.Add(existingTarget);
            StopTask(guard);
            return true;
        }
        var target = suspects.Where(pair => pair.Key.CurrentHull?.Submarine == outpost &&
                !pair.Key.IsIncapacitated && pair.Value.Expires > now &&
                !pair.Value.AttemptedGuards.Contains(guard))
            .OrderByDescending(pair => pair.Value.Rod is { } rod && ExposedRod.GetCarrier(rod) == pair.Key && ExposedRod.IsExposed(rod))
            .ThenBy(pair => addressedSuspects.Contains(pair.Key))
            .ThenBy(pair => Vector2.DistanceSquared(guard.WorldPosition, pair.Key.WorldPosition))
            .FirstOrDefault();
        if (target.Key == null) { return false; }
        addressedSuspects.Add(target.Key);

        if (rods.Any(rod => IsKnownNearby(guard, rod)))
        {
            OutpostEquipment.EquipNearbySuit(guard, items, protection, rods.Where(rod => IsKnownNearby(guard, rod)));
        }
        StopTask(guard);
        if (activeCombat == null && target.Value.AttemptedGuards.Add(guard))
        {
            var suspect = target.Value;
            ai.AddCombatObjective(AIObjectiveCombat.CombatMode.Arrest, target.Key,
                abortCondition: _ => suspect.Expires <= Timing.TotalTimeUnpaused ||
                    target.Key.CurrentHull?.Submarine != outpost || target.Key.IsHandcuffed);
        }
        return true;
    }

    private void Retreat(Character npc, Submarine station, Item[] rods, Item[] items, double now)
    {
        if (ThreatAvoidance.HasEmergencyWork(npc))
        {
            StopTask(npc);
            return;
        }
        var knownRods = rods.Where(rod => ExposedRod.GetCarrier(rod) != npc &&
            radiation.KnownRodPlace(npc, rod) != null).ToArray();
        Item? nearby = knownRods.FirstOrDefault(rod => IsKnownNearby(npc, rod));
        if (nearby == null)
        {
            if (avoidance.Get(npc, AvoidanceMode.OutpostRod) is { SourceRoom: { } hazardRoom } oldTask &&
                now < oldTask.Until && knownRods.Any(rod => radiation.KnownRodRoom(npc, rod) == hazardRoom) &&
                ThreatAvoidance.IsSafeFor(npc, oldTask.Refuge) &&
                !IsExposedRoom(oldTask.Refuge) &&
                avoidance.IsKnownDanger?.Invoke(npc, oldTask.Refuge) != true)
            {
                // Hold a refuge for a short time instead of returning straight into the hazard.
                OutpostEquipment.EquipNearbySuit(npc, items, protection,
                    knownRods.Where(rod => radiation.KnownRodRoom(npc, rod) == hazardRoom));
                return;
            }
            StopTask(npc);
            return;
        }
        if (npc.CurrentHull is not { } room) { return; }
        var sourceRoom = radiation.KnownRodRoom(npc, nearby);
        var previous = avoidance.Get(npc, AvoidanceMode.OutpostRod);
        var refuge = previous is { Goal: { Abandon: false, IsCompleted: false } } &&
            ThreatAvoidance.IsSafeFor(npc, previous.Refuge) && !IsExposedRoom(previous.Refuge) &&
            avoidance.IsKnownDanger?.Invoke(npc, previous.Refuge) != true
            ? previous.Refuge
            : FindRefuge(ignoreClosedGaps: true);
        if (refuge == null && IsMerchant(npc)) { refuge = FindRefuge(ignoreClosedGaps: false); }
        if (refuge != null)
        {
            StopCleanupMovement(npc);
            SuspendMerchantOrder(npc);
            avoidance.Move(npc, refuge, sourceRoom, AvoidanceMode.OutpostRod, now + 4);
        }
        else { StopTask(npc); }

        bool IsExposedRoom(Hull hull) => knownRods.Any(rod =>
            radiation.KnownRodRoom(npc, rod) == hull || radiation.RodCrossing(npc, rod, hull));

        Hull? FindRefuge(bool ignoreClosedGaps) =>
            avoidance.FindRefuge(npc, room, hull => hull.Submarine != station || IsExposedRoom(hull),
                ignoreClosedGaps,
                clearance: hull => knownRods.Min(rod => Vector2.Distance(hull.WorldPosition,
                    radiation.KnownRodPlace(npc, rod)!.Value.WorldPosition) / ExposedRod.GetRange(rod)));
    }

    private bool IsKnownNearby(Character npc, Item rod)
    {
        if (radiation.KnownRodPlace(npc, rod) is not { } place) { return false; }
        if (ExposedRod.GetCarrier(rod) is { IsOnPlayerTeam: false } ||
            ExposedRod.GetRoom(rod) != place.Room || IsMerchant(npc))
        {
            return place.Room == npc.CurrentHull;
        }
        float range = ExposedRod.GetRange(rod);
        return Vector2.DistanceSquared(npc.WorldPosition, place.WorldPosition) < range * range &&
            (place.Room == npc.CurrentHull || npc.CanSeeTarget(place.Room));
    }

    private void AssignEngineers(Item[] rods, Character[] staff, Item[] items, Submarine station, double now)
    {
        foreach (var pair in cleanups.ToArray())
        {
            bool unavailable = pair.Key.IsEscorted || !ResponseEligibility.CanWork(pair.Key) || pair.Key.BothHandsDisabled;
            if (!staff.Contains(pair.Key) || unavailable || firefighterPreference.HasFireWork(pair.Key) ||
                ExposedRod.GetRoom(pair.Value.Rod)?.FireSources.Count > 0 ||
                CleanupMovementFailed(pair.Key, pair.Value, now) ||
                !cleanupAssignments.Continue(pair.Value, now, target => Move(pair.Key, target, now, keepGear: pair.Value.UsesOcean),
                    () => StopForCleanupAction(pair.Key, pair.Value)))
            {
                cleanupAssignments.Release(pair.Value);
                StopTask(pair.Key);
                cleanups.Remove(pair.Key);
                if ((unavailable || pair.Value.Failed || pair.Value.FailedDestination != null) &&
                    incidents.TryGetValue(pair.Value.Rod, out var retry))
                {
                    retry.RetryAt = now;
                }
            }
        }
        foreach (Item rod in rods)
        {
            if (ExposedRod.GetRoom(rod)?.FireSources.Count > 0 ||
                ExposedRod.GetCarrier(rod) is { IsIncapacitated: false, IsHandcuffed: false } ||
                rod.ParentInventory?.Owner is Item parent &&
                    parent.Prefab.Identifier == OutpostEquipment.Crate ||
                cleanupAssignments.IsAssigned(rod) ||
                !incidents.TryGetValue(rod, out var incident) || now < incident.RetryAt)
            {
                continue;
            }
            var candidates = staff.Where(npc => !npc.IsEscorted && ResponseEligibility.CanWork(npc) &&
                    radiation.KnowsRodAt(npc, rod, ExposedRod.GetRoom(rod)) && !cleanups.ContainsKey(npc) && !npc.BothHandsDisabled &&
                    !firefighterPreference.HasFireWork(npc) &&
                    npc.AIController is HumanAIController ai &&
                    !ai.ObjectiveManager.Objectives.Any(goal => goal is AIObjectiveCombat &&
                        !goal.Abandon && !goal.IsCompleted) &&
                    (!npc.IsSecurity || suspects.Count == 0))
                .OrderBy(npc => npc == incident.LastCleanupResponder)
                .ThenByDescending(EngineerCleanup.IsTechnician)
                .ThenBy(npc => npc.IsSecurity || IsMerchant(npc))
                .ThenByDescending(OutpostEquipment.HasSuit)
                .ThenByDescending(npc => npc.HasJob("engineer"))
                .ThenBy(npc => Vector2.DistanceSquared(npc.WorldPosition, rod.WorldPosition));
            incident.RetryAt = now + 1;
            var assignment = cleanupAssignments.Assign(rod, station, candidates, () => items, now, allowOcean: true);
            if (assignment is { } selected)
            {
                cleanups.Add(selected.Responder, selected.Job);
                incident.LastCleanupResponder = selected.Responder;
                incident.RetryAt = now + 5;
            }
        }
    }

    private bool CleanupMovementFailed(Character npc, EngineerCleanup job, double now)
    {
        if (!tasks.TryGetValue(npc, out var task) || task.Objective is OutpostCrateInteraction ||
            npc.AIController is not HumanAIController ai) { return false; }
        if (task.Objective is { Abandon: true, IsCompleted: false } || task.Progress.IsStalled(npc, task.Target,
                task.Objective is { Abandon: false, IsCompleted: false } && ai.ObjectiveManager.CurrentObjective == task.Objective, now))
        {
            job.MarkMovementFailed(task.Target);
            return true;
        }
        return false;
    }

    private void StopForCleanupAction(Character npc, EngineerCleanup job)
    {
        if (job.CrateInteractionTarget is not { } crate)
        {
            StopTask(npc);
            return;
        }
        if (tasks.TryGetValue(npc, out var task) && task.Objective is OutpostCrateInteraction { Abandon: false }) { return; }

        var ai = (HumanAIController)npc.AIController;
        StartTask(npc, crate, new OutpostCrateInteraction(npc, ai), double.PositiveInfinity, new());
    }

    private void Move(Character npc, ISpatialEntity target, double now, bool keepGear)
    {
        SuspendMerchantOrder(npc);
        if (tasks.TryGetValue(npc, out var old) && old.Target == target && old.Objective is OutpostMovement && !old.Objective.Abandon &&
            !old.Objective.IsCompleted && now < old.Until &&
            old.Objective.KeepDivingGearOn == keepGear)
        {
            return;
        }
        var ai = (HumanAIController)npc.AIController;
        var goal = new OutpostMovement(target, npc, ai.ObjectiveManager, keepGear ? outpost : null);
        StartTask(npc, target, goal, now + (target is Hull ? 4 : 10), old?.Target == target ? old.Progress : new());
    }

    private void StartTask(Character npc, ISpatialEntity target, AIObjective goal, double until, MovementProgress progress)
    {
        StopTask(npc);
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        goal.ForceHighestPriority = true;
        manager.AddObjective(goal);
        manager.SortObjectives();
        tasks[npc] = new NpcTask(target, goal, until, progress);
    }

    private void StopTask(Character npc)
    {
        avoidance.Stop(npc, AvoidanceMode.OutpostRod);
        StopCleanupMovement(npc);
    }

    private void StopCleanupMovement(Character npc)
    {
        if (tasks.Remove(npc, out var task) && !npc.Removed && task.Target is not Entity { Removed: true } &&
            !task.Objective.Abandon && !task.Objective.IsCompleted)
        {
            task.Objective.Abandon = true;
        }
    }

    private sealed record NpcTask(ISpatialEntity Target, AIObjective Objective, double Until, MovementProgress Progress);

    private sealed class OutpostCrateInteraction(Character npc, HumanAIController ai)
        : AIObjective(npc, ai.ObjectiveManager, priorityModifier: 1)
    {
        public override Identifier Identifier { get; set; } = "enhancedreactorai.usefuelrodcrate".ToIdentifier();
        protected override float GetPriority() => Priority = IsAllowed ? AIObjectiveManager.MaxObjectivePriority : 0;
        protected override bool CheckObjectiveState() => false;
        protected override void Act(float deltaTime) => ai.SteeringManager.Reset();
    }

    // A distinct objective type keeps AddObjective from replacing the game's own GoTo orders.
    private sealed class OutpostMovement : AIObjectiveGoTo
    {
        private readonly bool oceanDisposal;

        internal OutpostMovement(ISpatialEntity target, Character npc, AIObjectiveManager manager, Submarine? disposalStation)
            : base(target, npc, manager, getDivingGearIfNeeded: false)
        {
            AllowGoingOutside = false;
            SpeakIfFails = false;
            oceanDisposal = disposalStation != null;
            if (disposalStation != null)
            {
                ExtraNodeFilter = node => node.Waypoint.CurrentHull?.Submarine == disposalStation;
            }
        }

        public override bool KeepDivingGearOn => oceanDisposal || base.KeepDivingGearOn;

        protected override float GetPriority()
        {
            float priority = base.GetPriority();
            return oceanDisposal && IsAllowed && !Abandon
                ? Priority = AIObjectiveManager.MaxObjectivePriority
                : priority;
        }
    }

    private sealed class Incident(ThreatIncident responsibility)
    {
        internal Character? Carrier;
        internal float Exposure;
        internal double? WarnedAt;
        internal double LastWitnessed;
        internal double RetryAt;
        internal Character? LastCleanupResponder;
        internal ThreatIncident Responsibility { get; } = responsibility;
    }

    private sealed class Suspect
    {
        internal Item? Rod;
        internal double Expires;
        internal HashSet<Character> AttemptedGuards { get; } = new();
    }
}
