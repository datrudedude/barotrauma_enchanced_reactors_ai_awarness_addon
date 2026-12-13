using System.Reflection;
using Barotrauma;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private const BindingFlags InternalInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private Type TimingType(string name) => ModAssembly.GetType("EnhancedReactorAI." + name, true)!;

    private void TimedCleanup(string route) =>
        RunBalance(new BalanceRun(route, "carry", "both", 220, Limit: 15, Required: true), 0.5, 0.5);

    private void CheckTreatmentTrips(Character worker, Character patient, Item tank, params string[] expected)
    {
        var steps = new HashSet<string>();
        Until(() =>
        {
            var timer = Property(TreatmentOf(worker), "Timer");
            if (Property(timer, "Step") is { } step)
            {
                steps.Add(step.ToString()!);
                Check((double)Property(timer, "Limit")! >= 5, "Treatment travel has no minimum allowance.");
            }
            return tank.Condition < tank.MaxCondition && ContaminationOf(patient) < 40;
        }, 55, $"No treatment after travel ({string.Join(",", expected)}).");
        Check(expected.All(steps.Contains), $"Missing treatment legs. Observed {string.Join(",", steps)}.");
    }

    private object TestLeg(Entity access, Entity resource, string step, double seconds)
    {
        var travel = Activator.CreateInstance(TimingType("RadiationTravel"), access,
            Enum.Parse(TimingType("TravelStep"), step), resource, null, false, 0f, true);
        return Activator.CreateInstance(TimingType("RadiationRoute"), travel, null, access.WorldPosition,
            0d, 0d, seconds, false)!;
    }

    private void TravelClockRules()
    {
        var worker = SpawnCharacter("engineer", 0, player: true);
        var suit = SpawnItem(SuitId, 0);
        var tongs = SpawnItem(TongsId, 20);
        var type = TimingType("TravelTimer");
        var timer = Activator.CreateInstance(type, BindingFlags.Public | InternalInstance, null, new[] { worker }, null)!;
        void Start(object leg) => type.GetMethod("Start", InternalInstance)!.Invoke(timer, new[] { leg });
        Start(TestLeg(room, suit, "Suit", 12));
        Check(Property(timer, "Limit") is 18d, "Wrong travel margin.");
        var progress = Property(timer, "Progress");
        var start = type.GetField("started", InternalInstance)!;
        start.SetValue(timer, Timing.TotalTimeUnpaused - 17);
        Start(TestLeg(suit, suit, "Suit", 1));
        Check(Property(timer, "Limit") is 18d && (double)Property(timer, "Elapsed")! > 16 &&
            progress == Property(timer, "Progress"), "A new access point or a route review reset the clock.");
        start.SetValue(timer, Timing.TotalTimeUnpaused - 19);
        Check(Property(timer, "Expired") is true, "The clock did not expire.");
        var stalled = progress!.GetType().GetMethod("IsStalled", InternalInstance)!;
        bool Stalled(double at) => (bool)stalled.Invoke(progress, new object[] { worker, room, true, at })!;
        Check(!Stalled(0) && !Stalled(4.99), "Stationary approach failed before the stall threshold.");
        Start(TestLeg(room, suit, "Suit", 0));
        Check(Stalled(5), "Repeated arrival reset stall detection.");
        Start(TestLeg(room, tongs, "Tongs", 1));
        Check(Property(timer, "Limit") is 5d && Property(timer, "Elapsed") is 0d &&
            progress != Property(timer, "Progress"), "A different item inherited the previous clock.");
    }

    private void TravelSpeeds()
    {
        var worker = SpawnCharacter("engineer", 0, player: true);
        var planner = TimingType("RadiationRoutePlanner");
        var field = Activator.CreateInstance(planner.GetNestedType("ThreatField", BindingFlags.NonPublic)!,
            InternalInstance, null, new object[] { Array.CreateInstance(TimingType("RadiationThreat"), 0), worker }, null);
        var measure = planner.GetMethod("MeasureSegment", BindingFlags.NonPublic | BindingFlags.Static)!;
        var ladder = WayPoint.WayPointList.First(p => p.Ladders != null);
        void Verify(Vector2 origin, WayPoint? node, double speed)
        {
            var end = origin + new Vector2(50, 0);
            foreach (double risk in new[] { 1d, 0.1d })
            {
                var result = ((double Dose, double Seconds))measure.Invoke(null, new object?[]
                    { worker, field, risk, false, false, origin, end, node, null, true })!;
                Check(result.Dose == 0 && Math.Abs(result.Seconds - 0.5 / speed) < 0.001,
                    $"Unexpected duration on a safe leg ({result.Seconds}, {speed}).");
            }
        }
        Verify(room.WorldPosition, null, worker.AnimController.GetSpeed(AnimationType.Walk));
        Verify(room.WorldPosition, ladder, worker.AnimController.WalkParams.ClimbSpeed);
        Verify(new Vector2(-100000, -100000), null, worker.AnimController.GetSpeed(AnimationType.SwimSlow));
    }

    private void CleanupBudgetRules()
    {
        var worker = SpawnCharacter("engineer", 0, player: true);
        var rod = SpawnItem(SpentRodId, 0);
        var crate = SpawnItem(CrateId, 40);
        var type = TimingType("EngineerCleanup");
        var choice = Activator.CreateInstance(type.GetNestedType("Choice", BindingFlags.NonPublic)!,
            new object?[] { crate, null, null, null });
        object Plan(double seconds)
        {
            var legs = Array.CreateInstance(TimingType("RadiationRoute"), 2);
            legs.SetValue(TestLeg(crate, crate, "Crate", 0), 0);
            legs.SetValue(TestLeg(rod, rod, "Rod", seconds), 1);
            return Activator.CreateInstance(TimingType("RadiationPlan"), legs, 0d, 0d)!;
        }
        foreach (var sub in new[] { outpost, Submarine.MainSub })
        {
            var job = Activator.CreateInstance(type, InternalInstance, null,
                new object?[] { worker, rod, sub, choice, Timing.TotalTimeUnpaused }, null)!;
            void Review(double seconds) => type.GetProperty("Route", InternalInstance)!.SetValue(job, Plan(seconds));
            double Budget() => (double)Property(job, "SecondsRemaining")!;
            Review(1);
            Check(Math.Abs(Budget() - (sub == outpost ? 75 : 40)) < 0.001, "Missing cleanup minimum.");
            type.GetMethod("ChangeChoice", InternalInstance)!.Invoke(job, new[] { choice });
            Review(60);
            Check(Math.Abs(Budget() - 95) < 0.001, "Wrong crate budget or zero-distance leg charged.");
            Review(59);
            Check(Math.Abs(Budget() - 95) < 0.001, "Routine review reset the overall allowance.");
            var timer = Property(job, "Timer")!;
            var start = timer.GetType().GetMethod("Start", InternalInstance)!;
            start.Invoke(timer, new[] { TestLeg(crate, crate, "Crate", 10) });
            type.GetMethod("EndTravel", InternalInstance)!.Invoke(job, new object[] { "arrived" });
            start.Invoke(timer, new[] { TestLeg(rod, rod, "Rod", 60) });
            type.GetMethod("ChangeChoice", InternalInstance)!.Invoke(job, new[] { choice });
            Review(30);
            Check(Math.Abs(Budget() - 110) < 0.001, "Lost the completed crate or active rod allowance.");
            var clock = timer.GetType().GetField("started", InternalInstance)!;
            clock.SetValue(timer, Timing.TotalTimeUnpaused - 41);
            Check(Property(timer, "Expired") is false, "The long transition ended at the old 40-second limit.");
            type.GetMethod("EndTravel", InternalInstance)!.Invoke(job, new object[] { "replaced" });
            type.GetMethod("ChangeChoice", InternalInstance)!.Invoke(job, new[] { choice });
            Review(30);
            Check(Math.Abs(Budget() - 106) < 0.001, "A replacement kept the interrupted leg's unused allowance.");
        }
    }
}
