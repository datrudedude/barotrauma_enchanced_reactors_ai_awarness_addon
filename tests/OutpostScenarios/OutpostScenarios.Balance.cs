using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Barotrauma;

internal sealed partial class OutpostScenarios
{
    private sealed record BalanceRun(string Name, string Route, string Gear, int Offset,
        string Role = "engineer", bool PreEquip = false, bool SecondSource = false, bool Sick = false, double? Limit = null, bool Required = false);

    private IEnumerable<(string Name, Action Run)> BalanceCases()
    {
        var fixtures = new BalanceRun[]
        {
            new("onpath", "onpath", "both", 220),
            new("short", "short", "both", -220),
            new("stage", "long", "both", -220),
            new("near", "carry", "both", 10),
            new("detour", "carry", "both", -120),
            new("suit", "carry", "suit", 10),
            new("tongs", "carry", "tongs", 10),
            new("tongs-detour", "carry", "tongs", -70),
            new("tongs-margin", "carry", "tongs", -25),
            new("sick", "carry", "both", -50, "assistant", Sick: true),
            new("equipped", "carry", "tongs", -120, PreEquip: true),
            new("additional", "carry", "both", 10, "mechanic", SecondSource: true)
        };
        foreach (double weight in new[] { 0.5, 0.75, 1.0 })
        foreach (double protection in new[] { 0.5, 0.75, 0.9 })
        foreach (var fixture in fixtures)
        {
            yield return (FormattableString.Invariant($"route balance {weight:F2} {protection:F2} {fixture.Name}"),
                () => RunBalance(fixture, weight, protection));
        }
    }

    private IEnumerable<(string Name, Action Run)> TimeCases()
    {
        foreach (double limit in new[] { 15d, 30d, 45d, 60d, 90d })
        foreach (double weight in new[] { 0.5, 0.75 })
        foreach (string route in new[] { "near", "remote", "remote-sick", "remote-tools", "remote-crate" })
        {
            var fixture = new BalanceRun(route, "carry", "both", 220, Sick: route == "remote-sick", Limit: limit);
            yield return (FormattableString.Invariant($"travel study {limit} {weight:F2} {route}"),
                () => RunBalance(fixture, weight, weight));
        }
    }

    private void RunBalance(BalanceRun fixture, double weight, double protection)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var profile = ModAssembly.GetType("EnhancedReactorAI.RouteProfile", true)!;
        var cleanup = profile.GetProperty("Cleanup", flags)!;
        var tongs = ModAssembly.GetType("EnhancedReactorAI.RadiationRoutePlanner", true)!.GetProperty("TongsProtection", flags)!;
        var original = cleanup.GetValue(null);
        var originalTongs = tongs.GetValue(null);
        try
        {
            cleanup.SetValue(null, Activator.CreateInstance(profile, weight, fixture.Limit ?? 45d, false));
            tongs.SetValue(null, protection);
            PickupStudy("reactorcab", fixture.Route, fixture.Gear, fixture, weight, protection);
        }
        finally
        {
            cleanup.SetValue(null, original);
            tongs.SetValue(null, originalTongs);
        }
    }

    private void ObserveBalance(BalanceRun fixture, Character worker, Item rod, Item destination, Item? suit, Item? grip,
        double weight, double protection)
    {
        var jobs = (IDictionary)Field(Field(ModUpdate.Target, "cleanup"), "jobs")!;
        double start = Timing.TotalTimeUnpaused;
        double? prediction = null, budget = null, suitedAt = null;
        double? pickup = null, cost = null, exposure = null;
        bool choseSuit = false, choseTongs = false, wore = false, held = false, manual = false, used = false;
        int attempts = 0, changes = 0;
        object? last = null;
        Character? previous = null;
        float Sickness() => worker.CharacterHealth.GetAfflictionStrengthByIdentifier(RadiationSickness);
        float initial = Sickness();
        var timer = Stopwatch.StartNew();
        Until(() =>
        {
            if (jobs[rod] is { } job && job != last)
            {
                last = job;
                attempts++;
                var actor = (Character)Property(job, "Responder")!;
                if (previous != null && previous != actor) { changes++; }
                previous = actor;
                if (attempts == 1)
                {
                    choseSuit = Property(job, "Suit") != null;
                    choseTongs = Property(job, "Tongs") != null;
                    var plan = Property(job, "Route");
                    prediction = (double?)Property(plan, "Seconds");
                    budget = (double?)Property(job, "SecondsRemaining");
                    cost = (double?)Property(plan, "Cost");
                    exposure = (double?)Property(plan, "Exposure");
                }
            }
            wore |= suit != null && worker.HasEquippedItem(suit);
            if (wore) { suitedAt ??= Timing.TotalTimeUnpaused - start; }
            held |= grip != null && worker.HasEquippedItem(grip);
            manual |= rod.ParentInventory == worker.Inventory;
            used |= grip != null && rod.ParentInventory == grip.OwnInventory;
            if (manual || used) { pickup ??= Timing.TotalTimeUnpaused - start; }
            return rod.ParentInventory?.Owner == destination;
        }, fixture.Limit == null ? 25 : 65, null);
        timer.Stop();
        if (fixture.Required)
        {
            Check(rod.ParentInventory?.Owner == destination && attempts == 1 && budget > 40 && exposure <= fixture.Limit,
                $"Remote trip did not finish in one expanded budget ({budget}, {attempts}, {exposure}).");
            if (fixture.Name == "remote")
            {
                Check(suitedAt > 5 && wore && used, $"Expected a distant suit and tongs, got {suitedAt}, {used}.");
            }
        }
        Console.WriteLine("BALANCE " + JsonSerializer.Serialize(new
        {
            fixture.Name, fixture.Limit, prediction, budget, weight, protection, worker = worker.ID, rod = rod.ID, start, cost, exposure,
            movement = cost - weight * exposure, choseSuit, choseTongs, wore, held,
            manual, used, delivered = rod.ParentInventory?.Owner == destination, pickup, attempts, changes,
            elapsed = Timing.TotalTimeUnpaused - start, sicknessDelta = Sickness() - initial, wallMs = timer.Elapsed.TotalMilliseconds
        }));
    }
}
