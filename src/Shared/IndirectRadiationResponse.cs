using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class IndirectRadiationResponse
{
    private const float UpdateInterval = 0.25f;
    private const float HearingRange = 350;
    private const float ObservationRange = 650;
    private const float VerificationRange = 125;
    private const double SilenceDuration = 3;
    private readonly Dictionary<SourceKey, Threat> threats = new();
    private readonly Dictionary<Character, Listener> listeners = new();
    private readonly Dictionary<Item, double> nextMeasurement = new();
    private RadiationSources.Source[] candidates = Array.Empty<RadiationSources.Source>();
    private GeigerReadings? readings;
    private float untilUpdate;
    private double nextSourceScan;

    internal int Samples { get; private set; }
    internal int SourceScans { get; private set; }
    internal int RefugeSearches { get; private set; }
    internal int Announcements { get; private set; }
    internal int AllClears { get; private set; }

    internal void Update(float deltaTime)
    {
        untilUpdate -= deltaTime;
        if (untilUpdate > 0) { return; }
        untilUpdate = Math.Max(0, untilUpdate + UpdateInterval);
        if (GameMain.GameSession is not { RoundEnding: false } || Level.Loaded == null) { return; }
        readings ??= new GeigerReadings();
        if (!readings.Available) { return; }

        Samples++;
        readings.Sample();
        if (readings.Carriers.Count == 0 && threats.Count == 0 && listeners.Count == 0) { return; }
        double now = Timing.TotalTimeUnpaused;
        foreach (var (counter, carrier) in readings.Carriers)
        {
            if (readings.LevelAt(carrier) < RadiationLevel.Medium)
            {
                nextMeasurement.Remove(counter);
                continue;
            }
            var freshLevel = readings.FreshLevelAt(carrier);
            if (freshLevel < RadiationLevel.Medium || now < nextMeasurement.GetValueOrDefault(counter) ||
                Scope(carrier.CurrentHull) is not { } scope) { continue; }
            nextMeasurement[counter] = now + 1;
            Measure(carrier, scope, freshLevel, now);
        }

        foreach (var counter in nextMeasurement.Keys.Where(counter => !readings.Carriers.ContainsKey(counter)).ToArray())
        {
            nextMeasurement.Remove(counter);
        }
        foreach (var threat in threats.Values.ToArray()) { CheckSilence(threat, now); }
        foreach (var (npc, listener) in listeners.ToArray())
        {
            if (npc.Removed || npc.IsDead || (listener.Known.Count == 0 && listener.Goal == null))
            {
                listener.Stop();
                listeners.Remove(npc);
                continue;
            }
            if (Scope(npc.CurrentHull) is not { } scope || !CanListen(npc, scope))
            {
                listener.Stop();
                continue;
            }
            if (scope != listener.Scope)
            {
                listener.Stop();
                listener.Scope = scope;
            }
            UpdateListener(npc, listener, now);
        }
    }

    internal void Reset()
    {
        foreach (var listener in listeners.Values) { listener.Stop(); }
        listeners.Clear();
        threats.Clear();
        nextMeasurement.Clear();
        candidates = Array.Empty<RadiationSources.Source>();
        nextSourceScan = 0;
        untilUpdate = 0;
        readings = null;
    }

    private void Measure(Character carrier, Submarine scope, RadiationLevel level, double now)
    {
        var witnesses = Character.CharacterList.Where(npc => CanListen(npc, scope) && Scope(npc.CurrentHull) == scope &&
            Vector2.DistanceSquared(npc.WorldPosition, carrier.WorldPosition) <= HearingRange * HearingRange).ToArray();
        if (witnesses.Length == 0) { return; }
        if (now >= nextSourceScan)
        {
            nextSourceScan = now + 1;
            SourceScans++;
            candidates = RadiationSources.Capture().ToArray();
        }

        bool explicitRod = false;
        bool found = false;
        foreach (var candidate in candidates)
        {
            if (candidate.Entity.Removed) { continue; }
            var (room, position) = RadiationSources.Locate(candidate.Entity);
            if (room == null || Scope(room) != scope ||
                Vector2.DistanceSquared(position, carrier.WorldPosition) > candidate.Range * candidate.Range ||
                (room != carrier.CurrentHull && !carrier.CanSeeTarget(candidate.Entity))) { continue; }
            if (candidate.IsRod) { explicitRod = true; continue; }
            Observe(new SourceKey(candidate.Entity, null, default), Place.At(room, position), scope, witnesses, level,
                candidate.Range, now);
            found = true;
        }
        if (!found && !explicitRod && carrier.CurrentHull is { } hull)
        {
            var place = Place.At(hull, carrier.WorldPosition);
            // ER can still play the tail of a reading after the emitter stops. Keep the local
            // alarm rather than logging an extra unknown source at the same measurement point.
            var nearby = threats.Values.FirstOrDefault(threat => !threat.Cleared && threat.Scope == scope &&
                SameArea(threat.Place, place) && !threat.ClearedLocations.Any(old => SameArea(old, place)));
            if (nearby != null)
            {
                Observe(nearby.Key, nearby.Place, scope, witnesses, level, nearby.Range, now);
                return;
            }
            var cell = new Point((int)MathF.Floor(place.Offset.X / 150), (int)MathF.Floor(place.Offset.Y / 150));
            Observe(new SourceKey(null, hull, cell), place, scope, witnesses, level, 325, now);
        }
    }

    private void Observe(SourceKey key, Place place, Submarine scope, Character[] witnesses, RadiationLevel level, float range, double now)
    {
        if (!threats.TryGetValue(key, out var threat) || threat.Cleared)
        {
            threat = new Threat(key, scope, place);
            threats[key] = threat;
        }
        threat.Scope = scope;
        threat.Place = place;
        threat.Level = level;
        threat.Range = range;
        threat.QuietCounter = null;
        if (threat.ClearedLocations.RemoveAll(old => SameArea(old, place)) > 0) { threat.ReportedPlace = null; }
        foreach (var witness in witnesses) { Learn(witness, scope, threat); }

        var speaker = SelectReporter(witnesses, scope);
        if (speaker == null || (threat.ReportedPlace is { } reported &&
            (SameArea(reported, place) || now < threat.NextReport))) { return; }
        threat.ReportedPlace = place;
        threat.NextReport = now + 10;
        Report(speaker, scope, threat, place, clear: false, locationOnly: false);
    }

    private void CheckSilence(Threat threat, double now)
    {
        if (readings == null || now < threat.NextClearCheck) { return; }
        if (threat.Cleared && !listeners.Values.Any(listener =>
                listener.Known.TryGetValue(threat.Key, out var known) && known.Threat == threat))
        {
            threats.Remove(threat.Key);
            return;
        }
        Place? actual = CurrentPlace(threat.Key.Entity);
        foreach (var (counter, carrier) in readings.Carriers)
        {
            if (readings.LevelAt(carrier) != RadiationLevel.Quiet || Scope(carrier.CurrentHull) is not { } scope ||
                VerificationPlace(carrier, threat, actual) is not { } verification) { continue; }
            var (place, locationOnly) = verification;

            if (threat.QuietCounter != counter || !SameArea(threat.QuietPlace, place) ||
                now - threat.QuietLastSample > UpdateInterval * 1.75 || threat.LocationOnly != locationOnly)
            {
                threat.QuietCounter = counter;
                threat.QuietPlace = place;
                threat.QuietSince = now;
                threat.LocationOnly = locationOnly;
            }
            threat.QuietLastSample = now;
            if (now - threat.QuietSince < SilenceDuration) { return; }
            var witnesses = Character.CharacterList.Where(npc => CanListen(npc, scope) && Scope(npc.CurrentHull) == scope &&
                Vector2.DistanceSquared(npc.WorldPosition, carrier.WorldPosition) <= HearingRange * HearingRange).ToArray();
            var speaker = SelectReporter(witnesses, scope);
            bool alreadyReported = locationOnly ? threat.ClearedLocations.Any(old => SameArea(old, place)) : threat.Cleared;
            if (!alreadyReported && speaker != null)
            {
                Report(speaker, scope, threat, place, clear: true, locationOnly);
                if (locationOnly) { threat.ClearedLocations.Add(place); }
                else { threat.Cleared = true; }
            }
            foreach (var witness in witnesses) { ClearKnowledge(witness, threat, place, locationOnly); }
            threat.NextClearCheck = now + 1;
            return;
        }
        threat.QuietCounter = null;
    }

    private static bool CanVerify(Character carrier, Place place) => carrier.CurrentHull == place.Room &&
        Vector2.DistanceSquared(carrier.WorldPosition, place.WorldPosition) <= VerificationRange * VerificationRange;

    private (Place Place, bool LocationOnly)? VerificationPlace(Character carrier, Threat threat, Place? actual)
    {
        if (actual is { } current && CanVerify(carrier, current) &&
            threat.Key.Entity is ISpatialEntity entity && carrier.CanSeeTarget(entity))
        {
            return (current, false);
        }
        if ((threat.Key.Entity == null || threat.Key.Entity.Removed) && CanVerify(carrier, threat.Place))
        {
            return (threat.Place, false);
        }
        foreach (var listener in listeners.Values)
        {
            if (listener.Known.TryGetValue(threat.Key, out var known) && known.Threat == threat && !known.ClearedLocation &&
                CanVerify(carrier, known.Place) && (!actual.HasValue || !SameArea(actual.Value, known.Place)))
            {
                return (known.Place, true);
            }
        }
        return null;
    }

    private void Report(Character speaker, Submarine scope, Threat threat, Place place, bool clear, bool locationOnly)
    {
        if (clear) { AllClears++; }
        else { Announcements++; }
        bool radio = !scope.Info.IsOutpost && ChatMessage.CanUseRadio(speaker);
        var channel = radio ? ChatMessageType.Radio : ChatMessageType.Default;
        bool point = locationOnly || threat.Key.Entity == null || RadiationSources.IsAreaEmitter(threat.Key.Entity);
        string line = clear ? (point ? "clear.location" : "clear.source") : (point ? "warning.location" : "warning.source");
        string source = threat.Key.Entity switch { Character npc => npc.DisplayName, Item item => item.Name, _ => "" };
        speaker.Speak(TextManager.Get("enhancedreactorai.radiation." + line).Value
            .Replace("[source]", source).Replace("[room]", place.Room.DisplayName.Value), channel);

        foreach (var npc in Character.CharacterList)
        {
            if (!CanListen(npc, scope) || Scope(npc.CurrentHull) != scope ||
                (npc != speaker && !scope.Info.IsOutpost && !CanReceive(speaker, npc, radio))) { continue; }
            if (!clear) { Learn(npc, scope, threat); }
            else { ClearKnowledge(npc, threat, place, locationOnly); }
        }
    }

    private void ClearKnowledge(Character npc, Threat threat, Place place, bool locationOnly)
    {
        if (!listeners.TryGetValue(npc, out var listener) || !listener.Known.TryGetValue(threat.Key, out var known) ||
            known.Threat != threat) { return; }
        if (!locationOnly) { listener.Known.Remove(threat.Key); }
        else if (SameArea(known.Place, place)) { known.ClearedLocation = true; }
    }

    private static bool CanReceive(Character speaker, Character listener, bool radio)
    {
        float range = ChatMessage.SpeakRange * (1 - speaker.SpeechImpediment / 100);
        if (ChatMessage.GetGarbleAmount(listener, speaker, range, obstructionMultiplier: 3) < 1) { return true; }
        if (!radio || speaker.Inventory == null || listener.Inventory == null) { return false; }
        foreach (var sender in speaker.Inventory.AllItems)
        {
            if (sender.GetComponent<WifiComponent>() is not { LinkToChat: true } transmitter ||
                !speaker.HasEquippedItem(sender) || !transmitter.CanTransmit()) { continue; }
            foreach (var receiver in listener.Inventory.AllItems)
            {
                if (receiver.GetComponent<WifiComponent>() is { LinkToChat: true } receiving &&
                    listener.HasEquippedItem(receiver) && receiving.CanReceive(transmitter) &&
                    ChatMessage.GetGarbleAmount(receiver, sender, transmitter.Range, obstructionMultiplier: 0) < 1) { return true; }
            }
        }
        return false;
    }

    private void Learn(Character npc, Submarine scope, Threat threat)
    {
        if (!listeners.TryGetValue(npc, out var listener))
        {
            listener = new Listener(scope);
            listeners.Add(npc, listener);
        }
        if (!listener.Known.TryGetValue(threat.Key, out var known) || known.Threat != threat)
        {
            listener.Known[threat.Key] = new Knowledge(threat, threat.Place);
        }
        else
        {
            known.Place = threat.Place;
            known.Level = threat.Level;
            known.Range = threat.Range;
            known.ClearedLocation = false;
        }
    }

    private void UpdateListener(Character npc, Listener listener, double now)
    {
        if (npc.AIController is not HumanAIController ai || npc.CurrentHull is not { } room) { return; }
        foreach (var known in listener.Known.Values)
        {
            if (known.Threat.Key.Entity is { } entity && CurrentPlace(entity) is { } current &&
                (current.Room != known.Place.Room || Vector2.DistanceSquared(current.Offset, known.Place.Offset) > 16 * 16) &&
                Scope(current.Room) == listener.Scope &&
                Vector2.DistanceSquared(npc.WorldPosition, current.WorldPosition) <= ObservationRange * ObservationRange &&
                CanObserve(npc, entity))
            {
                if (!SameArea(known.Place, current)) { known.ClearedLocation = false; }
                known.Place = current;
            }
        }

        var manager = ai.ObjectiveManager;
        var objective = manager.CurrentObjective;
        if (npc.IsIncapacitated || npc.IsHandcuffed || manager.CurrentOrder != null ||
            FirefighterPreference.HasFireWork(manager) ||
            (objective != listener.Goal && objective is not AIObjectiveIdle { Behavior: not AIObjectiveIdle.BehaviorType.StayInHull }))
        {
            listener.Stop();
            return;
        }

        bool IsHazardous(Hull hull, Vector2 position) => listener.Known.Values.Any(known =>
            !known.ClearedLocation && known.Level >= RadiationLevel.Medium && known.Threat.Key.Entity != npc && known.Place.Room == hull &&
            Vector2.DistanceSquared(position, known.Place.WorldPosition) <= known.Range * known.Range);

        bool danger = IsHazardous(room, npc.WorldPosition);
        bool unsafeIdleTarget = objective is AIObjectiveIdle { TargetHull: { } idleRoom } && IsHazardous(idleRoom, idleRoom.WorldPosition);
        if (!danger && !unsafeIdleTarget && (listener.Goal == null || listener.Refuge == room))
        {
            listener.Stop();
            return;
        }
        if (listener.Goal is { Abandon: false, IsCompleted: false } && listener.Refuge is { } previous &&
            IsSafe(previous) && !IsHazardous(previous, previous.WorldPosition)) { return; }
        listener.Stop();
        if (now < listener.RetryAt) { return; }
        listener.RetryAt = now + 2;
        RefugeSearches++;
        var refuge = danger ? room.GetConnectedHulls(includingThis: false)
            .Where(hull => hull.Submarine == room.Submarine && IsSafe(hull) && !IsHazardous(hull, hull.WorldPosition) &&
                !ai.UnreachableHulls.Contains(hull) && !ai.UnsafeHulls.Contains(hull))
            .OrderBy(hull => Vector2.DistanceSquared(npc.WorldPosition, hull.WorldPosition)).FirstOrDefault() : room;
        if (refuge == null || !IsSafe(refuge)) { return; }
        var goal = new AvoidRadiationMovement(refuge, npc, manager);
        listener.Goal = goal;
        listener.Refuge = refuge;
        manager.AddObjective(goal);
        manager.SortObjectives();
    }

    private static bool IsSafe(Hull hull) => !hull.Removed && hull.OxygenPercentage > 35 && hull.WaterPercentage < 50 &&
        hull.LethalPressure <= 0 && hull.FireSources.Count == 0;

    private static bool CanObserve(Character observer, Entity entity) =>
        (entity is not Item { ParentInventory: not null } item ||
            item.ParentInventory.Owner is Character carrier && carrier.HeldItems.Contains(item)) &&
        observer.CanSeeTarget(entity);

    private static bool CanListen(Character npc) => npc.IsBot && !npc.Removed && !npc.IsDead && npc.AIController is HumanAIController;

    private static bool CanListen(Character npc, Submarine scope) => CanListen(npc) &&
        (scope.Info.IsOutpost || npc.IsOnFriendlyTeam(scope.TeamID));

    private static bool CanReport(Character npc) => npc.CanSpeak && !npc.IsIncapacitated && npc.SpeechImpediment < 100;

    private static Character? SelectReporter(Character[] witnesses, Submarine scope) =>
        (scope.Info.IsOutpost ? null : witnesses.FirstOrDefault(npc => CanReport(npc) && ChatMessage.CanUseRadio(npc))) ??
        witnesses.FirstOrDefault(CanReport);

    private static Submarine? Scope(Hull? hull)
    {
        if (hull?.Submarine is not { Removed: false } sub) { return null; }
        if (sub.Info.IsOutpost) { return Level.Loaded?.StartOutpost == sub ? sub : null; }
        return Submarine.MainSubs.FirstOrDefault(main => main != null && main.TeamID == sub.TeamID &&
            (main == sub || main.IsConnectedTo(sub)));
    }

    private static Place? CurrentPlace(Entity? entity)
    {
        if (entity is not { Removed: false }) { return null; }
        var (room, position) = RadiationSources.Locate(entity);
        return room is { Removed: false } ? Place.At(room, position) : null;
    }

    private static bool SameArea(Place first, Place second) => first.Room == second.Room &&
        Vector2.DistanceSquared(first.Offset, second.Offset) <= VerificationRange * VerificationRange;

    private readonly record struct SourceKey(Entity? Entity, Hull? Site, Point Cell);
    private readonly record struct Place(Hull Room, Vector2 Offset)
    {
        internal Vector2 WorldPosition => Room.WorldPosition + Offset;
        internal static Place At(Hull room, Vector2 worldPosition) => new(room, worldPosition - room.WorldPosition);
    }

    private sealed class Threat(SourceKey key, Submarine scope, Place place)
    {
        internal readonly SourceKey Key = key;
        internal Submarine Scope = scope;
        internal Place Place = place;
        internal RadiationLevel Level;
        internal float Range;
        internal Place? ReportedPlace;
        internal double NextReport;
        internal Item? QuietCounter;
        internal Place QuietPlace;
        internal double QuietSince;
        internal double QuietLastSample;
        internal bool LocationOnly;
        internal bool Cleared;
        internal double NextClearCheck;
        internal readonly List<Place> ClearedLocations = new();
    }

    private sealed class Knowledge(Threat threat, Place place)
    {
        internal readonly Threat Threat = threat;
        internal RadiationLevel Level = threat.Level;
        internal float Range = threat.Range;
        internal Place Place = place;
        internal bool ClearedLocation;
    }

    private sealed class Listener(Submarine scope)
    {
        internal Submarine Scope = scope;
        internal readonly Dictionary<SourceKey, Knowledge> Known = new();
        internal AvoidRadiationMovement? Goal;
        internal Hull? Refuge;
        internal double RetryAt;

        internal void Stop()
        {
            if (Goal != null) { Goal.Abandon = true; }
            Goal = null;
            Refuge = null;
        }
    }

    private sealed class AvoidRadiationMovement : AIObjectiveGoTo
    {
        internal AvoidRadiationMovement(Hull refuge, Character npc, AIObjectiveManager manager)
            : base(refuge, npc, manager, repeat: true, getDivingGearIfNeeded: false)
        {
            AllowGoingOutside = false;
            SpeakIfFails = false;
            PriorityGetter = () => 1.5f;
        }
    }
}
