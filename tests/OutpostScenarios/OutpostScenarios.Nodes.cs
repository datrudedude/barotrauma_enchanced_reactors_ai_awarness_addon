using System.Diagnostics;
using System.Reflection;
using Barotrauma;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private object NodePlanner => Property(Field(ModUpdate.Target, "avoidance"), "Planner")!;
    private object NodeCache => Field(NodePlanner, "Nodes")!;
    private long CacheCount(string counter) => (long)Property(NodeCache, counter)!;
    private object PersonalField(Character npc) => NodePlanner.GetType().GetMethod("For", InternalInstance)!
        .Invoke(NodePlanner, new object[] { npc })!;

    private static double NodeLevel(object field, WayPoint node)
    {
        var value = field.GetType().GetMethod("At", InternalInstance, new[] { typeof(WayPoint) })!
            .Invoke(field, new object[] { node });
        return (double)Property(value, "Level")!;
    }

    private object? SelectNode(Character npc, params Hull[] options) =>
        NodePlanner.GetType().GetMethod("ChooseRefuge", InternalInstance)!.Invoke(NodePlanner,
            new object[] { npc, npc.CurrentHull, options, (Func<Hull, bool>)(_ => true) });

    private void ReportRodAt(Character witness, Item rod, Hull hull, Vector2 position)
    {
        var key = Activator.CreateInstance(TimingType("ThreatKey"),
            Enum.Parse(TimingType("RadiationThreatKind"), "ExposedRod"), rod, null, Point.Zero);
        var place = Activator.CreateInstance(TimingType("ThreatPlace"), hull, position - hull.WorldPosition);
        RadiationResponse!.GetType().GetMethod("Observe", InternalInstance)!.Invoke(RadiationResponse,
            new object?[] { key, place, hull.Submarine, new[] { witness }, Enum.Parse(TimingType("RadiationLevel"), "High"),
                650f, Timing.TotalTimeUnpaused, null });
    }

    private static WayPoint[] Deck(Hull hull) => WayPoint.WayPointList
        .Where(p => p.SpawnType == SpawnType.Path && !p.Removed && !p.IsDisabled && p.CurrentHull == hull &&
            p.ConnectedGap == null && p.Ladders == null && p.Stairs == null)
        .OrderBy(p => p.WorldPosition.X).ToArray();

    private static WayPoint[] LongDeck() => Hull.HullList.Where(h => h.Submarine == Submarine.MainSub)
        .Select(Deck).Where(points => points.Length > 1)
        .MaxBy(points => points[^1].WorldPosition.X - points[0].WorldPosition.X)!;

    internal void RunNodeBenchmark()
    {
        var carrier = SpawnCharacter("assistant", 0, player: true);
        carrier.GodMode = true;
        var rods = new[] { SpawnItem(RodId, 0), SpawnItem(RodId, 0) };
        foreach (var rod in rods)
        {
            Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not carry both sources.");
            rod.AddTag(Active);
        }
        for (int i = 0; i < 6; i++)
        {
            var witness = SpawnCharacter("assistant", -100 + 40 * i);
            witness.GodMode = true;
            HoldPosition(witness);
            foreach (var rod in rods) { ReportRodAt(witness, rod, room, carrier.WorldPosition); }
        }
        Advance(4);
        var samples = new double[600];
        for (int run = 1; run <= 3; run++)
        {
            long rays = CacheCount("Rays"), hits = CacheCount("Hits"), evaluations = CacheCount("Evaluations");
            for (int frame = 0; frame < samples.Length; frame++)
            {
                Timing.TotalTime += Step;
                Timing.TotalTimeUnpaused += Step;
                GameMain.GameScreen.Update(Step);
                long start = Stopwatch.GetTimestamp();
                foreach (var hook in postUpdate) { hook(Step); }
                samples[frame] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            }
            Array.Sort(samples);
            Console.WriteLine($"BENCH nodes run={run} mean-us={samples.Average():F2} p95-us={samples[569]:F2} " +
                $"rays={CacheCount("Rays") - rays} evaluations={CacheCount("Evaluations") - evaluations} " +
                $"hits={CacheCount("Hits") - hits}");
            Check(CacheCount("Rays") > rays && CacheCount("Hits") > hits, "The benchmark did not use shared rays.");
        }
    }

    private void NodeSources()
    {
        var npc = SpawnCharacter("assistant", 0);
        var unaware = SpawnCharacter("engineer", 0, compartment: GetSubmarineRoom());
        var point = Deck(room).First();
        // SpawnItem advances a native frame. Create all rods before seeding reports:
        // otherwise housekeeping can resolve an inactive rod between measurements.
        var reported = new[] { ("thoriumfuelrod", 1.5), ("fuelrod", 3.0),
            ("fulguriumfuelrod", 3.75), ("fulguriumfuelrodvolatile", 5.4), ("emptyfuelrod", 0.5) }
            .Select(pair => (Rod: SpawnItem(RodPrefab(pair.Item1).Identifier, 0, DistantPlayerRoom()),
                Tag: pair.Item1, Pulse: pair.Item2)).ToArray();
        double total = 0;
        foreach (var (rod, tag, pulse) in reported)
        {
            // The report describes the witnessed position, not the rod's current live location.
            ReportRodAt(npc, rod, room, point.WorldPosition);
            total += 4 * Math.Sqrt(pulse / 3);
            Check(Math.Abs(NodeLevel(PersonalField(npc), point) - total) < 0.0001,
                $"Wrong sum after {tag} or duplicate source contribution.");
        }
        Check(reported.All(source => !Knows(unaware, source.Rod)) && NodeLevel(PersonalField(unaware), point) == 0,
            "Knowledge crossed response areas.");
    }

    private void SharedNodeCache()
    {
        var h = GetSubmarineRoom();
        var a = SpawnCharacter("engineer", -20, compartment: h);
        var distant = Hull.HullList.Where(hull => hull.Submarine == h.Submarine && hull.WaterPercentage < 5)
            .MaxBy(hull => Vector2.DistanceSquared(hull.WorldPosition, h.WorldPosition))!;
        var b = SpawnCharacter("assistant", 0, compartment: distant);
        var rod = SpawnItem(RodId, 0, h);
        var node = Deck(h)[1];
        var position = node.WorldPosition + Vector2.UnitX * 35;
        ReportRodAt(a, rod, h, position);
        Check(!Knows(b, rod) && NodeLevel(PersonalField(b), node) == 0, "A cache entry informed a non-witness.");
        long rays = CacheCount("Rays"), hits = CacheCount("Hits");
        double value = NodeLevel(PersonalField(a), node);
        ReportRodAt(b, rod, h, position);
        Check(value > 0 && value == NodeLevel(PersonalField(b), node) && CacheCount("Rays") == rays + 1 &&
            CacheCount("Hits") > hits, "Two witnesses did not share the same physical sample.");
        ReportRodAt(b, rod, h, position + Vector2.UnitX * 140);
        Check(NodeLevel(PersonalField(b), node) < value && NodeLevel(PersonalField(a), node) == value,
            "A changed personal position reused or replaced another witness's result.");
        long before = CacheCount("Evaluations");
        RunPluginUpdate();
        ReportRodAt(a, rod, h, position);
        NodeLevel(PersonalField(a), node);
        Check(CacheCount("Evaluations") > before, "The next update kept stale physical samples.");
    }

    private void LocalNodeRefuge()
    {
        var deck = LongDeck();
        var start = deck[0];
        var hull = start.CurrentHull;
        var npc = SpawnCharacter("assistant", start.WorldPosition.X - hull.WorldPosition.X, compartment: hull);
        var patient = SpawnCharacter("assistant", start.WorldPosition.X - hull.WorldPosition.X, true, hull);
        npc.TeleportTo(start.WorldPosition);
        SeedPatientKnowledge(npc, patient, hull.Submarine, "Medium", start.WorldPosition - hull.WorldPosition);
        var field = PersonalField(npc);
        Check(NodeLevel(field, start) == 2 && NodeLevel(field, deck[^1]) == 0, "A local emitter filled an entire long room.");
        var firstSafe = deck.First(p => Vector2.DistanceSquared(p.WorldPosition, start.WorldPosition) >= 200 * 200);
        Check(Property(SelectNode(npc, hull), "Anchor") == firstSafe, "Did not choose the nearest safe node on this deck.");
        npc.TeleportTo(deck[^1].WorldPosition);
        Check(Property(SelectNode(npc, hull), "Hold") is true, "Left a safe position in the source room.");
        npc.TeleportTo(start.WorldPosition);
        Contaminate(patient, 40);
        Until(() => Vector2.Distance(npc.WorldPosition, start.WorldPosition) > 160 && npc.CurrentHull == hull,
            10, "The worker stopped at the room boundary instead of moving along the same deck.");
    }

    private void MissingNodeIndex()
    {
        var start = LongDeck()[0];
        var hull = start.CurrentHull;
        float offset = start.WorldPosition.X - hull.WorldPosition.X;
        var npc = SpawnCharacter("assistant", offset, compartment: hull);
        var patient = SpawnCharacter("assistant", offset, true, hull);
        npc.TeleportTo(start.WorldPosition);
        SeedPatientKnowledge(npc, patient, hull.Submarine, "Medium", start.WorldPosition - hull.WorldPosition);
        Check(Property(SelectNode(npc, hull), "Anchor") is WayPoint, "Expected a viable retreat before fault injection.");
        // Simulate missing room bindings without touching the game's waypoint graph or count.
        var index = (Dictionary<Hull, List<WayPoint>>)Field(NodeCache, "index")!;
        var saved = index.ToArray();
        try
        {
            index.Clear();
            Contaminate(patient, 40);
            Until(() => Withdrawal(npc) != null, 3, "Missing withdrawal during index fault.");
            Check(Property(Property(Withdrawal(npc), "Plan"), "Hold") is true && index.Count == 0,
                "Expected an observed hold without an observer-side index rebuild.");
        }
        finally
        {
            index.Clear();
            foreach (var pair in saved) { index.Add(pair.Key, pair.Value); }
        }
        Check(Property(SelectNode(npc, hull), "Anchor") is WayPoint, "Restoring the index did not restore retreat.");
    }

    private void NodePenalty()
    {
        var deck = LongDeck();
        var hull = deck[0].CurrentHull;
        var npc = SpawnCharacter("assistant", 0, compartment: hull);
        var patient = SpawnCharacter("assistant", 0, true, hull);
        var center = deck[deck.Length / 2];
        SeedPatientKnowledge(npc, patient, hull.Submarine, "Medium", center.WorldPosition - hull.WorldPosition);
        var field = PersonalField(npc);
        var method = field.GetType().GetMethod("Penalty", InternalInstance)!;
        double Cost(WayPoint a, WayPoint b) => (double)method.Invoke(field, new object[] { a, b })! /
            Vector2.Distance(a.WorldPosition, b.WorldPosition);
        var near = deck.First(p => p != center && NodeLevel(field, p) > 0);
        Check(NodeLevel(field, center) == 2 && NodeLevel(field, deck[0]) == 0 && NodeLevel(field, deck[^1]) == 0,
            "Expected an isolated radial source in the middle of the deck.");
        Check(Cost(deck[0], deck[^1]) == 0, "A direct edge sampled an intermediate point.");
        double full = Cost(center, near);
        Check(full > 0 && Math.Abs(Cost(center, deck[0]) * 2 - full) < 0.00001 &&
            Cost(center, deck[0]) == Cost(deck[0], center), "Penalty did not average both endpoints.");
    }

    private void CarriedNodeExposure()
    {
        var npc = SpawnCharacter("engineer", 0);
        var tongs = SpawnItem(TongsId, 0);
        var rod = SpawnItem(RodId, 0);
        var other = SpawnItem(RodId, 0);
        var node = Deck(room)[0];
        ReportRodAt(npc, rod, room, node.WorldPosition);
        ReportRodAt(npc, other, room, node.WorldPosition);
        var field = PersonalField(npc);
        Check(NodeLevel(field, node) == 8, "Expected two known uranium sources at the same position.");
        Check(npc.Inventory.TryPutItem(tongs, npc, Hands) && tongs.OwnInventory.TryPutItem(rod, npc),
            "Could not carry the source in tongs.");
        Check(NodeLevel(field, node) == 6 && NodeLevel(field, LongDeck()[0]) == 2,
            "Tongs attenuated the wrong emitter or counted a carried rod twice.");
    }

    private void NodeImprovement()
    {
        var deck = LongDeck();
        var start = deck[0];
        var h = start.CurrentHull;
        var npc = SpawnCharacter("engineer", start.WorldPosition.X - h.WorldPosition.X, compartment: h);
        var rod = SpawnItem(RodId, 0, h);
        npc.TeleportTo(start.WorldPosition);
        ReportRodAt(npc, rod, h, start.WorldPosition);
        var field = PersonalField(npc);
        double initial = NodeLevel(field, start);
        var first = deck.First(p => NodeLevel(field, p) <= 0.75 * initial);
        Check(first != deck[1] && NodeLevel(field, first) > NodeLevel(field, deck[^1]) &&
            Property(SelectNode(npc, h), "Anchor") == first, "Expected a meaningful intermediate step, not the global minimum.");
        NodePlanner.GetType().GetMethod("Reject", InternalInstance)!.Invoke(NodePlanner, new object[] { npc, first });
        var other = Property(SelectNode(npc, h), "Anchor") as WayPoint;
        Check(other != null && other != first && other.CurrentHull == h, "One rejected point blocked the whole room.");
        Check(npc.Inventory.TryPutItem(rod, npc, Hands), "Failed to carry the source.");
        Check(Property(SelectNode(npc, h), "Hold") is true, "Tried to outrun a carried source.");
    }

    private void NodeDoor()
    {
        var gap = Gap.GapList.Where(g => g.Submarine == Submarine.MainSub && g.IsHorizontal && g.IsRoomToRoom &&
            g.ConnectedDoor is { Impassable: false, IsBroken: false } && g.linkedTo.OfType<Hull>().Count() == 2 &&
            g.linkedTo.OfType<Hull>().All(h => Deck(h).Any(p => Vector2.Distance(p.WorldPosition, g.WorldPosition) < 150)))
            .OrderBy(g => g.ID).First();
        WayPoint Closest(Hull h) => Deck(h).MinBy(p => Vector2.DistanceSquared(p.WorldPosition, gap.WorldPosition))!;
        var sides = gap.linkedTo.OfType<Hull>().Select(Closest).OrderBy(p => p.WorldPosition.X).ToArray();
        var a = sides[0];
        var b = sides[1];
        var door = gap.ConnectedDoor;
        bool original = door.IsOpen;
        var npc = SpawnCharacter("engineer", b.WorldPosition.X - b.CurrentHull.WorldPosition.X, compartment: b.CurrentHull);
        HoldPosition(npc);
        var rod = SpawnItem(RodId, 0, a.CurrentHull);
        var source = a.WorldPosition;
        var clothing = SpawnItem("divingsuit".ToIdentifier(), 0, b.CurrentHull);
        Check(npc.Inventory.TryPutItem(clothing, npc, new[] { InvSlotType.OuterClothes }), "Cannot prevent a suit change.");
        var policy = Property(Field(ModUpdate.Target, "tasks"), "Radiation")!;
        var key = Activator.CreateInstance(TimingType("TaskKey"), Enum.Parse(TimingType("ResponseTaskKind"), "Treatment"), b);
        bool Eligible() => (bool)policy.GetType().GetMethod("Eligible", InternalInstance)!
            .Invoke(policy, new object?[] { npc, key, 5f })!;
        // Keep the same identified source alive while the physical door changes.
        rod.AddTag(Active);
        npc.GodMode = true;
        void Set(bool open)
        {
            Until(() =>
            {
                door.ShouldBeOpen = door.IsOpen = open;
                door.OpenState = open ? 1 : 0;
                return open ? gap.Open >= 0.99f : gap.Open <= 0.01f;
            }, 2, "Could not set the test door.");
            Advance(Step);
            RunPluginUpdate();
            ReportRodAt(npc, rod, a.CurrentHull, source);
        }
        try
        {
            Set(false);
            double closed = NodeLevel(PersonalField(npc), b);
            Check(Eligible(), "Closed door blocked the job.");
            Set(true);
            double exposed = NodeLevel(PersonalField(npc), b);
            Check(exposed > 2 && closed > 0 && Math.Abs(closed / exposed - 0.01) < 0.0001,
                $"Door not reflected across hulls: closed={closed}, open={exposed}.");
            Check(!Eligible(), "An open door failed to exclude the same task.");
            Set(false);
            Check(Eligible(), "The closed door did not restore the blocked task.");
            Check(Math.Abs(NodeLevel(PersonalField(npc), b) - closed) < 0.0001, "Closing did not invalidate the open ray.");
            var patient = SpawnCharacter("assistant", 0, true, a.CurrentHull);
            var nearby = gap.WorldPosition + new Vector2(-15, 0);
            SeedPatientKnowledge(npc, patient, a.Submarine, "High", nearby - a.CurrentHull.WorldPosition);
            Check(Math.Abs(NodeLevel(PersonalField(npc), b) - closed - 4) < 0.0001,
                "A closed door attenuated a NearbyCharacters pulse.");
        }
        finally
        {
            door.ShouldBeOpen = door.IsOpen = original;
            door.OpenState = original ? 1 : 0;
        }
    }

    private void NodeWall()
    {
        var deck = LongDeck();
        var npc = SpawnCharacter("assistant", 0, compartment: deck[0].CurrentHull);
        var rod = SpawnItem(RodId, 0, deck[0].CurrentHull);
        // Use the deck immediately above the command room, not a wetness-dependent spawn room.
        var upper = Hull.FindHull(deck[^1].WorldPosition + Vector2.UnitY * 256);
        Check(upper != null && upper != deck[0].CurrentHull, "Dugong upper deck not found.");
        var above = Deck(upper!)[1];
        var below = deck.MinBy(p => Math.Abs(p.WorldPosition.X - above.WorldPosition.X))!;
        var wall = Structure.WallList.Where(w => w.Submarine == above.Submarine && w.IsHorizontal &&
                w.WorldRect.Left < above.WorldPosition.X && w.WorldRect.Right > above.WorldPosition.X &&
                w.WorldPosition.Y > below.WorldPosition.Y && w.WorldPosition.Y < above.WorldPosition.Y)
            .MinBy(w => Math.Abs(w.WorldPosition.Y - (above.WorldPosition.Y + below.WorldPosition.Y) * 0.5f))!;
        Check(wall != null, "Dugong command-room ceiling missing.");
        int section = wall!.FindSectionIndex(above.WorldPosition, world: true, clamp: true);
        float prior = wall.SectionDamage(section);
        void Damage(float amount) => wall.SetDamage(section, amount, null, createNetworkEvent: false,
            createExplosionEffect: false, createWallDamageProjectiles: false);
        double Exposure()
        {
            RunPluginUpdate();
            ReportRodAt(npc, rod, above.CurrentHull, above.WorldPosition);
            return NodeLevel(PersonalField(npc), below);
        }
        try
        {
            Damage(0);
            double intact = Exposure();
            Damage(wall.MaxHealth * 0.8f);
            double leaking = Exposure();
            Check(wall.SectionIsLeaking(section) && intact > 0 && Math.Abs(leaking / intact - 10) < 0.001,
                $"Wrong bulkhead attenuation: intact={intact}, leaking={leaking}.");
            Damage(wall.MaxHealth);
            Check(Exposure() > leaking * 9.9, "A disabled wall section still blocked radiation.");
        }
        finally { Damage(prior); }
    }
}
