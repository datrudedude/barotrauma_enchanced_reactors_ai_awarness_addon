using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class OutpostResponse
{
    private const float UpdateInterval = 0.25f;
    private const float WarningSeconds = 2f;
    private const float ConfirmedExposure = 3f;
    private const float PenaltyPerIncident = 5f;
    private const float PenaltyPerDeath = 5f;
    private const float PursuitSeconds = 35f;
    private const float AttributionAfterDrop = 12f;
    private static readonly Identifier Warning = "enhancedreactorai.warning".ToIdentifier();
    private static readonly Identifier[] WarningLines =
    {
        Warning,
        "enhancedreactorai.warning.crate".ToIdentifier(),
        "enhancedreactorai.warning.leave".ToIdentifier()
    };
    private static readonly Identifier FuelRod = "fuelroditem".ToIdentifier();
    private static readonly Identifier ActiveRod = "activefuelrod".ToIdentifier();
    private static readonly Identifier Shielding = "containradiation".ToIdentifier();
    private static readonly Identifier PressureShielding = "deepdivinglarge".ToIdentifier();

    private readonly Dictionary<Item, Incident> incidents = new();
    private readonly Dictionary<Character, Suspect> suspects = new();
    private readonly Dictionary<Character, NpcTask> tasks = new();
    private readonly Dictionary<Character, EngineerCleanup> cleanups = new();
    private readonly Dictionary<Character, AIObjectiveGoTo> merchantOrders = new();
    private readonly Dictionary<Item, double> safeAgain = new();
    private readonly RadiationCasualties casualties = new();
    private readonly FirefighterPreference firefighterPreference = new();
    private Submarine? outpost;
    private float untilUpdate;
    private double lastUpdateAt;
    private double nextStockAttempt;
    private bool stockAttempted;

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

        Item[] activeRods = Item.ItemList.Where(item => IsExposedRod(item) && IsOnStation(item, station)).ToArray();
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
        if (activeRods.Length == 0 && suspects.Count == 0 && tasks.Count == 0 && cleanups.Count == 0)
        {
            firefighterPreference.Reset();
            RestoreMerchantOrders(Array.Empty<Character>());
            UpdateCasualties(session.Campaign, now);
            return;
        }

        items ??= GetStationItems(station);
        var residents = station.Info.GetOutpostNPCs().ToHashSet();
        Character[] staff = Character.CharacterList.Where(npc => IsStaff(npc, station, residents)).ToArray();
        firefighterPreference.Update(activeRods.Select(RodRoom).OfType<Hull>()
            .Where(room => room.FireSources.Count != 0).ToHashSet(), staff);
        items = items.Where(item => !firefighterPreference.IsSuitReserved(item)).ToArray();
        Character[] possibleVictims = activeRods.Length == 0 ? Array.Empty<Character>() :
            Character.CharacterList.Where(npc => npc.IsBot && !npc.Removed && !npc.IsDead &&
                !npc.IsInstigator && (npc.TeamID == CharacterTeamType.FriendlyNPC || IsMerchant(npc)) &&
                npc.CurrentHull?.Submarine == station).ToArray();
        foreach (Item rod in activeRods)
        {
            safeAgain.Remove(rod);
            if (!incidents.TryGetValue(rod, out var incident))
            {
                incidents.Add(rod, incident = new Incident());
            }
            TrackCarrier(rod, incident, staff, session.Campaign, now, elapsed);
            TrackVictimContacts(rod, incident, possibleVictims, now);
        }
        UpdateCasualties(session.Campaign, now);

        AssignEngineers(activeRods, staff, items, station, now);
        // The worker must be able to collect the suit selected before picking up the rod.
        if (cleanups.Count != 0)
        {
            items = items.Where(item => !cleanups.Values.Any(job => job.ReservesSuit(item))).ToArray();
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
        foreach (Character npc in tasks.Keys.Where(npc => !staff.Contains(npc)).ToArray())
        {
            StopTask(npc);
        }
        RestoreMerchantOrders(staff);
    }

    internal void Reset()
    {
        foreach (var task in tasks.Values) { task.Objective.Abandon = true; }
        foreach (var cleanup in cleanups.Values) { cleanup.Release(); }
        foreach (var suspect in suspects.Values) { suspect.Expires = 0; }
        tasks.Clear();
        cleanups.Clear();
        incidents.Clear();
        suspects.Clear();
        safeAgain.Clear();
        casualties.Clear();
        firefighterPreference.Reset();
        RestoreMerchantOrders(Array.Empty<Character>());
        outpost = null;
        stockAttempted = false;
    }

    internal static bool IsExposedRod(Item rod)
    {
        if (!IsActiveFuelRod(rod)) { return false; }
        return rod.ParentInventory?.Owner is not Item container ||
            (container.GetComponent<Reactor>() == null && !IsShielding(container));
    }

    internal static bool IsActiveFuelRod(Item rod) => !rod.Removed && rod.HasTag(FuelRod) && rod.HasTag(ActiveRod);

    internal static bool IsShielding(Item container) =>
        container.HasTag(Shielding) || container.HasTag(PressureShielding) ||
        StatusEffect.DurationList.Any(effect => effect.Timer > 0 && effect.Parent.HasTag(Shielding) &&
            effect.Targets.Contains(container));

    internal static bool IsOnStation(Item item, Submarine station) =>
        item.GetRootInventoryOwner() is Character owner
            ? owner.CurrentHull?.Submarine == station
            : (item.RootContainer ?? item).CurrentHull?.Submarine == station;

    private static Item[] GetStationItems(Submarine station) =>
        Item.ItemList.Where(item => !item.Removed && IsOnStation(item, station)).ToArray();

    private static bool IsStaff(Character npc, Submarine station, HashSet<Character> residents) =>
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

    private static Character? Carrier(Item rod) => rod.GetRootInventoryOwner() as Character;

    private static Entity RodSource(Item rod) => Carrier(rod) is { } carrier ? carrier : rod.RootContainer ?? rod;

    private static Hull? RodRoom(Item rod) => Carrier(rod) is { } carrier
        ? carrier.CurrentHull : (rod.RootContainer ?? rod).CurrentHull;

    private static float DangerRadius(Item rod) => rod.Prefab.Identifier.Value switch
    {
        "emptyfuelrod" => 230f,
        "thoriumfuelrod_er" => 500f,
        "fulguriumfuelrod_er" or "fulguriumfuelrodvolatile_er" => 750f,
        _ => 650f
    };

    internal static bool NearRod(Character npc, Item rod, float fraction = 1f)
    {
        Entity source = RodSource(rod);
        float radius = DangerRadius(rod) * fraction;
        return Vector2.DistanceSquared(npc.WorldPosition, source.WorldPosition) < radius * radius &&
            (npc.CurrentHull == (source is Character holder ? holder.CurrentHull : ((Item)source).CurrentHull) ||
             npc.CanSeeTarget(source));
    }

    private void TrackCarrier(Item rod, Incident incident, Character[] staff,
        CampaignMode? campaign, double now, float elapsed)
    {
        Character? holder = Carrier(rod);
        Character[] nearby = staff.Where(npc => npc != holder && NearRod(npc, rod)).ToArray();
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
                    var line = WarningLines[Random.Shared.Next(WarningLines.Length)];
                    observer.Speak(TextManager.Get(line).Value, identifier: Warning, minDurationBetweenSimilar: 5);
                    incident.WarnedAt = now;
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
            nearby.Any(npc => NearRod(npc, rod, 0.35f));
        incident.Exposure += nearby.Any(npc => NearRod(npc, rod, 0.5f)) ? elapsed * 2f : elapsed;
        if (!severe && (now - incident.WarnedAt < WarningSeconds || incident.Exposure < ConfirmedExposure))
        {
            return;
        }
        ChargeIncident(incident, carrier, campaign);
        if (suspects.TryGetValue(carrier, out var response))
        {
            response.Rod = rod;
            response.Expires = now + PursuitSeconds;
        }
    }

    private void TrackVictimContacts(Item rod, Incident incident, Character[] victims, double now)
    {
        var holder = Carrier(rod);
        RadiationCasualties.Culpability? cause = incident.Carrier is { IsPlayer: true } carrier &&
            now - incident.LastWitnessed <= AttributionAfterDrop &&
            (holder == null || holder == carrier || !holder.IsOnPlayerTeam && incident.Charged.Contains(carrier))
            ? new(carrier, rod, incident)
            : null;
        float range = DangerRadius(rod);
        var sourcePosition = holder?.WorldPosition ?? (rod.RootContainer ?? rod).WorldPosition;
        foreach (Character victim in victims)
        {
            if (victim == holder || !NearRod(victim, rod)) { continue; }
            float proximity = Vector2.DistanceSquared(victim.WorldPosition, sourcePosition) / (range * range);
            casualties.RecordContact(victim, proximity, cause);
        }
    }

    private void ChargeIncident(Incident incident, Character carrier, CampaignMode? campaign)
    {
        if (!incident.Charged.Add(carrier)) { return; }
        ApplyPenalty(campaign, PenaltyPerIncident);
        carrier.IsCriminal = true;
        if (!suspects.ContainsKey(carrier)) { suspects.Add(carrier, new Suspect()); }
    }

    private void PenalizeDeath(RadiationCasualties.Culpability contact, CampaignMode? campaign, double now)
    {
        ChargeIncident(contact.Incident, contact.Carrier, campaign);
        ApplyPenalty(campaign, PenaltyPerDeath);
        if (suspects.TryGetValue(contact.Carrier, out var response) && response.Expires < now)
        {
            response.Rod = contact.Rod;
            response.Expires = now + PursuitSeconds;
        }
    }

    private void UpdateCasualties(CampaignMode? campaign, double now)
    {
        if (!casualties.HasSamples) { return; }
        var sources = RadiationInterference.Capture();
        casualties.Update(now, sources.HasOtherSource, contact => PenalizeDeath(contact, campaign, now));
    }

    private static void ApplyPenalty(CampaignMode? campaign, float penalty)
    {
        if (!Level.IsLoadedTeam1Outpost)
        {
            campaign?.Map?.CurrentLocation?.Reputation?.AddReputation(-penalty, Reputation.MaxReputationLossFromNPCDamage);
        }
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
            .OrderByDescending(pair => pair.Value.Rod is { } rod && Carrier(rod) == pair.Key && IsExposedRod(rod))
            .ThenBy(pair => addressedSuspects.Contains(pair.Key))
            .ThenBy(pair => Vector2.DistanceSquared(guard.WorldPosition, pair.Key.WorldPosition))
            .FirstOrDefault();
        if (target.Key == null) { return false; }
        addressedSuspects.Add(target.Key);

        if (rods.Any(rod => NearRod(guard, rod)))
        {
            OutpostEquipment.EquipNearbySuit(guard, items);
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
        Item? nearby = rods.FirstOrDefault(rod => Carrier(rod) is { IsOnPlayerTeam: false } carrier
            ? carrier != npc && carrier.CurrentHull == npc.CurrentHull
            : NearRod(npc, rod) || IsMerchant(npc) && RodRoom(rod) == npc.CurrentHull);
        if (nearby == null)
        {
            if (tasks.TryGetValue(npc, out var oldTask) && oldTask.HazardRoom is { } hazardRoom &&
                now < oldTask.Until && rods.Any(rod => RodRoom(rod) == hazardRoom))
            {
                // Hold a refuge for a short time instead of returning straight into the hazard.
                OutpostEquipment.EquipNearbySuit(npc, items);
                return;
            }
            StopTask(npc);
            return;
        }
        if (npc.CurrentHull is not { } room) { return; }
        var ai = (HumanAIController)npc.AIController;
        var refuge = FindRefuge(ignoreClosedGaps: true);
        if (refuge == null && IsMerchant(npc)) { refuge = FindRefuge(ignoreClosedGaps: false); }
        if (refuge != null) { Move(npc, refuge, now, repeat: true, hazardRoom: RodRoom(nearby)); }
        else { StopTask(npc); }

        Hull? FindRefuge(bool ignoreClosedGaps) =>
            room.GetConnectedHulls(includingThis: false, ignoreClosedGaps: ignoreClosedGaps)
                .Where(hull => hull.Submarine == station && hull.OxygenPercentage > 35 &&
                    hull.WaterPercentage < 50 && hull.LethalPressure <= 0 && !ai.UnreachableHulls.Contains(hull))
                .Where(hull => hull.FireSources.Count == 0 && !rods.Any(rod => RodRoom(rod) == hull))
                .Select(hull => new
                {
                    Hull = hull,
                    Clearance = rods.Min(rod => Vector2.Distance(hull.WorldPosition, RodSource(rod).WorldPosition) / DangerRadius(rod))
                })
                .OrderByDescending(candidate => candidate.Clearance >= 1)
                .ThenBy(candidate => candidate.Clearance < 1 ? -candidate.Clearance : 0)
                .ThenBy(candidate => Vector2.DistanceSquared(npc.WorldPosition, candidate.Hull.WorldPosition))
                .Select(candidate => candidate.Hull)
                .FirstOrDefault();
    }

    private void AssignEngineers(Item[] rods, Character[] staff, Item[] items, Submarine station, double now)
    {
        foreach (var pair in cleanups.ToArray())
        {
            if (!staff.Contains(pair.Key) || firefighterPreference.HasFireWork(pair.Key) ||
                RodRoom(pair.Value.Rod)?.FireSources.Count > 0 ||
                !pair.Value.Continue(now, target => Move(pair.Key, target, now, keepGear: pair.Value.UsesOcean),
                    () => StopTask(pair.Key)))
            {
                pair.Value.Release();
                StopTask(pair.Key);
                cleanups.Remove(pair.Key);
            }
        }
        foreach (Item rod in rods)
        {
            if (RodRoom(rod)?.FireSources.Count > 0 ||
                Carrier(rod) is { IsIncapacitated: false, IsHandcuffed: false } ||
                rod.ParentInventory?.Owner is Item parent &&
                    parent.Prefab.Identifier == OutpostEquipment.Crate ||
                cleanups.Values.Any(cleanup => cleanup.Rod == rod) ||
                !incidents.TryGetValue(rod, out var incident) || now < incident.RetryAt)
            {
                continue;
            }
            var candidates = staff.Where(npc => !cleanups.ContainsKey(npc) && !npc.BothHandsDisabled &&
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
                .ThenBy(npc => Vector2.DistanceSquared(npc.WorldPosition, rod.WorldPosition)).ToArray();
            incident.RetryAt = now + 1;
            if (!Assign(allowOcean: false)) { Assign(allowOcean: true); }

            bool Assign(bool allowOcean)
            {
                foreach (Character responder in candidates)
                {
                    var cleanup = EngineerCleanup.TryCreate(responder, rod, station, items, cleanups.Values, now, allowOcean);
                    if (cleanup == null) { continue; }
                    cleanups.Add(responder, cleanup);
                    incident.LastCleanupResponder = responder;
                    incident.RetryAt = now + 5;
                    return true;
                }
                return false;
            }
        }
    }

    private void Move(Character npc, ISpatialEntity target, double now, bool repeat = false, Hull? hazardRoom = null,
        bool keepGear = false)
    {
        SuspendMerchantOrder(npc);
        if (tasks.TryGetValue(npc, out var old) && old.Target == target && !old.Objective.Abandon &&
            !old.Objective.IsCompleted && now < old.Until && old.HazardRoom == hazardRoom &&
            old.Objective.KeepDivingGearOn == keepGear)
        {
            return;
        }
        var ai = (HumanAIController)npc.AIController;
        var goal = new OutpostMovement(target, npc, ai.ObjectiveManager, repeat, keepGear ? outpost : null);
        StartTask(npc, target, goal, now + (target is Hull ? 4 : 10), hazardRoom);
    }

    private void StartTask(Character npc, ISpatialEntity target, AIObjective goal, double until, Hull? hazardRoom)
    {
        StopTask(npc);
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        goal.ForceHighestPriority = true;
        manager.AddObjective(goal);
        manager.SortObjectives();
        tasks[npc] = new NpcTask(target, goal, until, hazardRoom);
    }

    internal void StopTask(Character npc)
    {
        if (tasks.Remove(npc, out var task)) { task.Objective.Abandon = true; }
    }

    private sealed record NpcTask(ISpatialEntity Target, AIObjective Objective, double Until, Hull? HazardRoom);

    // A distinct objective type keeps AddObjective from replacing the game's own GoTo orders.
    private sealed class OutpostMovement : AIObjectiveGoTo
    {
        private readonly bool oceanDisposal;

        internal OutpostMovement(ISpatialEntity target, Character npc, AIObjectiveManager manager, bool repeat,
            Submarine? disposalStation)
            : base(target, npc, manager, repeat, getDivingGearIfNeeded: false)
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

    internal sealed class Incident
    {
        internal Character? Carrier;
        internal float Exposure;
        internal double? WarnedAt;
        internal double LastWitnessed;
        internal double RetryAt;
        internal Character? LastCleanupResponder;
        internal HashSet<Character> Charged { get; } = new();
    }

    private sealed class Suspect
    {
        internal Item? Rod;
        internal double Expires;
        internal HashSet<Character> AttemptedGuards { get; } = new();
    }
}
