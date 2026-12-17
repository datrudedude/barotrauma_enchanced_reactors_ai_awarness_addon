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
    private readonly ResponseTasks tasks;
    private readonly Dictionary<Character, AIObjectiveCombat> arrests = new();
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
        IndirectRadiationResponse radiation, ResponseTasks tasks)
    {
        this.events = events;
        this.threats = threats;
        this.avoidance = avoidance;
        this.protection = protection;
        this.firefighterPreference = firefighterPreference;
        this.cleanupAssignments = cleanupAssignments;
        this.radiation = radiation;
        this.tasks = tasks;
        events.Raised += React;
    }

    internal void Update(float deltaTime)
    {
        // An order may be dismissed before the next incident scan. Observe it
        // even when the native arrest has not yet won selection.
        if (arrests.Count > 0)
        {
            foreach (var guard in arrests.Keys.ToArray())
            {
                if (guard.Removed || ResponseTasks.HasPlayerOrder(guard)) { StopArrest(guard); }
            }
        }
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
        if (!stockAttempted && now >= nextStockAttempt && Entity.Spawner != null)
        {
            OutpostEquipment.Stock(GetStationItems(station), station);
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
        if (activeRods.Length == 0 && suspects.Count == 0 && arrests.Count == 0 && !cleanupAssignments.In(station).Any() &&
            !avoidance.HasTasks(AvoidanceMode.OutpostRod))
        {
            firefighterPreference.Reset(FireScope.Outpost);
            RestoreMerchantOrders(Array.Empty<Character>());
            UpdateCasualties(session.Campaign, now);
            return;
        }

        foreach (var (guard, goal) in arrests.ToArray())
        {
            if (!ResponseEligibility.CanWork(guard) ||
                guard.AIController is not HumanAIController ai || !ai.ObjectiveManager.Objectives.Contains(goal) ||
                goal.Abandon || goal.IsCompleted || goal.Enemy is not { Removed: false, IsIncapacitated: false } enemy ||
                !suspects.ContainsKey(enemy) || enemy.CurrentHull?.Submarine != station ||
                guard.CurrentHull?.Submarine != station) { StopArrest(guard); }
        }
        var residents = station.Info.GetOutpostNPCs().ToHashSet();
        Character[] staff = Character.CharacterList.Where(npc => IsStaff(npc, station, residents)).ToArray();
        firefighterPreference.Update(FireScope.Outpost, stationThreats.Select(rod => rod.Room).OfType<Hull>()
            .Where(room => room.FireSources.Count != 0).ToHashSet(), staff.Where(npc => !npc.IsEscorted));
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

        AssignEngineers(activeRods, staff, station, now);
        var addressedSuspects = new HashSet<Character>();
        foreach (Character npc in staff)
        {
            if (firefighterPreference.HasFireWork(npc))
            {
                if (tasks.Managed(npc)) { Retreat(npc, now); }
                else { StopTask(npc); }
                SuspendMerchantOrder(npc);
                continue;
            }
            if (cleanupAssignments.IsResponding(npc))
            {
                Retreat(npc, now);
                SuspendMerchantOrder(npc);
                continue;
            }
            if (npc.IsSecurity && RespondAsGuard(npc, addressedSuspects, now)) { continue; }
            Retreat(npc, now);
        }
        foreach (Character npc in avoidance.Responders(AvoidanceMode.OutpostRod)
            .Where(npc => !staff.Contains(npc)).ToArray())
        {
            StopTask(npc);
        }
        pendingRestoration = staff;
    }

    internal void Reset(bool keepStock = false)
    {
        pendingRestoration = null;
        foreach (var npc in arrests.Keys.ToArray()) { StopArrest(npc); }
        foreach (var cleanup in cleanupAssignments.InOutposts(true).ToArray()) { cleanup.Cancel(); }
        avoidance.Reset(AvoidanceMode.OutpostRod);
        foreach (var suspect in suspects.Values) { suspect.Expires = 0; }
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
        if (IsMerchant(npc) && !ResponseTasks.HasPlayerOrder(npc) && npc.AIController is HumanAIController ai &&
            ai.ObjectiveManager.ForcedOrder is AIObjectiveGoTo { IsWaitOrder: true } order &&
            merchantOrders.TryAdd(npc, order))
        {
            ai.ObjectiveManager.ClearForcedOrder();
            ai.ObjectiveManager.WaitTimer = 0;
        }
    }

    private Character[]? pendingRestoration;

    internal void FinishAssignments()
    {
        if (pendingRestoration is not { } staff) { return; }
        pendingRestoration = null;
        foreach (var npc in staff.Where(firefighterPreference.HasFireWork)) { SuspendMerchantOrder(npc); }
        RestoreMerchantOrders(staff);
    }

    private void RestoreMerchantOrders(Character[] staff)
    {
        foreach (var (npc, order) in merchantOrders.ToArray())
        {
            if (staff.Contains(npc) &&
                (avoidance.Get(npc, AvoidanceMode.OutpostRod) is { Goal.Abandon: false } ||
                 cleanupAssignments.IsResponding(npc) || firefighterPreference.HasFireWork(npc)))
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
                cleanupAssignments.IsCarryingForCleanup(rod, holder)) { return; }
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
        bool severe = ExposedRod.IsVolatile(rod) &&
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
                if (!NpcSpeechLimiter.Allow(witness.Observer, "rod.warning")) { break; }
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

    private bool RespondAsGuard(Character guard, HashSet<Character> addressedSuspects, double now)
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
        if (!tasks.CanStart(guard)) { return false; }
        var target = suspects.Where(pair => pair.Key.CurrentHull?.Submarine == outpost &&
                !pair.Key.IsIncapacitated && pair.Value.Expires > now &&
                !pair.Value.AttemptedGuards.Contains(guard))
            .OrderByDescending(pair => pair.Value.Rod is { } rod && ExposedRod.GetCarrier(rod) == pair.Key && ExposedRod.IsExposed(rod))
            .ThenBy(pair => addressedSuspects.Contains(pair.Key))
            .ThenBy(pair => Vector2.DistanceSquared(guard.WorldPosition, pair.Key.WorldPosition))
            .FirstOrDefault();
        if (target.Key == null) { return false; }
        addressedSuspects.Add(target.Key);

        StopTask(guard);
        if (activeCombat == null)
        {
            var suspect = target.Value;
            ai.AddCombatObjective(AIObjectiveCombat.CombatMode.Arrest, target.Key,
                abortCondition: _ => ResponseTasks.HasPlayerOrder(guard) || suspect.Expires <= Timing.TotalTimeUnpaused ||
                    target.Key.CurrentHull?.Submarine != outpost || target.Key.IsHandcuffed);
            var objective = ai.ObjectiveManager.Objectives.OfType<AIObjectiveCombat>()
                .FirstOrDefault(goal => goal.Enemy == target.Key && goal.Mode == AIObjectiveCombat.CombatMode.Arrest &&
                    !goal.Abandon && !goal.IsCompleted);
            if (objective != null)
            {
                arrests.Add(guard, objective);
                suspect.AttemptedGuards.Add(guard);
                objective.Abandoned += () =>
                {
                    if (!guard.Removed && ResponseTasks.HasPlayerOrder(guard)) { suspect.AttemptedGuards.Remove(guard); }
                };
                // The native combat objective owns selection. Its callbacks are single-shot.
                if (ai.ObjectiveManager.CurrentObjective == objective) { StartArrest(); }
                else { objective.Selected += StartArrest; }

                void StartArrest()
                {
                    if (arrests.GetValueOrDefault(guard) != objective) { return; }
                    objective.Deselected += PauseArrest;
                    if (!tasks.TryStart(guard, ResponseTaskKind.Arrest, objective, () => StopArrest(guard))) { return; }
                    tasks.Describe(guard, target.Key, "Arrest suspect");
                    var rods = radiation.KnownRods(guard).Where(rod => IsKnownNearby(guard, rod)).ToArray();
                    if (rods.Length != 0 && outpost != null)
                    {
                        OutpostEquipment.EquipNearbySuit(guard, GetStationItems(outpost), protection, rods);
                    }
                }

                void PauseArrest()
                {
                    if (arrests.GetValueOrDefault(guard) != objective) { return; }
                    tasks.End(guard, objective);
                    objective.Selected += StartArrest;
                }
            }
        }
        return true;
    }

    private void StopArrest(Character guard)
    {
        if (!arrests.Remove(guard, out var goal)) { return; }
        tasks.End(guard, goal, goal.IsCompleted ? "arrest complete" : goal.Abandon ? "arrest abandoned" : "incident ended");
        if (guard.Removed) { return; }
        bool interrupted = ResponseTasks.HasPlayerOrder(guard) || !goal.Abandon && !goal.IsCompleted;
        if (!goal.Abandon && !goal.IsCompleted) { goal.Abandon = true; }
        if (interrupted && goal.Enemy is { } target && suspects.TryGetValue(target, out var suspect))
        {
            suspect.AttemptedGuards.Remove(guard);
        }
        if (guard.AIController is HumanAIController ai) { ai.ObjectiveManager.Objectives.Remove(goal); }
    }

    private void Retreat(Character npc, double now)
    {
        if (ResponseTasks.HasPlayerOrder(npc) || !tasks.Managed(npc) && ThreatAvoidance.HasEmergencyWork(npc))
        {
            StopTask(npc);
            return;
        }
        var knownRods = radiation.KnownRods(npc).ToArray();
        Item? nearby = knownRods.FirstOrDefault(rod => IsKnownNearby(npc, rod));
        if (nearby == null)
        {
            if (avoidance.Get(npc, AvoidanceMode.OutpostRod) is { SourceRoom: { } hazardRoom } oldTask &&
                (now < oldTask.Until || oldTask.Goal.ExitingLadder) &&
                knownRods.Any(rod => radiation.KnownRodRoom(npc, rod) == hazardRoom) &&
                avoidance.ValidRefuge(npc, oldTask)) { return; }
            StopTask(npc);
            return;
        }
        if (npc.CurrentHull is not { } room) { return; }
        var sourceRoom = radiation.KnownRodRoom(npc, nearby);
        var previous = avoidance.Get(npc, AvoidanceMode.OutpostRod);
        if (previous != null && avoidance.ValidRefuge(npc, previous))
        {
            avoidance.Move(npc, previous.Refuge, sourceRoom, previous.Mode, now + 4, hold: previous.Hold);
            return;
        }
        var plan = avoidance.FindRefuge(npc, room, ignoreClosedGaps: true);
        if ((plan == null || plan.Destination == room) && IsMerchant(npc))
        {
            plan = avoidance.FindRefuge(npc, room) ?? plan;
        }
        if (plan == null) { StopTask(npc); return; }
        SuspendMerchantOrder(npc);
        avoidance.Move(npc, plan.Destination, sourceRoom, AvoidanceMode.OutpostRod, now + 4,
            hold: plan.Destination == room, plan: plan);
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

    private void AssignEngineers(Item[] rods, Character[] staff, Submarine station, double now)
    {
        foreach (var objective in cleanupAssignments.In(station).ToArray())
        {
            if (objective.Abandon || !staff.Contains(objective.Job.Responder))
            {
                objective.Cancel();
            }
        }
        foreach (Item rod in rods)
        {
            if (ExposedRod.GetCarrier(rod) is { IsIncapacitated: false, IsHandcuffed: false } ||
                rod.ParentInventory?.Owner is Item parent &&
                    parent.Prefab.Identifier == OutpostEquipment.Crate ||
                cleanupAssignments.IsAssigned(rod) ||
                !incidents.TryGetValue(rod, out var incident) || now < incident.RetryAt)
            {
                continue;
            }
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Begin(rod, ResponseTaskKind.RodCleanup, "no eligible worker");
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            var candidates = staff.Where(npc =>
            {
                string? reason = !ResponseEligibility.CanWork(npc) ? "unavailable" :
                    !radiation.KnowsRodAt(npc, rod, ExposedRod.GetRoom(rod)) ? "location unknown" :
                    npc.BothHandsDisabled ? "hands disabled" :
                    npc.AIController is not HumanAIController ai ? "no human AI" :
                    ai.ObjectiveManager.Objectives.Any(goal => goal is AIObjectiveCombat &&
                        !goal.Abandon && !goal.IsCompleted) ? "combat" : null;
                if (Diagnostics.Enabled)
                {
                    try
                    {
                        if (reason != null) { DebugTelemetry.Current?.Reject(npc, rod, reason); }
                    }
                    catch (System.Exception error) { Diagnostics.Fault(error); }
                }
                return reason == null;
            });
            incident.RetryAt = now + 1;
            cleanupAssignments.Assign(rod, station, candidates, now, allowOcean: true,
                prepare: SuspendMerchantOrder);
        }
    }

    private void StopTask(Character npc) => avoidance.Stop(npc, AvoidanceMode.OutpostRod);

    private sealed class Incident(ThreatIncident responsibility)
    {
        internal Character? Carrier;
        internal float Exposure;
        internal double? WarnedAt;
        internal double LastWitnessed;
        internal double RetryAt;
        internal ThreatIncident Responsibility { get; } = responsibility;
    }

    private sealed class Suspect
    {
        internal Item? Rod;
        internal double Expires;
        internal HashSet<Character> AttemptedGuards { get; } = new();
    }
}
