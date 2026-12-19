using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    internal void RunDrill(DrillRun run) => new CrewDrill(this, run).Play();

    // All setup happens before the first incident frame. Once it starts we only
    // observe: no forced orders, injected reports, invulnerability or cleanup.
    private sealed class CrewDrill(OutpostScenarios world, DrillRun run)
    {
        private readonly Submarine boat = Submarine.MainSub;
        private readonly Dictionary<Character, DrillActor> people = new();
        private readonly List<Character> enemies = new();
        private readonly Dictionary<Item, string> sources = new();
        private readonly Dictionary<Item, float> extinguishers = new();
        private readonly Hull hub = Room("subcenter");
        private readonly Hull upper = Room("airlockaccess");
        private readonly Hull command = Room("commandroom");
        private (Structure Wall, int Section, float Damage)? breach;
        private int frame;
        private double Time => Math.Round(frame / 60.0, 3);
        private bool DockAccident => run.Scenario is "docked" or "chaos";
        private bool Boarding => run.Scenario != "docked";
        private bool Chaos => run.Scenario == "chaos";
        private static Hull Room(string name) => Hull.HullList.First(h => h.Submarine == Submarine.MainSub && h.RoomName == "roomname." + name);

        internal void Play()
        {
            run.ServerBuild = world.ModAssembly.ManifestModule.ModuleVersionId.ToString();
            run.Duration = Chaos ? 105 : 60;
            Check(boat.IsConnectedTo(world.outpost), "Expected Dugong docked to a live outpost.");
            Rand.SetLocalRandom(run.Seed);
            Rand.SetSyncedSeed(run.Seed);
            EquipCrew();
            // Native jobs are initialized on a delay; the station stocks its lockers after three seconds.
            for (int i = 0; i < 240; i++) { world.AdvanceFrame(); }
            Check(people.All(p => !p.Key.Removed && !p.Key.IsDead && p.Key.IsBot && p.Key.AIController is HumanAIController &&
                p.Key.CurrentHull?.Submarine == (p.Value.Station ? world.outpost : boat)),
                "Invalid roster before incident.");
            foreach (var item in Item.ItemList.Where(i => i.HasTag(Tags.FireExtinguisher) && i.Submarine == boat))
            {
                extinguishers.Add(item, item.Condition);
            }
            world.CaptureRodEvents(events =>
            {
                StartIncident();
                int read = 0;
                Sample();
                for (frame = 1; frame <= run.Duration * 60; frame++)
                {
                    world.AdvanceFrame();
                    while (read < events.Count) { Observe(events[read++]); }
                    foreach (var (rod, source) in sources)
                    {
                        if (!rod.Removed && rod.GetRootInventoryOwner() is Character carrier) { Mark(source + " carried", carrier, rod); }
                    }
                    if (breach.HasValue && !run.Seconds.ContainsKey("extinguisher used")) { TrackExtinguishers(); }
                    if (frame % 15 == 0) { Sample(); }
                }
            });
            Evaluate();
        }

        private void EquipCrew()
        {
            var reactor = Room("reactorroom");
            var medical = Room("medbay");
            Add("captain", command, -360);
            var guard = Add("securityofficer", command, -180);
            var smg = Spawn("smg".ToIdentifier(), command, -180);
            var magazine = Spawn("smgmagazine".ToIdentifier(), command, -180);
            Check(smg.OwnInventory.TryPutItem(magazine, guard) &&
                guard.Inventory.TryPutItem(smg, guard, CharacterInventory.AnySlot), "Cannot issue the guard's loaded SMG.");
            Add("mechanic", upper, -70);
            Add("engineer", reactor, -120);
            Add("assistant", hub, -175);
            Add("medicaldoctor", medical, 0);
            // This headless campaign generates the station but no human population.
            Add("engineer", world.room, -100);
            Add("assistant", world.room, 130);

            var shelf = Item.ItemList.First(i => i.CurrentHull == Room("armory") &&
                i.Prefab.Identifier == "coilgunammoshelf".ToIdentifier());
            var crate = Spawn(CrateId, shelf.CurrentHull, 0);
            Check(shelf.OwnInventory.TryPutItem(crate, null), "The armory shelf rejected the crate.");
            Spawn(CrateId, world.room, 120);
            Spawn(TongsId, world.room, -90);
            Spawn(TongsId, reactor, -85);
            var suit = Spawn(SuitId, reactor, -115);
            if (!suit.OwnInventory.AllItems.Any(i => i.HasTag(Tags.OxygenSource)))
            {
                Check(suit.OwnInventory.TryPutItem(Spawn("oxygentank".ToIdentifier(), reactor, -110), null), "Empty ER suit.");
            }
            var device = Spawn(SprayerId, medical, 35);
            Check(device.OwnInventory.TryPutItem(Spawn(DeconsolId, medical, 35), null), "Could not load the sprayer.");
        }

        private Character Add(string job, Hull hull, float offset)
        {
            bool station = hull.Submarine == world.outpost;
            var prefab = JobPrefab.Get(job.ToIdentifier());
            var info = new CharacterInfo("human".ToIdentifier(), name: (station ? "Station " : "Crew ") + job,
                jobOrJobPrefab: prefab) { TeamID = station ? CharacterTeamType.FriendlyNPC : CharacterTeamType.Team1 };
            var point = RoomCenter(hull) + Vector2.UnitX * offset;
            var npc = Character.Create(info, point, "crew-" + job);
            npc.TeleportTo(point);
            npc.Enabled = true;
            var spawn = WayPoint.WayPointList.FirstOrDefault(p => p.Submarine == hull.Submarine && p.AssignedJob == prefab)
                ?? Deck(hull)[0];
            CrewManager.InitializeCharacter(npc, spawn, spawn);
            if (!station) { GameMain.GameSession!.CrewManager!.AddCharacter(npc); }
            var actor = new DrillActor { Id = npc.ID, Role = job, Station = station };
            people.Add(npc, actor);
            npc.OnAttacked += (attacker, hit) =>
            {
                if (hit.Damage <= 0 || !enemies.Contains(attacker)) { return; }
                run.HostileHits++;
                Mark("hostile hit", attacker, npc);
            };
            return npc;
        }

        private static Item Spawn(Identifier prefab, Hull hull, float offset)
        {
            Item? spawned = null;
            Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs[prefab], RoomCenter(hull) + Vector2.UnitX * offset,
                onSpawned: item => spawned = item);
            Entity.Spawner.Update(createNetworkEvents: false);
            return spawned ?? throw new InvalidOperationException("Failed to spawn " + prefab);
        }

        private void StartIncident()
        {
            run.Actors.AddRange(people.Values);
            if (Boarding)
            {
                Intruder(command, 40);
                if (Chaos) { Intruder(Room("medbay"), 110); }
            }
            if (DockAccident)
            {
                var fire = new FireSource(RoomCenter(hub) + 65 * Vector2.UnitX, hub)
                    { Size = new Vector2(Chaos ? 150 : 70, 35) };
                Check(!fire.Removed && hub.FireSources.Contains(fire), "The fire never ignited.");
                OpenBreach();
                sources.Add(Spawn(SpentRodId, world.room, 25), "station");
            }
            if (run.Scenario != "control")
            {
                var shipRod = Spawn(SpentRodId, Boarding ? command : Room("reactorroom"), Boarding ? -90 : 0);
                sources.Add(shipRod, "ship");
            }
            if (Chaos)
            {
                var uranium = Spawn(world.RodId, Room("reactorroom"), -10);
                EnhancedReactorAI.ManualRod.Activate(uranium, _ => { });
                sources.Add(uranium, "uranium");
            }
            Check(sources.Keys.All(i => i.HasTag(Active) && i.ParentInventory == null), "Missing active ER rod.");
        }

        private void Intruder(Hull hull, int offset)
        {
            var position = RoomCenter(hull) + Vector2.UnitX * offset;
            var enemy = Character.Create("husk".ToIdentifier(), position, "boarding", createNetworkEvent: false);
            enemy.TeleportTo(position);
            enemy.KeepEnabledRegardlessOfDistanceFromPlayers = true; // no connected clients in the fixture
            enemy.Enabled = true;
            Check(enemy.AIController is EnemyAIController, "No autonomous intruder.");
            enemies.Add(enemy);
            run.Intruders++;
            enemy.OnAttacked += (attacker, hit) =>
            {
                if (hit.Damage <= 0 || attacker == null || !people.ContainsKey(attacker)) { return; }
                run.CrewHits++;
                Mark("crew hit", attacker, enemy);
            };
        }

        private void OpenBreach()
        {
            var above = Deck(upper)[1];
            var below = Deck(command).MinBy(p => Math.Abs(p.WorldPosition.X - above.WorldPosition.X))!;
            var wall = Structure.WallList.Where(w => w.Submarine == boat && w.IsHorizontal &&
                    w.WorldRect.Left < above.WorldPosition.X && w.WorldRect.Right > above.WorldPosition.X &&
                    w.WorldPosition.Y > below.WorldPosition.Y && w.WorldPosition.Y < above.WorldPosition.Y)
                .MinBy(w => Math.Abs(w.WorldPosition.Y - (above.WorldPosition.Y + below.WorldPosition.Y) * 0.5f))!;
            int section = wall.FindSectionIndex(above.WorldPosition, world: true, clamp: true);
            upper.WaterVolume = upper.Volume * (Chaos ? 0.8f : 0.32f);
            wall.SetDamage(section, wall.MaxHealth * (Chaos ? 1 : 0.8f), null, createNetworkEvent: false,
                createExplosionEffect: false, createWallDamageProjectiles: false);
            Check(wall.Sections[section].gap is { Open: > 0 }, "The bulkhead did not open.");
            breach = (wall, section, wall.SectionDamage(section));
        }

        private void Mark(string action, Character? actor = null, Entity? target = null, bool repeat = false)
        {
            if (run.Seconds.TryAdd(action, Time) || repeat) { run.Events.Add(new(Time, action, actor?.ID, target?.ID)); }
        }

        private void Observe(object entry)
        {
            string kind = entry.GetType().Name;
            if (kind == "ThreatKnowledgeChanged" && Property(entry, "Observation") is { } observation &&
                observation.GetType().Name == "ThreatDetected" && Property(entry, "Npc") is Character listener &&
                Property(Property(Property(observation, "Threat"), "Key"), "Entity") is Item found &&
                sources.TryGetValue(found, out string? location) && people.TryGetValue(listener, out var observer) &&
                observer.Station == (location == "station"))
            {
                Mark(location + " known", listener, found);
            }
            if (kind is not ("RodCleanupStarted" or "RodCleanupFinished") ||
                Property(entry, "Rod") is not Item rod || !sources.TryGetValue(rod, out var source) ||
                Property(entry, "Responder") is not Character responder) { return; }
            if (kind == "RodCleanupStarted")
            {
                run.CleanupAttempts++;
                Mark(source + " started", responder, rod, repeat: true);
            }
            else { Mark(source + " contained", responder, rod); }
        }

        // Pair the production completion event with a physical check. Simply
        // carrying a rod, moving it to the floor or losing sight of it isn't success.
        private static bool Secured(Item item) => item.Removed || item.Container is { } container &&
            (container.HasTag(Shielding) || container.GetComponent<Reactor>() != null) ||
            item.Submarine == null && item.ParentInventory == null && item.CurrentHull == null;

        private void TrackExtinguishers()
        {
            foreach (var (item, charge) in extinguishers)
            {
                if (item.Removed || item.Condition == charge) { continue; }
                if (item.Condition < charge && item.GetRootInventoryOwner() is Character user &&
                    people.ContainsKey(user) && user.HasEquippedItem(item))
                {
                    Mark("extinguisher used", user, item);
                }
                extinguishers[item] = item.Condition;
            }
        }

        private void Sample()
        {
            run.ConsciousIntruders = enemies.Count(e => !e.Removed && !e.IsDead && !e.IsUnconscious);
            if (Boarding && (run.ConsciousIntruders == 0) != run.IntrudersDownSince.HasValue)
            {
                run.IntrudersDownSince = run.ConsciousIntruders == 0 ? Time : null;
                Mark(run.IntrudersDownSince.HasValue ? "intruders down" : "intruder recovered", repeat: true);
            }
            if (breach is { } gap)
            {
                run.PeakFloodingBelow = Math.Max(run.PeakFloodingBelow, command.WaterPercentage);
                run.EndOpening = gap.Wall.Sections[gap.Section].gap?.Open ?? 0;
                if (gap.Wall.SectionDamage(gap.Section) < gap.Damage) { Mark("repair progress"); }
                if (!gap.Wall.SectionIsLeaking(gap.Section)) { Mark("leak sealed"); }
                run.EndFireWidth = Hull.HullList.Where(h => h.Submarine == boat)
                    .Sum(h => h.FireSources.Sum(f => f.Size.X));
                if ((run.EndFireWidth == 0) != run.FireClearSince.HasValue)
                {
                    run.FireClearSince = run.EndFireWidth == 0 ? Time : null;
                    Mark(run.FireClearSince.HasValue ? "fire out" : "fire returned", repeat: true);
                }
            }
            run.OpenRods = sources.Count(p => !run.Seconds.ContainsKey(p.Value + " contained") || !Secured(p.Key));
            bool overlap = false;
            float sickness = 0;
            foreach (var (worker, actor) in people)
            {
                if (worker.IsDead && actor.CauseOfDeath == null)
                {
                    actor.CauseOfDeath = worker.CauseOfDeath?.Affliction?.Identifier.Value ?? worker.CauseOfDeathType.ToString();
                    Mark("death: " + actor.CauseOfDeath, worker, repeat: true);
                }
                actor.EndState = worker.IsDead ? "dead" : worker.Removed ? "removed" :
                    worker.IsIncapacitated ? "incapacitated" : "active";
                var root = actor.EndState == "active" ? ((HumanAIController)worker.AIController).ObjectiveManager.CurrentObjective : null;
                string task = root?.Identifier.Value ?? actor.EndState;
                if (actor.Duties.Count == 0 || actor.Duties[^1].Task != task)
                {
                    actor.Duties.Add(new(Time, task, worker.CurrentHull?.ID, root?.Priority ?? 0));
                }
                if (worker.Removed) { continue; }
                float dose = worker.CharacterHealth.GetAfflictionStrengthByIdentifier(RadiationSickness);
                actor.PeakSickness = Math.Max(actor.PeakSickness, dose);
                actor.PeakContamination = Math.Max(actor.PeakContamination, ContaminationOf(worker));
                actor.FinalVitality = 100 * worker.Vitality / Math.Max(1, worker.MaxVitality);
                actor.MinVitality = Math.Min(actor.MinVitality, actor.FinalVitality);
                if (actor.Station) { continue; }
                sickness = Math.Max(sickness, dose);
                if (task == "enhancedreactorai.RadiationAvoidance") { Mark("avoidance", worker); }
                if ((root as AIObjectiveCombat ?? root?.CurrentSubObjective as AIObjectiveCombat) is { } fight &&
                    enemies.Contains(fight.Enemy) && !fight.Enemy.IsDead && !fight.Enemy.IsUnconscious)
                {
                    Mark("combat", worker, fight.Enemy);
                    overlap |= sources.Any(p => p.Value == "ship" && !Secured(p.Key) && world.Knows(worker, p.Key));
                }
            }
            if (overlap && frame > 0) { run.CombatWithKnownRodSeconds += 0.25; }
            if (frame % 60 == 0)
            {
                run.Samples.Add(new(Time, run.Available, run.OpenRods, run.ConsciousIntruders,
                    run.EndFireWidth, run.EndOpening, upper.WaterPercentage, command.WaterPercentage, hub.OxygenPercentage, sickness));
            }
        }

        private void Evaluate()
        {
            if (!boat.IsConnectedTo(world.outpost)) { run.Failures.Add("Lost docking connection"); }
            foreach (var (item, source) in sources)
            {
                if (!run.Seconds.ContainsKey(source + " known")) { run.Failures.Add(source + " rod never spotted"); }
                if (run.Seconds.ContainsKey(source + " contained") && !Secured(item))
                {
                    run.Failures.Add(source + " containment did not hold");
                }
                if (!run.Seconds.ContainsKey(source + " contained")) { run.Unresolved.Add(source + " rod"); }
            }
            // The docked incident is the recovery smoke test. The combat and
            // overload cases measure survival, without demanding a scripted victory.
            if (run.Scenario == "docked")
            {
                if (run.OpenRods > 0) { run.Failures.Add("Containment incomplete on ship or station"); }
                if (!run.Seconds.ContainsKey("extinguisher used") || run.EndFireWidth > 0) { run.Failures.Add("No sustained firefighting result"); }
                if (!run.Seconds.ContainsKey("repair progress") || !run.Seconds.ContainsKey("leak sealed") || run.EndOpening > 0) { run.Failures.Add("Repair unfinished"); }
            }
            if (run.Scenario == "control" && run.PeakSickness > 0) { run.Failures.Add("Irradiated combat control"); }
            if (sources.Count > 0 && !run.Seconds.ContainsKey("ship started") && !run.Seconds.ContainsKey("avoidance"))
            {
                run.Failures.Add("Crew never responded to radiation");
            }
            if (Boarding)
            {
                if (run.CrewHits == 0 || !run.Seconds.ContainsKey("combat")) { run.Failures.Add("No real combat"); }
                if (sources.Count > 0 && run.CombatWithKnownRodSeconds == 0) { run.Failures.Add("No informed combatant"); }
                if (run.ConsciousIntruders > 0) { run.Unresolved.Add("Intruders"); }
            }
            if (breach is { } gap)
            {
                if (gap.Wall.SectionIsLeaking(gap.Section)) { run.Unresolved.Add("Leak"); }
                if (run.EndFireWidth > 0) { run.Unresolved.Add("Fire"); }
            }
            if (run.Actors.Any(a => a.EndState != "active")) { run.Unresolved.Add("Casualties"); }
        }
    }
}
