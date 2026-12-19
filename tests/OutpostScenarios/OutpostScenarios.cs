using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private const float Step = 1f / 60;
    private static readonly InvSlotType[] Hands = { InvSlotType.LeftHand, InvSlotType.RightHand };
    private readonly bool LegacyRods;
    // Both ER versions register both IDs. Only the working rod has the material-specific tag.
    private readonly Identifier RodId = RodPrefab("fuelrod").Identifier;
    private static readonly Identifier SpentRodId = "emptyfuelrod".ToIdentifier();
    private static readonly Identifier Active = "activefuelrod".ToIdentifier();
    private static readonly Identifier Shielding = "containradiation".ToIdentifier();
    private static readonly Identifier CrateId = "fuelrodcrate".ToIdentifier();
    private static readonly Identifier TongsId = "fuelrodtongs".ToIdentifier();
    private static readonly Identifier SuitId = "hazmatsuit1".ToIdentifier();
    private static readonly Identifier RadiationSickness = "radiationsickness".ToIdentifier();
    private readonly Submarine outpost;
    private readonly Reputation reputation;
    private readonly Hull room;
    private readonly PluginOnPostUpdateDelegate[] postUpdate;
    private readonly List<Character> characters = new();
    private readonly List<Item> items = new();

    internal OutpostScenarios(Submarine outpost, Reputation reputation, string erVersion)
    {
        LegacyRods = erVersion == "1.0.36";
        this.outpost = outpost;
        this.reputation = reputation;
        var pluginData = typeof(GameMain).Assembly.GetType("Barotrauma.PluginData", throwOnError: true)!;
        var hookReader = pluginData.GetMethod("GetHooks", BindingFlags.Static | BindingFlags.NonPublic)!;
        postUpdate = ((IEnumerable<Delegate>)hookReader
            .MakeGenericMethod(typeof(PluginOnPostUpdateDelegate)).Invoke(null, null)!)
            .Cast<PluginOnPostUpdateDelegate>().ToArray();
        Check(postUpdate.Any(hook => hook.Method.DeclaringType?.Assembly.GetName().Name ==
            "EnhancedReactorAI.Server"), "The production plugin did not register its update hook.");

        room = Hull.HullList.Where(hull => hull.Submarine == outpost && hull.OxygenPercentage > 50 &&
                hull.WaterPercentage < 5 && hull.WorldRect.Width >= 470)
            .Where(hull => hull.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
                .Any(other => other.Submarine == outpost &&
                    Vector2.Distance(other.WorldPosition, hull.WorldPosition) > 650))
            .OrderBy(hull => hull.ID)
            .First();
    }

    internal int Run()
    {
        var cases = new (string Name, Action Run)[]
        {
            ("emergency supplies in generated outpost", GeneratedOutpostSupplies),
            ("shielded rod", ShieldedRod),
            ("unattended rod with equipment", () => UnattendedRod(withSuit: true, withTongs: true)),
            ("unattended rod without a suit", () => UnattendedRod(withSuit: false, withTongs: true)),
            ("unattended rod without suit or tongs", () => UnattendedRod(withSuit: false, withTongs: false)),
            ("spent rod falls back to hands when reserved tongs become full", () => CleanupGripFails(dropped: false)),
            ("spent rod falls back to hands after leaving the grip", () => CleanupGripFails(dropped: true)),
            ("full crate and deconstructor fallback", FullCrate),
            ("witnessed carrier and dropped rod", WitnessedCarrier),
            ("radiation death, unrelated death and reputation cap", RadiationDeaths),
            ("radiation death from unattended rod", UnattributedRadiationDeath),
            ("damaged reactor overlaps witnessed carrier", OverlappingReactorLeak),
            ("later reactor leak preserves a confirmed rod dose", LaterReactorLeak),
            ("crew avoid exposed rods aboard a submarine", CrewAvoidsRods),
            ("crew prioritize firefighting over rod avoidance", () => CrewPrioritizesFire(cleanup: false)),
            ("engineer prioritizes deck cleanup and uses available gear", CrewCleansUpRod),
            ("radiation regression: Dugong armory crate", () => ArmoryCrate(false)),
            ("radiation regression: fetch a loaded armory crate from another room", () => ArmoryCrate(true)),
            ("radiation regression: prefer fourth worker with armory access", ArmoryOutsideShortlist),
            ("radiation regression: temporary storage until a crate appears", TemporaryStorage),
            ("crew closes a floor crate after loading a depleted rod", () => CrewUsesCrate(onShelf: false)),
            ("crew retrieves and closes a stowed fuel rod crate", () => CrewUsesCrate(onShelf: true)),
            ("crew releases its assignment when the crate stays open", () => CrewUsesCrate(onShelf: false, closeTimesOut: true)),
            ("crew retries with another crate after losing its reserved destination", CrewRetriesCrate),
            ("engineer prioritizes firefighting over rod cleanup", () => CrewPrioritizesFire(cleanup: true)),
            ("the reactor room is excluded from idle destinations without disallowing orders", ReactorRoomIdle),
            ("scripted occupants are exempt from the reactor-room idle restriction", ReactorRoomAssignedOccupant),
            ("fire report without rod knowledge stays vanilla", () => FirefighterSelection("engineer")),
            ("crew in a hazmat suit get the preferred firefighting task", () => FirefighterSelection("assistant")),
            ("firefighting remains vanilla without a specialist", () => FirefighterSelection(null)),
            ("shielded rod keeps ordinary firefighting", () => FirefighterSelection("assistant", shielded: true)),
            ("active firefighter keeps working after losing the suit",
                () => FirefighterSelection("assistant", handoff: true)),
            ("engineer equips protection before firefighting and cleans up after the fire",
                () => EngineerPreparesForFire(onOutpost: false)),
            ("crew avoidance follows the engineer carrying the rod", () => CrewAvoidanceFollowsEngineer(onOutpost: false)),
            ("outpost engineer suits up for the fire before cleanup", () => EngineerPreparesForFire(onOutpost: true)),
            ("outpost avoidance follows the engineer carrying the rod", () => CrewAvoidanceFollowsEngineer(onOutpost: true)),
            ("outpost firefighter keeps working after losing the suit",
                () => FirefighterSelection("assistant", handoff: true, onOutpost: true)),
            ("merchant leaves the hazard and resumes the original trade post order", MerchantAvoidsRod),
            ("another resident cleans up without an outpost technician", () => FallbackCleanup(onOutpost: true)),
            ("another crew member cleans up without a submarine technician", () => FallbackCleanup(onOutpost: false)),
            ("outpost engineer disposes of a rod through an airlock without a suit", () => OceanCleanup(offerPressureSuit: false)),
            ("outpost engineer keeps the more protective suit for indoor ocean disposal", () => OceanCleanup(offerPressureSuit: true)),
            ("Geiger counter sound depends on the actual ER inventory and switch state", GeigerCounterSignal),
            ("outpost reports emitting items and ignores an unlocated Geiger pulse", OutpostRadiationItems),
            ("outpost Geiger alarms, independent all-clear and repeated alarm", OutpostRadiationAlerts),
            ("submarine Geiger alarms use local speech and radio", SubmarineRadiationAlerts),
            ("submarine radiation memory follows observations and yields to work and fire", SubmarineRadiationMovement),
            ("task planning background travel yields to radiation", () => BackgroundRetreat(false)),
            ("task planning stronger travel delays rod retreat", () => BackgroundRetreat(true)),
            ("task planning autonomous repair yields to rod", () => RoutineWorkRetreat(true)),
            ("task planning autonomous item cleanup yields to rod", () => RoutineWorkRetreat(false)),
            ("exposed rod observations reach multiple event reactions without assigning blame", RodObservationEvents),
            ("refuge planning ranks local waypoints without route queries", RefugePlanning),
            ("outpost rod retreat avoids a known Geiger hazard", () => MixedThreatRefuge(onOutpost: true)),
            ("submarine rod retreat avoids a known Geiger hazard", () => MixedThreatRefuge(onOutpost: false)),
            ("abandoned submarine retreat switches to another refuge", StalledRodRetreat),
            ("a reported contaminated NPC waits and yields to assigned work", ContaminatedNpcWaits),
            ("an unmatched Geiger pulse does not mask a real source", UnmatchedGeigerPulseIsIgnored),
            ("a repeated Geiger approach does not make the emitter flee itself", RepeatedGeigerApproach),
            ("borrowed protection is returned after a safe interval", ReturnsBorrowedSuit),
            ("radiation refuge rejects flooding, fire and visible hostiles", RefugeRejectsNewHazards),
            ("idle paths avoid known radiation between safe endpoints", IdlePathAvoidsKnownRadiation),
            ("rod reports distinguish floor and carried sightings aboard the submarine", () => RodReports(onOutpost: false)),
            ("outpost floor reports keep the player carrier warning separate", () => RodReports(onOutpost: true)),
            ("outpost cleanup replaces an unconscious responder and reports only the successful transfer", () => CleanupHandoff(onOutpost: true)),
            ("submarine cleanup replaces an immobile responder without a false finish report", () => CleanupHandoff(onOutpost: false)),
            ("outpost firefighting replaces a dead specialist", () => FirefighterHandoff(onOutpost: true)),
            ("submarine firefighting replaces an arrested specialist", () => FirefighterHandoff(onOutpost: false)),
            ("a closer crate wins over a safe empty reactor", () => ReactorCleanup("closer crate")),
            ("reactor cleanup selects the closer safe empty reactor", () => ReactorCleanup("empty")),
            ("reactor cleanup retains spent fuel already in the reactor", () => ReactorCleanup("spent inside")),
            ("reactor cleanup falls back if the reactor contains fuel", () => ReactorCleanup("fuel inside")),
            ("reactor cleanup switches destinations when the reactor fills during the job", () => ReactorCleanup("fills during cleanup")),
            ("reactor cleanup replans while the worker carries the rod", () => ReactorCleanup("fills during transport")),
            ("reactor cleanup falls back for a spent floor rod", () => ReactorCleanup("spent outside")),
            ("reactor cleanup falls back if loading the reactor would cause a leak", () => ReactorCleanup("damaged")),
            ("outpost counters stock available slots without duplicating supplies", GeigerStock),
            ("crew reserve a partially charged counter and yield to work", GeigerPickup),
            ("crew leave Geiger counters alone when only hand slots are free", GeigerPickupNeedsInventorySlot),
            ("NPC Geiger schedule reacts to new cues and releases the switch", GeigerSchedule),
            ("NPC Geiger presentation leaves equipment and work orders alone", GeigerPresentation),
            ("decontamination shower fetches a separate tank and resumes after restocking", ShowerDecontamination),
            ("decontamination sprayer drops foreign and depleted tanks before resuming", SprayDecontamination),
            ("decontamination uses personal knowledge and worn protection", TreatmentEnvironment),
            ("decontamination player holding a rod", () => PlayerSpray(PlayerCase.Rod)),
            ("decontamination player picks up tongs mid-dose", () => PlayerSpray(PlayerCase.Tongs)),
            ("decontamination player teammate", () => PlayerSpray(PlayerCase.Awake)),
            ("decontamination player unconscious teammate", () => PlayerSpray(PlayerCase.Unconscious)),
            ("decontamination player from a different friendly team", () => PlayerSpray(PlayerCase.Visitor)),
            ("decontamination player behind another crew member", () => PlayerSpray(PlayerCase.Blocked)),
            ("decontamination player behind persistent obstruction", () => PlayerSpray(PlayerCase.Inaccessible)),
            ("decontamination player dies during treatment", () => PlayerSpray(PlayerCase.Dies)),
            ("decontamination player body beside ladder from left", () => PlayerSpray(PlayerCase.Left)),
            ("decontamination player body beside ladder from right", () => PlayerSpray(PlayerCase.Right)),
            ("decontamination stops radiation from a treated corpse", CorpseDecontamination),
            ("decontamination lets two infected NPCs treat each other", MutualDecontamination),
            ("ladder treatment moves the sprayer to a landing", () => LadderTreatment(LadderCase.Worker)),
            ("ladder treatment reaches a patient on the ladder", () => LadderTreatment(LadderCase.Patient)),
            ("ladder treatment finishes the climb before spraying", () => LadderTreatment(LadderCase.Ascent)),
            ("ladder treatment follows a moving patient", () => LadderTreatment(LadderCase.Moving)),
            ("ladder treatment defers when there is no landing", () => LadderTreatment(LadderCase.NoLanding)),
            ("equipment recovery replaces an unconscious worker carrying Deconsol", () => RecoverTreatment(Recovery.Handoff)),
            ("equipment recovery excludes a loaded sprayer from a corpse", () => RecoverTreatment(Recovery.Loaded)),
            ("equipment recovery excludes the tank from a player's bag", () => RecoverTreatment(Recovery.Bag)),
            ("equipment recovery leaves a waking NPC in control", () => RecoverTreatment(Recovery.Wake)),
            ("equipment recovery leaves a waking player in control", () => RecoverTreatment(Recovery.Player)),
            ("equipment recovery cancels the drop when interrupted", () => RecoverTreatment(Recovery.Cancel)),
            ("equipment recovery prefers ordinary supplies", () => RecoverTreatment(Recovery.Stores)),
            ("equipment recovery skips an unsafe ordinary supply", () => RecoverTreatment(Recovery.Unsafe)),
            ("equipment recovery excludes an enemy corpse", () => RecoverTreatment(Recovery.Enemy)),
            ("equipment recovery does not request an idle sprayer", () => RecoverTreatment(Recovery.Donate)),
            ("equipment recovery leaves an idle sprayer when stores suffice", () => RecoverTreatment(Recovery.Spare)),
            ("equipment recovery retains the sprayer between patients", ConsecutiveTreatments),
            ("equipment recovery protects a suit owner aware of a distant threat", RemoteSuitThreat),
            ("equipment recovery never requests worn protection", NearbySuitTransfer),
            ("equipment recovery respects orders and worn suit safety", SharingRules),
            ("equipment recovery checks protection and inventory access", RecoveryAccess),
            ("equipment recovery shares one submarine counter", RecoverCounter),
            ("equipment recovery waits until a carried crate is dropped", RecoverCrate),
            ("equipment recovery excludes tongs from a dead responder", RecoverTongs),
            ("decontamination shower uses actual protection on the tank trip", () => CharacterRadiationRoute(shower: true)),
            ("decontamination spray uses actual protection on the tank trip", () => CharacterRadiationRoute(shower: false)),
            ("decontamination selects the lower-risk assistant and yields to orders and fire", DecontaminationHandoff),
            ("radiation planning applies task tools separately from environmental exposure", RadiationPlannerModel),
            ("an informed protected passenger can spray a contaminated NPC", () => ProtectedPassengerTreatment(withRod: false)),
            ("decontamination can proceed near a known rod with sufficient protection", () => ProtectedPassengerTreatment(withRod: true)),
            ("decontamination stocks the device and tank independently", DecontaminationStock),
            ("NPC Geiger scans discover sources and confirm quiet on their own", AutonomousGeiger),
            ("an informed escorted passenger cleans up a floor rod", PassengerRodResponse),
            ("an escorted passenger reroutes shower treatment when a tank route becomes unsafe", PassengerShowerRoute),
            ("an informed escorted passenger sprays another passenger", PassengerSprayTreatment),
            ("outpost shares a floor rod sighting only after a witness sees it", () => FloorRodWitness(onOutpost: true)),
            ("submarine shares a floor rod sighting locally or over compatible radios", () => FloorRodWitness(onOutpost: false)),
            ("a hidden rod can be heard on a Geiger counter and then seen as the same source", HiddenRodWitness),
            ("Geiger readings across a bulkhead leave no phantom hazard after shielding", BulkheadGeigerReading),
            ("response refactor: a cabinet reveals rods only while inspected", InspectRodCabinet),
            ("response refactor: a quiet report still updates a distant listener", QuietReportSharesKnowledge),
            ("response refactor: a player order waits for a carried outpost rod", () => PlayerOrderDuringCarry(onOutpost: true)),
            ("response refactor: a player order waits for a rod carried in submarine tongs", () => PlayerOrderDuringCarry(onOutpost: false)),
            ("response refactor: a stopped deconstructor keeps the rod alert until it processes the rod", DeconstructorConfirmation),
            ("response refactor: a player order remains pending during preferred firefighting", PlayerOrderDuringFirefighting),
            ("response refactor: a player order does not erase the arrest or incident", PlayerOrderDuringArrest),
            ("response refactor: a scene reset releases the rod and lets a new job start", ResetRodResponse),
            ("player presence: only conscious players block submarine pickup", PlayerConsciousnessDuringCleanup),
            ("player presence: entering before pickup cancels cleanup but carrying continues", PlayerEntersDuringCleanup),
            ("Geiger startup ignores noise and waits for a fresh pulse", GeigerStartup),
            ("legacy anonymous Geiger alerts expire or clear on silence", LegacyGeigerExpiry),
            ("spray transition through open doorway", () => DoorSpray(false)),
            ("spray transition worker steps back through door", () => DoorSpray(false, stepBack: true)),
            ("spray transition door closes and reopens", () => DoorSpray(true)),
            ("spray transition unconscious during treatment", () => PlayerSpray(PlayerCase.Collapse)),
            ("spray transition wakes up during treatment", () => PlayerSpray(PlayerCase.Wakes)),
            ("spray transition death mid-dose", () => PlayerSpray(PlayerCase.MidDeath)),
            ("spray transition distant known corpse", () => KnownCorpse(true)),
            ("spray transition missing emitter", () => KnownCorpse(false)),
            ("pickup regression: counter from the Dugong reactor cabinet", () => PickupStudy("reactorcab", "card", "counter", regression: "collect")),
            ("pickup regression: retarget a moved counter", () => PickupStudy("reactorcab", "card", "counter", regression: "move")),
            ("pickup regression: release an unavailable counter", () => PickupStudy("reactorcab", "card", "counter", regression: "deny")),
            ("hybrid: known path requires protection before crossing", () => CorridorProtection(true)),
            ("hybrid: only the unsafe target is blocked and restored", () => CorridorProtection(false)),
            ("hybrid: path penalty is personal and inherited", PersonalPenalty),
            ("hybrid: a dangerous trip for protection does not recurse", () => CorridorProtection(true, unsafeApproach: true)),
            ("hybrid: native repair loop retains its other target", RepairTargets),
            ("hybrid: worsening sickness interrupts a carrier", SickCarrier),
            ("hybrid: worn diving gear is not discarded", DivingConflict),
            ("hybrid: a direct order keeps its identity across a hazard", BlockedOrder),
            ("hybrid: unprotected firefighter uses an extinguisher", UnprotectedFirefighter),
            ("hybrid: selection and equipment are not side effects of priority reads", AssignmentModel),
            ("pickup regression: lost optional suit does not cancel cleanup", () => PickupStudy("reactorcab", "onpath", "suit", regression: "lose suit")),
            ("native travel: distant equipment does not cause a detour", () => PickupStudy("floor", "carry", "both", regression: "remote")),
            ("native travel: remote crate and delivery", () => PickupStudy("floor", "carry", "both", regression: "remote-crate")),
            ("native travel: refill and shower", () => PickupStudy("floor", "local", "shower", regression: "timed")),
            ("native travel: spray equipment and return", () => PickupStudy("floor", "local", "spray", regression: "timed"))
        };
        cases = cases.Concat(new (string Name, Action Run)[]
        {
            ("task planning fire report alone does not disclose radiation", UnknownFireRadiation),
            ("task planning two rods and a shared crate", RodSequence),
            ("task planning carrier stops for a fire and resumes cleanup", () => InterruptCarrierWithFire(repair: false)),
            ("task planning resumes repair after cleanup and fire", () => InterruptCarrierWithFire(repair: true)),
            ("task planning two firefighters and independent handoff", FireTeam),
            ("personal exposure: strict sickness thresholds and rolling window", SicknessThresholds),
            ("personal exposure: sickness at twenty seconds", () => SicknessWindow(false)),
            ("personal exposure: sickness after twenty seconds", () => SicknessWindow(true)),
            ("personal exposure: medium contact threshold", () => ExposureBoundary("Medium")),
            ("personal exposure: weak contact cannot explain contamination", () => ExposureBoundary("Low")),
            ("personal exposure: interrupted contact", () => ExposureBreak(false)),
            ("personal exposure: distinct contacts", () => ExposureBreak(true)),
            ("personal exposure: private trace dose", TraceExposure),
            ("personal exposure: report after leaving range", DelayedExposureReport),
            ("personal exposure: per-speaker rolling quota", SpeechWindow),
            ("personal exposure: symptoms identify simultaneous sources and trigger treatment", SymptomSources),
            ("personal exposure: contamination before and after learning a source", KnownExposure),
            ("player exposure: visible sickness samples across a gap", () => PlayerSymptoms(false)),
            ("player exposure: expired sickness samples", () => PlayerSymptoms(true)),
            ("player exposure: interrupted contact and hidden dose", PlayerContactBreak),
            ("player exposure: three seconds with an unconscious player", PlayerContactBoundary),
            ("player exposure: delayed discovery uses last sighting", PlayerLastSighting),
            ("player exposure: crew treatment after observed contact", () => PlayerContactTreatment(true)),
            ("player exposure: visitor is reported without treatment", () => PlayerContactTreatment(false)),
            ("personal exposure: severity, routine work and order precedence", SymptomRetreat),
            ("ladder refuge: patient gets off and receives spray", () => LadderRefuge(ExitCase.Spray)),
            ("ladder refuge: no waypoint requires descent", () => LadderRefuge(ExitCase.Descent)),
            ("ladder refuge: adjacent landing", () => LadderRefuge(ExitCase.Adjacent)),
            ("ladder refuge: avoid a hazardous adjacent landing", () => LadderRefuge(ExitCase.Unsafe)),
            ("ladder refuge: radiation withdrawal", () => ReachLadderRefuge("Withdrawal")),
            ("ladder refuge: blocked idle route", () => ReachLadderRefuge("IdleDetour")),
            ("ladder refuge: an order interrupts the exit", () => LadderRefuge(ExitCase.Order)),
            ("ladder refuge: a grounded patient stays put", () => LadderRefuge(ExitCase.Grounded)),
            ("ER compatibility: rod profiles and exposure ranges", RodProfiles),
            ("ER compatibility: volatile rod accelerates the outpost penalty", VolatileCarrier),
            ("ER compatibility: reactor leak bands", ReactorLeakBands),
            ("ER compatibility: cleanup at 60 percent reactor condition", () => ReactorCleanup("partly damaged")),
            ("radiation regression: rescue waits for a safer corridor", BlockedRescueStaysBlocked),
            ("radiation regression: unchanged repair remains blocked", BlockedRepairStaysBlocked),
            ("radiation regression: changing sources retain one withdrawal", ContinuousWithdrawal),
            ("node field: material strengths and additive reports", NodeSources),
            ("node field: shared samples respect personal locations", SharedNodeCache),
            ("node field: average edge cost and no intermediate ray", NodePenalty),
            ("node field: tongs affect only the carried source", CarriedNodeExposure),
            ("node field: local retreat and safe far end", LocalNodeRefuge),
            ("node field: nearest improvement, retry and hold", NodeImprovement),
            ("node field: opening a door, closing it and radial exposure", NodeDoor),
            ("node field: intact, leaking and disabled structure", NodeWall),
            ("incident: debug carrier gives a real ER dose", ManualCarryExposure),
            ("incident: holding position leaves optional gear alone", HoldWithoutPickup),
            ("incident: preserve loaded tongs and active rods", IncidentHands),
            ("incident: full inventory and sprayer", IncidentSprayer),
            ("incident: firefighter stows two tools before use", IncidentExtinguisher),
            ("incident: failed firefighter retry and new gear", FireRetry),
            ("incident: remote ER suit for an airless fire", () => FireAir(true)),
            ("incident: native breathing fallback for an airless fire", () => FireAir(false)),
            ("incident: another worker can reach the same shelf", IncidentHandoff),
            ("incident: cleanup in four percent oxygen", IncidentCleanupAir),
            ("incident: fire then loaded armory crate with full pockets", FireThenCrate),
            ("incident: mechanic welds a real leak under weak radiation", () => IncidentLeak(false)),
            ("incident: small but open leak gets repaired", () => IncidentLeak(false, small: true)),
            ("incident: mechanic enters a flooded room to weld", () => IncidentLeak(true)),
            ("incident: fire, containment and flooded repair in one crew", () => { FireThenCrate(); IncidentLeak(true); }),
            ("occupancy: prefer a free worker over a combatant", () => CombatAssignment(interrupt: false)),
            ("occupancy: hand off cleanup when combat starts", () => CombatAssignment(interrupt: true)),
            ("occupancy: wait and resume when both workers are busy", () => CombatAssignment(interrupt: true, busyBackup: true)),
            ("occupancy: stronger autonomous travel", () => TravelAssignment(81)),
            ("occupancy: equal autonomous travel", () => TravelAssignment(80)),
            ("occupancy: weaker autonomous travel", () => TravelAssignment(79)),
            ("occupancy: the other firefighter cannot fill both slots", BusyFireTeam)
        }).ToArray();
        string? filter = Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER");
        if (filter?.StartsWith("pickup study", StringComparison.OrdinalIgnoreCase) == true)
        {
            cases = PickupStudyCases().ToArray();
        }
        if (!string.IsNullOrEmpty(filter))
        {
            cases = cases.Where(test => test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
            Check(cases.Length != 0, "No scenario matched the filter.");
        }
        if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_REPEAT") is { Length: > 0 } repeat)
        {
            Check(cases.Length == 1 && !string.IsNullOrEmpty(filter), "Repeat requires one filtered scenario.");
            Check(int.TryParse(repeat, out int count) && count > 0, "Expected a positive scenario repeat count.");
            var selected = cases.Single();
            cases = Enumerable.Range(1, count).Select(i => ($"{selected.Name} [{i}/{count}]", selected.Run)).ToArray();
        }
        int failures = 0;
        foreach (var scenario in cases) { RunCase(scenario.Name, scenario.Run); }
        Console.WriteLine($"Outpost scenarios: {cases.Length - failures}/{cases.Length} passed.");
        return failures == 0 ? 0 : 1;

        void RunCase(string name, Action test)
        {
            try
            {
                reputation.SetReputation(reputation.ReputationAtRoundStart);
                if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_RESPONSE_TRACE") == "1") { Console.WriteLine($"BEGIN {name}"); }
                test();
                Console.WriteLine("PASS " + name);
            }
            catch (Exception exception)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {name}: {exception.Message}");
                if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_RESPONSE_TRACE") == "1") { Console.Error.WriteLine(exception.StackTrace); }
                foreach (Character npc in characters)
                {
                    var manager = (npc.AIController as HumanAIController)?.ObjectiveManager;
                    var goal = manager?.CurrentObjective;
                    Console.Error.WriteLine($"  {npc.Name} id={npc.ID}: room={npc.CurrentHull?.ID}, position={npc.WorldPosition}, " +
                        $"goal={goal?.DebugTag}, priority={goal?.Priority}, destination={(goal?.CurrentSubObjective as AIObjectiveGoTo)?.Target?.WorldPosition}, " +
                        $"removed={npc.Removed}, incapacitated={npc.IsIncapacitated}, inventory={string.Join(",", npc.Inventory.AllItems.Select(item => item.Prefab.Identifier))}");
                    if (manager != null)
                    {
                        Console.Error.WriteLine("    bids: " + string.Join(", ", manager.Objectives.Where(o => o.Priority > 0)
                            .Select(o => $"{o.Identifier}={o.Priority:F2}")));
                    }
                }
                foreach (Item item in items)
                {
                    Console.Error.WriteLine($"  {item.Prefab.Identifier} id={item.ID}: room={item.CurrentHull?.ID}, position={item.WorldPosition}, parent={item.ParentInventory?.Owner}, removed={item.Removed}, shielded={item.HasTag(Shielding)}");
                }
            }
            finally
            {
                foreach (Character npc in characters.Where(npc => !npc.Removed)) { npc.Remove(); }
                foreach (Item item in items.Where(item => !item.Removed)) { item.Remove(); }
                characters.Clear();
                items.Clear();
                RemoveEmergencyGear();
                foreach (var fire in Hull.HullList.Where(hull => hull.Submarine == outpost || hull.Submarine == Submarine.MainSub)
                    .SelectMany(hull => hull.FireSources).ToArray())
                {
                    fire.Remove();
                }
                Advance(4);
            }
        }
    }

    private void GeneratedOutpostSupplies()
    {
        Check(HasConnectedDecks(outpost), "The seeded outpost needs connected rooms on multiple decks for the manual tests.");
        Check(HasConnectedDecks(Submarine.MainSub), "The Dugong needs connected rooms on multiple decks for the manual tests.");

        // Let the game's initial loot spawn, then remove the emergency supplies before
        // the production plugin takes its stock of the generated outpost.
        Advance(1);
        RemoveEmergencyGear();
        var supplied = new[] { SuitId, TongsId, CrateId }
            .ToDictionary(id => id, _ => Array.Empty<Item>());
        Advance(7);
        foreach (Identifier id in supplied.Keys.ToArray()) { supplied[id] = OnStation(id); }
        Check(supplied.Values.All(gear => gear.Length > 0),
            "Incomplete emergency kit: " + string.Join(", ", supplied.Select(pair => $"{pair.Key}={pair.Value.Length}")) +
            ".");

        foreach (var (id, gear) in supplied)
        {
            Check(gear.Length == 1, $"Expected exactly one {id}, found {gear.Length}.");
        }
        Check(supplied[SuitId][0].OwnInventory.AllItems.Any(item =>
                item.HasTag("oxygensource".ToIdentifier()) && item.Condition > 0),
            "The generated suit did not have a usable oxygen tank.");
        Check(supplied[SuitId][0].ParentInventory?.Owner is Item &&
            supplied[TongsId][0].ParentInventory?.Owner is Item, "The suit or tongs were not placed in storage.");
        Check(supplied[CrateId][0].ParentInventory != null ||
            supplied[CrateId][0].CurrentHull is { WaterPercentage: < 5, LethalPressure: <= 0 },
            "The crate was not placed in a dry room or on a shelf.");
        Advance(4);
        foreach (Identifier id in supplied.Keys)
        {
            Check(OnStation(id).SequenceEqual(supplied[id]), $"Repeated updates changed the stock of {id}.");
        }
    }

    private static bool HasConnectedDecks(Submarine sub) =>
        Hull.HullList.Where(hull => hull.Submarine == sub && hull.WaterPercentage < 50).Any(hull =>
        {
            var connected = hull.GetConnectedHulls(includingThis: true, ignoreClosedGaps: true)
                .Where(other => other.Submarine == sub && other.WaterPercentage < 50).ToArray();
            return connected.Length >= 3 && connected.Any(other =>
                other.WorldRect.Y <= hull.WorldRect.Y - hull.WorldRect.Height + 16);
        });

    private Item[] OnStation(Identifier id) =>
        Item.ItemList.Where(item => item.Prefab.Identifier == id &&
            item.GetRootInventoryOwner() is Item root && root.CurrentHull?.Submarine == outpost).ToArray();

    private void ShieldedRod()
    {
        RemoveEmergencyGear();
        Character carrier = SpawnCharacter("captain", -65, player: true);
        Character guard = SpawnCharacter("securityofficer", 65);
        Item crate = SpawnItem(CrateId, -65);
        Item rod = SpawnRod(-65);
        Check(crate.OwnInventory.TryPutItem(rod, carrier), "Could not place the test rod in the crate.");
        Check(crate.HasTag(Shielding), "The crate was not closed.");
        Check(carrier.Inventory.TryPutItem(crate, carrier, Hands), "Could not equip the test crate.");
        float before = reputation.Value;
        Advance(5);
        Check(!carrier.IsCriminal && reputation.Value == before, "The shielded carrier was penalized.");
        Check(!HasArrestOrder(guard, carrier), "The guard targeted a shielded carrier.");
        Check(rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), "The rod is no longer shielded.");
    }

    private void UnattendedRod(bool withSuit, bool withTongs)
    {
        RemoveEmergencyGear();
        float before = reputation.Value;
        SpawnCharacter("captain", -65);
        Item? tongs = withTongs ? SpawnItem(TongsId, 130) : null;
        Item? suit = withSuit ? SpawnItem(SuitId, 200) : null;
        if (suit != null && !suit.OwnInventory.AllItems.Any())
        {
            var oxygen = ItemPrefab.Prefabs["oxygentank".ToIdentifier()];
            Entity.Spawner.AddItemToSpawnQueue(oxygen, suit.OwnInventory, spawnIfInventoryFull: false);
            Entity.Spawner.Update(createNetworkEvents: false);
        }
        Item crate = SpawnItem(CrateId, -100);
        SpawnCharacter("engineer", 165);
        Item rod = SpawnItem(SpentRodId, -175);
        Check(rod.HasTag(Active), "The spent fuel rod did not emit radiation.");
        CheckActualPickup(rod, suit, tongs);
        Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding),
            25, "The assigned worker did not leave the rod in a closed crate.");
        Check(reputation.Value == before, "An unattended rod changed reputation.");
    }

    private void CheckActualPickup(Item rod, Item? suit, Item? tongs)
    {
        var jobs = (System.Collections.IDictionary)Field(Field(ModUpdate.Target, "cleanup"), "jobs")!;
        Until(() => rod.GetRootInventoryOwner() is Character, 20, "No worker picked up the loose rod.");
        var worker = (Character)rod.GetRootInventoryOwner();
        var job = jobs[rod];
        Check(Property(job, "Responder") == worker, "Someone other than the assigned worker collected the rod.");
        Check(((HumanAIController)worker.AIController).ObjectiveManager.CurrentObjective.Priority == 80,
            "Pickup did not run at the fixed cleanup priority.");
        if (suit != null && worker.HasEquippedItem(suit))
        {
            Check(worker.HasEquippedItem(suit, InvSlotType.OuterClothes), "Suit was held but not worn.");
        }
        if (Property(job, "Tongs") is Item grip)
        {
            Check(grip == tongs && worker.HasEquippedItem(grip, predicate: CharacterInventory.IsHandSlotType) &&
                rod.ParentInventory?.Owner == grip, "The worker did not use the planned tongs.");
        }
        else
        {
            Check(rod.ParentInventory?.Owner == worker, "The worker did not pick up the rod by hand.");
        }
    }

    private void FullCrate()
    {
        RemoveEmergencyGear();
        Character engineer = SpawnCharacter("engineer", -100);
        Item crate = SpawnItem(CrateId, -100);
        while (!crate.OwnInventory.IsFull())
        {
            Item inactiveRod = SpawnItem(RodId, -105);
            Check(crate.OwnInventory.TryPutItem(inactiveRod, engineer), "Could not fill the scenario crate.");
        }
        var originalContents = crate.OwnInventory.AllItems.ToArray();
        float before = reputation.Value;
        Item rod = SpawnItem(SpentRodId, -175);
        Check(rod.HasTag(Active), "The spent fuel rod did not emit radiation.");
        Until(() => rod.ParentInventory?.Owner is Item station &&
                station.GetComponent<Deconstructor>() is { IsActive: true },
            25, "The engineer did not start the deconstructor after finding the crate full.");
        Check(originalContents.SequenceEqual(crate.OwnInventory.AllItems), "The engineer disturbed the full crate.");
        Check(reputation.Value == before, "An unattended rod changed reputation.");
        Until(() => rod.Removed, 15, "The deconstructor did not process the rod.");
    }

    private void CleanupGripFails(bool dropped)
    {
        RemoveEmergencyGear();
        var worker = SpawnCharacter("engineer", 0, player: true);
        var tongs = SpawnItem(TongsId, 0);
        var crate = SpawnItem(CrateId, dropped ? 205 : 0);
        var spare = dropped ? null : SpawnItem(SpentRodId, 5);
        spare?.RemoveTag(Active);
        var rod = SpawnItem(SpentRodId, 10);
        Check(worker.Inventory.TryPutItem(tongs, worker, Hands), "Could not equip the test tongs.");
        var type = ModAssembly.GetType("EnhancedReactorAI.EngineerCleanup", throwOnError: true)!;
        const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        double now = Timing.TotalTimeUnpaused;
        var choice = Activator.CreateInstance(type.GetNestedType("Choice", BindingFlags.NonPublic)!,
            new object?[] { crate, null });
        var job = Activator.CreateInstance(type, privateInstance, binder: null,
            new[] { worker, rod, outpost, choice }, culture: null);
        Check(job != null, "Could not reserve the test tongs and destination.");
        var advance = type.GetMethod("Continue", privateInstance)!;
        // Isolate pickup and transport from crate placement to control the loss of the grip.
        type.GetField("crateReady", privateInstance)!.SetValue(job, true);
        if (spare != null)
        {
            Check(tongs.OwnInventory.TryPutItem(spare, worker), "Could not fill the reserved grip.");
        }
        else
        {
            StepCleanup();
            Check(rod.ParentInventory?.Owner == tongs, "The worker did not secure the initial grip.");
            rod.Drop(worker);
            Check(rod.ParentInventory == null, "Could not simulate loss of the grip.");
        }
        StepCleanup();
        Check(rod.ParentInventory?.Owner == worker || rod.ParentInventory?.Owner == crate,
            "The worker did not pick up the rod by hand after losing the grip.");
        if (rod.ParentInventory?.Owner != crate)
        {
            worker.TeleportTo(crate.WorldPosition + new Vector2(0, 15));
            Advance(Step);
            StepCleanup();
        }
        for (int step = 0; step < 15 && Property(job, "Completed") is not true; step++)
        {
            Advance(0.25f);
            StepCleanup();
        }
        Check(rod.ParentInventory?.Owner == crate && Property(job, "Completed") is true,
            "The worker did not finish disposal after losing the grip.");

        void StepCleanup() => advance.Invoke(job,
            new object[] { Timing.TotalTimeUnpaused, (Action<ISpatialEntity>)(_ => { }), (Action)(() => { }), (Action)(() => { }) });
    }

    private void WitnessedCarrier()
    {
        RemoveEmergencyGear();
        Character carrier = SpawnCharacter("captain", -35, player: true);
        // Keep the scenario under test control: the carrier must hold the rod until the
        // explicit drop, even if Enhanced Reactors would incapacitate them first.
        carrier.GodMode = true;
        Character guard = SpawnCharacter("securityofficer", 55);
        guard.GiveJobItems(isPvPMode: false, createNetworkEvent: false);
        SpawnCharacter("captain", -115);
        SpawnCharacter("mechanic", 15);
        Item rod = SpawnRod(-35);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "The carrier could not equip the rod.");
        float before = reputation.Value;
        Advance(0.75f);
        Check(!carrier.IsCriminal && reputation.Value == before, "The carrier was penalized before the warning interval.");
        Until(() => carrier.IsCriminal && reputation.Value < before && HasArrestOrder(guard, carrier),
            8, "A witnessed carrier did not receive both a reputation penalty and an arrest order.");
        rod.Drop(carrier, createNetworkEvent: false);
        float after = reputation.Value;
        Advance(1);
        Check(carrier.IsCriminal &&
            (HasArrestOrder(guard, carrier) || carrier.IsHandcuffed || carrier.IsIncapacitated),
            "Dropping the rod cleared the response to the carrier before the guard could intervene.");
        Check(reputation.Value == after, "The same incident incurred more than one reputation penalty.");
        CheckReputation(before - 5, "An incident without casualties cost more or less than 5 reputation.");
    }

    private void RadiationDeaths()
    {
        RemoveEmergencyGear();
        var carrier = SpawnCharacter("captain", -35, player: true);
        carrier.GodMode = true;
        var victims = new[] { -115f, -80f, 5f, 45f, 85f }
            .Select(offset => SpawnCharacter("captain", offset)).ToArray();
        Item rod = SpawnRod(-35);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "The carrier could not equip the rod.");
        float before = reputation.Value;
        var radiation = AfflictionPrefab.Prefabs[RadiationSickness];
        Advance(0.5f);
        foreach (var victim in victims)
        {
            // Inject a controlled dose so this case does not depend on the source mod's damage tick timing.
            victim.CharacterHealth.ApplyAffliction(null, radiation.Instantiate(15));
        }
        Advance(0.5f);
        CheckReputation(before, "A nonfatal exposure was penalized before the warning interval.");
        victims[0].Kill(CauseOfDeathType.Affliction, radiation.Instantiate(15), log: false);
        Advance(0.5f);
        CheckReputation(before - 10, "The first radiation death did not charge one incident and one casualty.");

        // The second death occurs after this rod can no longer generate an active incident.
        rod.Remove();
        Advance(4);
        victims[1].Kill(CauseOfDeathType.Drowning, null, log: false);
        Advance(0.5f);
        CheckReputation(before - 10, "An unrelated death was charged as a radiation casualty.");
        victims[2].Kill(CauseOfDeathType.Affliction, radiation.Instantiate(15), log: false);
        Advance(0.5f);
        CheckReputation(before - 15, "A radiation death after cleanup was not counted.");
        victims[3].Kill(CauseOfDeathType.Affliction, radiation.Instantiate(15), log: false);
        victims[4].Kill(CauseOfDeathType.Affliction, radiation.Instantiate(15), log: false);
        Advance(2);
        CheckReputation(before - Reputation.MaxReputationLossFromNPCDamage,
            "Late or repeated death accounting did not respect the vanilla reputation cap.");
    }

    private void UnattributedRadiationDeath()
    {
        RemoveEmergencyGear();
        var victim = SpawnCharacter("captain", -90);
        SpawnItem(SpentRodId, -125);
        float before = reputation.Value;
        var radiation = AfflictionPrefab.Prefabs[RadiationSickness];
        Advance(0.5f);
        victim.CharacterHealth.ApplyAffliction(null, radiation.Instantiate(15));
        Advance(0.5f);
        victim.Kill(CauseOfDeathType.Affliction, radiation.Instantiate(15), log: false);
        Advance(1);
        CheckReputation(before, "A death from a rod without an identified carrier was penalized.");
    }

    private void OverlappingReactorLeak()
    {
        RemoveEmergencyGear();
        var (reactor, reactorFuel) = SpawnLeakingReactor();

        var carrier = SpawnCharacter("captain", -35, player: true);
        carrier.GodMode = true;
        var victim = SpawnCharacter("captain", 20);
        Item rod = SpawnRod(-35);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not equip the test rod.");
        float before = reputation.Value;
        Advance(0.5f);
        var radiation = AfflictionPrefab.Prefabs[RadiationSickness];
        victim.CharacterHealth.ApplyAffliction(null, radiation.Instantiate(15));
        Advance(0.5f);
        Check(reactor.ConditionPercentage < 75 && reactorFuel.ParentInventory?.Owner == reactor,
            "The source of background radiation disappeared before the casualty.");
        victim.Kill(CauseOfDeathType.Affliction, radiation.Instantiate(15), log: false);
        Advance(0.5f);
        CheckReputation(before, "A death in an overlapping reactor leak was attributed to the carrier.");
    }

    private void LaterReactorLeak()
    {
        RemoveEmergencyGear();
        var carrier = SpawnCharacter("captain", -35, player: true);
        carrier.GodMode = true;
        var confirmed = SpawnCharacter("captain", 0);
        var minor = SpawnCharacter("captain", 40);
        Item rod = SpawnRod(-35);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not equip the test rod.");
        float before = reputation.Value;
        var radiation = AfflictionPrefab.Prefabs[RadiationSickness];
        Advance(0.5f);
        confirmed.CharacterHealth.ApplyAffliction(null, radiation.Instantiate(6));
        minor.CharacterHealth.ApplyAffliction(null, radiation.Instantiate(5));
        Advance(0.5f);
        confirmed.CharacterHealth.ApplyAffliction(null, radiation.Instantiate(6));
        Advance(0.5f);
        rod.Remove();

        SpawnLeakingReactor();
        confirmed.CharacterHealth.ApplyAffliction(null, radiation.Instantiate(15));
        minor.CharacterHealth.ApplyAffliction(null, radiation.Instantiate(15));
        Advance(0.5f);
        minor.Kill(CauseOfDeathType.Affliction, radiation.Instantiate(15), log: false);
        Advance(0.5f);
        CheckReputation(before, "A small rod dose and a later leak were combined into one attributable dose.");
        confirmed.Kill(CauseOfDeathType.Affliction, radiation.Instantiate(15), log: false);
        Advance(0.5f);
        CheckReputation(before - 10, "A reactor leak erased a confirmed rod dose and its casualty penalty.");
    }

    private (Item Reactor, Item Fuel) SpawnLeakingReactor()
    {
        var reactor = SpawnItem("reactor1".ToIdentifier(), 160);
        Item reactorFuel = SpawnItem(RodId, 150);
        reactorFuel.AddTag(Active);
        Check(reactor.OwnInventory.TryPutItem(reactorFuel, user: null),
            "Could not load active fuel into the test reactor.");
        reactor.Condition = reactor.MaxCondition * 0.6f;
        return (reactor, reactorFuel);
    }

    private void CheckReputation(float expected, string message) =>
        Check(Math.Abs(reputation.Value - expected) < 0.001f,
            $"{message} Expected {expected}, found {reputation.Value}.");

    private void CrewAvoidsRods()
    {
        Hull compartment = GetSubmarineRoom();
        var crew = SpawnCharacter("captain", 25, compartment: compartment);
        var mechanic = SpawnCharacter("mechanic", -25, compartment: compartment);
        var carrier = SpawnCharacter("captain", 0, player: true, compartment: compartment);
        crew.GodMode = true;
        mechanic.GodMode = true;
        carrier.GodMode = true;
        var rod = SpawnItem(SpentRodId, 0, compartment);
        var shielded = SpawnItem(CrateId, -60, compartment);
        shielded.AddTag(Shielding);
        Check(shielded.OwnInventory.TryPutItem(rod, user: null), "Could not shield the test rod.");
        Advance(0.5f);
        Check(Withdrawal(crew) == null, "The closed crate caused avoidance.");

        // Idle crew may already have wandered out while the rod was safely stored.
        crew.TeleportTo(RoomCenter(compartment) + new Vector2(25, 0));
        mechanic.TeleportTo(RoomCenter(compartment) + new Vector2(-25, 0));
        Advance(Step);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not carry the exposed rod.");
        RunPluginUpdate();
        Check(Withdrawal(crew) != null, "The crew ignored a hand-held rod.");
        Check(Withdrawal(mechanic) != null, "The hired mechanic ignored a hand-held rod.");
        Check(CleanupObjective(mechanic) == null, "The mechanic tried to take the rod from the carrier.");

        var tongs = SpawnItem(TongsId, 0, compartment);
        Check(tongs.OwnInventory.TryPutItem(rod, user: null), "Could not transfer the rod into tongs.");
        Check(carrier.Inventory.TryPutItem(tongs, carrier, Hands), "Could not carry the filled tongs.");
        Advance(0.5f);
        Check(Withdrawal(crew) != null, "The tongs blocked avoidance.");

        var openCrate = SpawnItem(CrateId, 60, compartment);
        Check(openCrate.OwnInventory.TryPutItem(rod, user: null), "Could not transfer the rod into the open crate.");
        // The crate controller clears the shielding tag while the lid is open.
        openCrate.Tags = string.Empty;
        Advance(0.5f);
        Check(Withdrawal(crew) != null, "An open crate with no carrier blocked avoidance.");
        Until(() => crew.CurrentHull != compartment && crew.CurrentHull?.Submarine == compartment.Submarine,
            18, "The crew member did not reach another compartment.");

        Check(shielded.OwnInventory.TryPutItem(rod, user: null), "Could not contain the rod again.");
        Until(() => Withdrawal(crew) == null, 2, "The crew still avoided the room after the rod was shielded.");
    }

    private void CrewCleansUpRod()
    {
        Hull compartment = GetSubmarineRoom();
        float edge = Math.Min(205, compartment.WorldRect.Width / 2f - 30);
        var engineer = SpawnCharacter("engineer", edge - 35, compartment: compartment);
        var manager = ((HumanAIController)engineer.AIController).ObjectiveManager;
        var routine = new AIObjectiveGoTo(engineer, engineer, manager, repeat: true)
        {
            OverridePriority = AIObjectiveManager.HighestOrderPriority
        };
        manager.AddObjective(routine);
        var crate = SpawnItem(CrateId, -edge + 45, compartment);
        var tongs = SpawnItem(TongsId, edge - 40, compartment);
        var suit = SpawnItem(SuitId, edge, compartment);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["oxygentank".ToIdentifier()],
                suit.OwnInventory, spawnIfInventoryFull: false);
            Entity.Spawner.Update(createNetworkEvents: false);
        }
        Advance(1);
        engineer.TeleportTo(suit.WorldPosition + new Vector2(0, 20));
        var rod = SpawnItem(SpentRodId, -edge, compartment);
        var reactor = SpawnItem("reactor1".ToIdentifier(), 0, compartment);
        Until(() => compartment.TemporaryAvoidStayingTime > 0 && reactor.CurrentHull == compartment, 2,
            "The deck cleanup test room was not marked as a reactor compartment.");
        Until(() => manager.CurrentObjective?.CurrentSubObjective == CleanupObjective(engineer) &&
            manager.CurrentObjective?.Priority > routine.Priority, 3,
            "Rod cleanup did not preempt a routine task at order priority.");
        CheckActualPickup(rod, suit, tongs);
        Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), 25,
            "The engineer did not put the loose rod in a closed crate aboard the submarine.");
        Until(() => manager.CurrentObjective == routine, 3, "The routine task did not resume after cleanup.");
    }

    private void CrewPrioritizesFire(bool cleanup)
    {
        Hull compartment = GetSubmarineRoom();
        Hull fireRoom = compartment.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .Where(hull => hull.Submarine == compartment.Submarine && hull.WaterPercentage < 5)
            .OrderBy(hull => Vector2.DistanceSquared(hull.WorldPosition, compartment.WorldPosition))
            .First();
        var crew = SpawnCharacter(cleanup ? "engineer" : "captain", 0, compartment: compartment);
        var extinguisher = SpawnItem("extinguisher".ToIdentifier(), 0, compartment);
        Check(crew.Inventory.TryPutItem(extinguisher, crew, Hands), "Could not equip a fire extinguisher.");
        if (cleanup) { SpawnItem(CrateId, -70, compartment); }
        crew.GodMode = true;
        var rod = SpawnItem(SpentRodId, 75, compartment);
        Check(rod.HasTag(Active), "The firefighting scenario rod was inactive.");
        Until(() => (cleanup ? CleanupObjective(crew) : Withdrawal(crew)) != null, 2,
            "The submarine rod response objective was missing.");
        crew.TeleportTo(RoomCenter(compartment));
        var fire = new FireSource(RoomCenter(fireRoom), fireRoom)
        {
            DamagesCharacters = false,
            DamagesItems = false
        };
        try
        {
            Check(fireRoom.FireSources.Contains(fire), "Could not start a fire in the test room.");
            var manager = ((HumanAIController)crew.AIController).ObjectiveManager;
            manager.AddObjective(new AIObjectiveExtinguishFire(crew, fireRoom, manager));
            Until(() => manager.CurrentObjective is AIObjectiveExtinguishFires or AIObjectiveExtinguishFire,
                5, "The crew member did not switch to firefighting.");
        }
        finally
        {
            if (!fire.Removed) { fire.Remove(); }
        }
    }

    private static AIObjective? Withdrawal(Character crew) =>
        ((HumanAIController)crew.AIController).ObjectiveManager.Objectives.SelectMany(o => o.SubObjectives)
            .FirstOrDefault(goal => IsAvoidingThreat(goal, "Withdrawal"));

    private void StalledRodRetreat()
    {
        var compartment = GetSubmarineRoom();
        var crew = SpawnCharacter("assistant", 0, compartment: compartment);
        var carrier = SpawnCharacter("captain", -60, player: true, compartment: compartment);
        var rod = SpawnItem(SpentRodId, -60, compartment);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not equip the test rod.");
        Vector2 hold = RoomCenter(compartment);
        crew.TeleportTo(hold);
        var manager = ((HumanAIController)crew.AIController).ObjectiveManager;
        Until(() => manager.CurrentObjective?.CurrentSubObjective == Withdrawal(crew) && Withdrawal(crew) != null, 1,
            "The crew member did not start retreating.");
        var first = (AIObjectiveGoTo)Withdrawal(crew)!;
        Advance(0.3f);
        first.Abandon = true;
        Until(() => Withdrawal(crew) is AIObjectiveGoTo next && next.Target != first.Target, 4,
            "The rejected refuge was selected again after native abandonment.");
        var replacement = Withdrawal(crew)!;
        crew.Remove();
        RunPluginUpdate();
        Check(!replacement.Abandon, "Removing the responder invoked GoTo.OnAbandon against a removed character.");
    }

    private static bool IsAvoidingThreat(AIObjective? goal, string mode) =>
        goal?.GetType().Name == "ResponseRoot" ? IsAvoidingThreat(goal.CurrentSubObjective, mode) :
        goal is { Abandon: false } && goal.GetType().Name == "ThreatAvoidanceMovement" &&
        Property(goal, "Mode")?.ToString() == mode;

    private static AIObjective? CleanupObjective(Character crew) =>
        ((HumanAIController)crew.AIController).ObjectiveManager.Objectives.SelectMany(o => o.SubObjectives)
            .FirstOrDefault(goal => !goal.Abandon && goal.Identifier == "enhancedreactorai.cleanuprod".ToIdentifier());

    private void ReactorRoomIdle()
    {
        Hull compartment = GetSubmarineRoom();
        var reactor = SpawnItem("reactor1".ToIdentifier(), -100, compartment);
        Until(() => compartment.TemporaryAvoidStayingTime > 0, 2,
            "The installed reactor did not mark its compartment for idle NPCs.");
        var npc = SpawnCharacter("captain", 0, compartment: compartment);
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        Check(AIObjectiveIdle.IsForbidden(compartment), "Vanilla idle objectives still allow the reactor compartment.");
        var enter = new AIObjectiveGoTo(compartment, npc, manager)
        {
            OverridePriority = AIObjectiveManager.HighestOrderPriority,
            AllowGoingOutside = false
        };
        Check(enter.IsAllowed, "The idle restriction disallowed a movement task in the reactor room.");

        reactor.Remove();
        if (!Item.ItemList.Any(item => item.CurrentHull == compartment && item.GetComponent<Reactor>() != null))
        {
            Until(() => compartment.TemporaryAvoidStayingTime <= 0, 2,
                "The idle restriction did not expire once the reactor was removed.");
        }
    }

    private void ReactorRoomAssignedOccupant()
    {
        Hull compartment = GetSubmarineRoom();
        SpawnItem("reactor1".ToIdentifier(), -100, compartment);
        var npc = SpawnCharacter("assistant", 40, compartment: compartment);
        var idle = ((HumanAIController)npc.AIController).ObjectiveManager.GetObjective<AIObjectiveIdle>();
        idle.Behavior = AIObjectiveIdle.BehaviorType.StayInHull;
        idle.TargetHull = compartment;
        // Isolate the mod's timer from vanilla safety and the sub's authored AvoidStaying setting.
        compartment.TemporaryAvoidStayingTime = 0;
        RunPluginUpdate();
        Check(idle.TargetHull == compartment && compartment.TemporaryAvoidStayingTime <= 0,
            "The mod refreshed its idle restriction for the scripted occupant's assigned room.");
    }

    private void FirefighterSelection(string? specialistJob, bool shielded = false, bool handoff = false, bool onOutpost = false)
    {
        if (onOutpost) { RemoveEmergencyGear(); }
        Hull startRoom = onOutpost ? room : GetSubmarineRoom();
        Hull fireRoom = handoff ? startRoom : startRoom.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .Where(hull => hull.Submarine == startRoom.Submarine && hull.WaterPercentage < 5)
            .OrderBy(hull => Vector2.DistanceSquared(hull.WorldPosition, startRoom.WorldPosition))
            .First();
        var crew = SpawnCharacter("captain", 35, compartment: startRoom);
        var specialist = specialistJob == null ? null : SpawnCharacter(specialistJob, -35, compartment: startRoom);
        Item? suit = null;
        if (specialistJob == "assistant" && specialist != null)
        {
            suit = SpawnItem(SuitId, -35, startRoom);
            if (!suit.OwnInventory.AllItems.Any())
            {
                Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["oxygentank".ToIdentifier()],
                    suit.OwnInventory, spawnIfInventoryFull: false);
                Entity.Spawner.Update(createNetworkEvents: false);
            }
            Check(specialist.Inventory.TryPutItem(suit, specialist, new[] { InvSlotType.OuterClothes }),
                "Could not equip the test radiation suit.");
        }
        foreach (var firefighter in characters.Where(npc => npc == crew || npc == specialist))
        {
            var extinguisher = SpawnItem("extinguisher".ToIdentifier(), 0, startRoom);
            Check(firefighter.Inventory.TryPutItem(extinguisher, firefighter, Hands),
                "Could not equip the test extinguisher.");
        }

        Item? crate = shielded ? SpawnItem(CrateId, 20, fireRoom) : null;
        Item rod = SpawnItem(RodId, 20, fireRoom);
        rod.AddTag(Active);
        if (crate != null)
        {
            Check(crate.OwnInventory.TryPutItem(rod, user: null), "Could not shield the test rod.");
            Check(crate.HasTag(Shielding), "The test crate was open.");
        }
        if (handoff)
        {
            var manager = ((HumanAIController)specialist!.AIController).ObjectiveManager;
            // Keep the protected fixture on firefighting so native fire evacuation does not mask the handoff.
            if (manager.GetObjective<AIObjectiveFindSafety>() is { } safety) { safety.Abandon = true; }
        }
        Vector2 firePosition = handoff ? specialist!.WorldPosition + new Vector2(30, 0) : RoomCenter(fireRoom);
        var fire = new FireSource(firePosition, fireRoom)
        {
            DamagesCharacters = false,
            DamagesItems = false
        };
        if (handoff) { fire.Size = new Vector2(60, 30); }
        try
        {
            Check(fireRoom.FireSources.Contains(fire), "Could not start the reactor hazard test fire.");
            var crewManager = ((HumanAIController)crew.AIController).ObjectiveManager;
            var vanilla = crewManager.GetObjective<AIObjectiveExtinguishFires>();
            if (vanilla == null)
            {
                vanilla = new AIObjectiveExtinguishFires(crew, crewManager);
                crewManager.AddObjective(vanilla);
            }
            vanilla.AddTarget(fireRoom);
            if (!handoff && !shielded && specialist != null && suit != null)
            {
                ReportFireAndRod(specialist, fireRoom, rod);
                RunPluginUpdate();
            }

            var preferredId = "enhancedreactorai.firefighting".ToIdentifier();
            if (handoff)
            {
                var specialistManager = ((HumanAIController)specialist!.AIController).ObjectiveManager;
                var updateTargets = typeof(AIObjectiveExtinguishFires).BaseType!.GetMethod("UpdateTargets",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
                updateTargets.Invoke(vanilla, null);
                Check(vanilla.Objectives.ContainsKey(fireRoom), "The ordinary firefighter did not acquire the fire.");
                RunPluginUpdate();
                // Use vanilla objective selection while keeping NPCs in the arranged fire positions.
                var getCurrentObjective = typeof(AIObjectiveManager).GetMethod("GetCurrentObjective",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                Check(getCurrentObjective.Invoke(specialistManager, null) is AIObjective active &&
                    active.Identifier == preferredId,
                    "The protected firefighter did not activate the firefighting task inside the room.");
                RunPluginUpdate();
                Check(!vanilla.ReportedTargets.Contains(fireRoom) && !vanilla.Objectives.ContainsKey(fireRoom),
                    "Unprotected crew kept the target while a protected firefighter was in the room.");
                suit!.Drop(specialist);
                RunPluginUpdate();
                updateTargets.Invoke(vanilla, null);
                Check(HasPreferredFirefighterObjective(specialist) && !specialist.HasEquippedItem(suit),
                    "Losing a suit cancelled a valid firefighter assignment.");
                fire.Remove();
                RunPluginUpdate();
                return;
            }
            CheckSpecialist();
            if (!Knows(crew, rod))
            {
                Check(crewManager.Objectives.All(goal => goal.Identifier != preferredId),
                    "The fire report disclosed a hidden hazard.");
            }

            void CheckSpecialist()
            {
                if (specialist != null && suit != null && !shielded)
                {
                    var manager = ((HumanAIController)specialist.AIController).ObjectiveManager;
                    Until(() => manager.CurrentObjective?.Identifier == preferredId, 3,
                        "The protected crew member did not take priority for the fire.");
                }
                else
                {
                    RunPluginUpdate();
                    var updateTargets = typeof(AIObjectiveExtinguishFires).BaseType!.GetMethod("UpdateTargets",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
                    updateTargets.Invoke(vanilla, null);
                    Check(vanilla.Objectives.ContainsKey(fireRoom), "Vanilla firefighting did not pick up the fire.");
                    if (specialist?.AIController is HumanAIController ai)
                    {
                        Check(ai.ObjectiveManager.Objectives.All(goal => goal.Identifier != preferredId),
                            "A shielded rod or an unprotected engineer triggered preferred firefighting.");
                    }
                }
            }
        }
        finally
        {
            if (!fire.Removed) { fire.Remove(); }
        }
    }

    private static Hull GetSubmarineRoom() =>
        Hull.HullList.Where(hull => hull.Submarine == Submarine.MainSub && hull.WorldRect.Width > 200 &&
                hull.OxygenPercentage > 50 && hull.WaterPercentage < 5)
            .Where(hull => hull.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
                .Any(other => other.Submarine == hull.Submarine && other.WaterPercentage < 5))
            .OrderByDescending(hull => hull.WorldRect.Width)
            .First();

    private void EngineerPreparesForFire(bool onOutpost)
    {
        if (onOutpost) { RemoveEmergencyGear(); }
        Hull compartment = onOutpost ? room : GetSubmarineRoom();
        Hull fireRoom = compartment.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .Where(hull => hull.Submarine == compartment.Submarine && hull.WaterPercentage < 5 && hull.WorldRect.Width > 100)
            .OrderBy(hull => Vector2.DistanceSquared(hull.WorldPosition, compartment.WorldPosition))
            .First();
        var engineer = SpawnCharacter("engineer", -35, compartment: compartment);
        var crew = SpawnCharacter("captain", 35, compartment: compartment);
        Item engineerSuit = SpawnSuit(-35);
        Item crewSuit = SpawnSuit(35);
        Check(crew.Inventory.TryPutItem(crewSuit, crew, new[] { InvSlotType.OuterClothes }),
            "Could not suit up the other crew member.");
        Item crate = SpawnItem(CrateId, 35, fireRoom);
        engineer.TeleportTo(engineerSuit.WorldPosition + new Vector2(0, 15));
        Advance(Step);
        var manager = ((HumanAIController)engineer.AIController).ObjectiveManager;
        if (manager.GetObjective<AIObjectiveFindSafety>() is { } safety) { safety.Abandon = true; }
        Check(fireRoom.FireSources.Count == 0, "A fire from an earlier scenario remained in the test room.");
        var fire = new FireSource(RoomCenter(fireRoom), fireRoom)
        {
            DamagesCharacters = false,
            DamagesItems = false
        };
        try
        {
            Check(fireRoom.FireSources.Contains(fire), "Could not start the engineer's test fire.");
            Item rod = SpawnItem(SpentRodId, -25, fireRoom);
            Check(rod.HasTag(Active), "The engineer's firefighting scenario rod was inactive.");
            if (!onOutpost) { ReportFireAndRod(engineer, fireRoom, rod); }
            RunPluginUpdate();
            var getCurrentObjective = typeof(AIObjectiveManager).GetMethod("GetCurrentObjective",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            Check(getCurrentObjective.Invoke(manager, null) is AIObjective { CurrentSubObjective: AIObjectiveExtinguishFire },
                "The protected crew member took precedence over the engineer with a suit available.");
            Check(CleanupObjective(engineer) == null && rod.ParentInventory == null,
                "The engineer started cleaning up the rod while its compartment was on fire.");
            manager.CurrentObjective.TryComplete(Step);
            Check(engineer.HasEquippedItem(engineerSuit), "The engineer did not equip the suit before firefighting.");
            fire.Remove();
            // Simulate the engineer reaching the fire before the fixture removes it.
            engineer.TeleportTo(RoomCenter(fireRoom) + new Vector2(-25, 0));
            if (onOutpost)
            {
                Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), 15,
                    "The protected outpost engineer did not put away the rod after the fire.");
            }
            else
            {
                Until(() => engineer.HasEquippedItem(engineerSuit) &&
                    (CleanupObjective(engineer) != null || rod.ParentInventory?.Owner == crate), 5, null);
                Check(engineer.HasEquippedItem(engineerSuit) &&
                    (CleanupObjective(engineer) != null || rod.ParentInventory?.Owner == crate),
                    $"The protected engineer did not take the cleanup task after the fire. Fires: {fireRoom.FireSources.Count}, " +
                    $"suit: {engineer.HasEquippedItem(engineerSuit)}, rod active: {rod.HasTag(Active)}, " +
                    $"crate room: {crate.CurrentHull?.ID}, fire room: {fireRoom.ID}.");
            }
        }
        finally
        {
            if (!fire.Removed) { fire.Remove(); }
        }

        Item SpawnSuit(float offset)
        {
            Item suit = SpawnItem(SuitId, offset, compartment);
            if (!suit.OwnInventory.AllItems.Any())
            {
                Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["oxygentank".ToIdentifier()],
                    suit.OwnInventory, spawnIfInventoryFull: false);
                Entity.Spawner.Update(createNetworkEvents: false);
            }
            return suit;
        }
    }

    private void CrewAvoidanceFollowsEngineer(bool onOutpost)
    {
        if (onOutpost) { RemoveEmergencyGear(); }
        Hull initial = onOutpost ? room : GetSubmarineRoom();
        // A docking connection can create a temporary hull above the airlock.
        // Characters placed there fall into another room before the one-second review.
        Hull next = initial.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .Where(hull => hull.Submarine == initial.Submarine && hull.WaterPercentage < 5 &&
                hull.WorldRect.Width > 100 && Deck(hull).Length > 0)
            .OrderBy(hull => Vector2.DistanceSquared(hull.WorldPosition, initial.WorldPosition))
            .First();
        var firstCrew = SpawnCharacter("assistant", 30, compartment: initial);
        var nextCrew = SpawnCharacter("assistant", 0, compartment: next);
        var engineer = SpawnCharacter("engineer", -30, compartment: initial);
        HoldPosition(firstCrew);
        HoldPosition(nextCrew);
        HoldPosition(engineer);
        float reputationBefore = reputation.Value;
        var tongs = SpawnItem(TongsId, -30, initial);
        var rod = SpawnItem(RodId, -30, initial);
        Check(tongs.OwnInventory.TryPutItem(rod, user: null) &&
            engineer.Inventory.TryPutItem(tongs, engineer, Hands), "Could not equip the engineer's tongs.");
        rod.AddTag(Active);
        RunPluginUpdate();
        float initialBid = Bid(firstCrew), adjacentBid = Bid(nextCrew);
        Check(initialBid > 3 && adjacentBid < initialBid, "Moving-rod control: expected stronger exposure near the carrier.");
        bool informed = Knows(nextCrew, rod);
        Check(informed || adjacentBid == 0, "An uninformed neighbor received a retreat bid.");

        for (int i = 0; i < 3; i++)
        {
            engineer.TeleportTo(RoomCenter(next) + new Vector2(-25, 0));
            Advance(0.35f);
            Check(Bid(nextCrew) > adjacentBid, "An observed approach did not raise the neighboring worker's risk.");
            if (informed)
            {
                Check(Property(Property(KnowledgeOf(nextCrew, rod), "PlanningPlace"), "Room") == initial,
                    "A brief crossing switched the stabilized deck label.");
            }
            engineer.TeleportTo(RoomCenter(initial) + new Vector2(-30, 0));
            Advance(0.35f);
        }
        engineer.TeleportTo(RoomCenter(next) + new Vector2(-25, 0));
        Advance(0.35f);
        Check(engineer.CurrentHull == next && rod.GetRootInventoryOwner() == engineer,
            "The engineer did not carry the rod to the next compartment.");
        // Compare simultaneous bids: illness can raise both workers' absolute urgency during the test.
        bool Shifted() => Bid(nextCrew) > Bid(firstCrew) && Bid(nextCrew) > adjacentBid &&
            Property(Property(KnowledgeOf(nextCrew, rod), "PlanningPlace"), "Room") == next;
        Until(Shifted, 2.5f, null);
        Check(Shifted(), $"Expected the larger bid to follow the rod: before {initialBid}/{adjacentBid}, " +
            $"after {Bid(firstCrew)}/{Bid(nextCrew)}, planned " +
            $"{(Property(Property(KnowledgeOf(nextCrew, rod), "PlanningPlace"), "Room") as Hull)?.ID}, expected {next.ID}.");
        if (onOutpost)
        {
            CheckReputation(reputationBefore, "An outpost engineer carrying the rod changed reputation.");
        }

        // The bid remains observable even when a stronger hold order wins.
        float Bid(Character npc) => ((HumanAIController)npc.AIController).ObjectiveManager.Objectives
            .SingleOrDefault(goal => goal.Identifier == "enhancedreactorai.radiationavoidance".ToIdentifier() &&
                Property(goal, "Refuge") is Hull)?.Priority ?? 0;
    }

    private void ReturnsBorrowedSuit()
    {
        RemoveEmergencyGear();
        var npc = SpawnCharacter("engineer", 0);
        var alreadySuited = SpawnCharacter("assistant", 80);
        HoldPosition(npc);
        HoldPosition(alreadySuited);
        npc.GodMode = true;
        alreadySuited.GodMode = true;
        var locker = SpawnItem("divingsuitlocker".ToIdentifier(), 10);
        var suit = SpawnItem(SuitId, 10);
        var personal = SpawnItem(SuitId, 80);
        Check(locker.OwnInventory.TryPutItem(suit, npc), "The locker could not hold the test suit.");
        var outer = new[] { InvSlotType.OuterClothes };
        Check(alreadySuited.Inventory.TryPutItem(personal, alreadySuited, outer), "Could not equip the personal suit.");
        var carrier = SpawnCharacter("captain", -20, player: true);
        var rod = SpawnItem(SpentRodId, -20);
        var protection = Field(ModUpdate.Target, "protection")!;
        var equip = protection.GetType().GetMethod("Equip", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Check(equip.Invoke(protection, new object[] { npc, suit }) is true, "Could not lend the test suit.");
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not hold the hazard during the test.");
        Advance(6);
        Check(npc.HasEquippedItem(suit, InvSlotType.OuterClothes), "The NPC removed protection during an active incident.");
        rod.Remove();
        Advance(2);
        Check(npc.HasEquippedItem(suit, InvSlotType.OuterClothes), "The NPC skipped the safe interval.");
        npc.TeleportTo(locker.WorldPosition + new Vector2(0, 10));
        Until(() => suit.ParentInventory?.Owner == locker, 9, "The NPC did not return the borrowed suit to its locker.");
        Check(alreadySuited.HasEquippedItem(personal, InvSlotType.OuterClothes), "The addon removed a suit it never lent.");

        Check(equip.Invoke(protection, new object[] { npc, suit }) is true, "Could not borrow again.");
        var storage = Item.ItemList.Where(item => item.CurrentHull == room && item.OwnInventory != null &&
            !item.NonInteractable).ToArray();
        try
        {
            foreach (var item in storage) { item.NonInteractable = true; }
            Until(() => suit.ParentInventory == null, 9, "The NPC kept the borrowed suit with all lockers unavailable.");
        }
        finally
        {
            foreach (var item in storage) { item.NonInteractable = false; }
        }
    }

    private void RefugeRejectsNewHazards()
    {
        var compartment = GetSubmarineRoom();
        var npc = SpawnCharacter("assistant", 0, compartment: compartment);
        var type = ModAssembly.GetType("EnhancedReactorAI.ThreatAvoidance", throwOnError: true)!;
        var safe = type.GetMethod("IsSafeFor", BindingFlags.Static | BindingFlags.NonPublic)!;
        Check(IsSafe(), "The initial refuge was not safe.");
        float water = compartment.WaterVolume;
        try
        {
            compartment.WaterVolume = compartment.Volume * 0.75f;
            Check(!IsSafe(), "An increasingly flooded refuge stayed valid.");
        }
        finally { compartment.WaterVolume = water; }
        var fire = new FireSource(RoomCenter(compartment), compartment) { DamagesCharacters = false, DamagesItems = false };
        try { Check(!IsSafe(), "A burning refuge stayed valid."); }
        finally { fire.Remove(); }
        var hostile = SpawnCharacter("securityofficer", 40, player: true, compartment: compartment);
        hostile.TeamID = CharacterTeamType.Team2;
        Check(npc.CanSeeTarget(hostile) && !IsSafe(), "A visible hostile did not invalidate the refuge.");

        bool IsSafe() => safe.Invoke(null, new object[] { npc, compartment }) is true;
    }

    private void RunPluginUpdate()
    {
        Timing.TotalTimeUnpaused += 0.3f;
        foreach (var hook in postUpdate) { hook(0.3f); }
    }

    private void MerchantAvoidsRod()
    {
        RemoveEmergencyGear();
        var merchant = SpawnCharacter("assistant", 0);
        merchant.CampaignInteractionType = CampaignMode.InteractionType.Store;
        var manager = ((HumanAIController)merchant.AIController).ObjectiveManager;
        var shopOrder = new AIObjectiveGoTo(room, merchant, manager, repeat: true)
        {
            IsWaitOrder = true,
            CloseEnough = 100
        };
        manager.SetForcedOrder(shopOrder);
        Check(manager.ForcedOrder == shopOrder, "The test merchant had no shop order.");

        var carrier = SpawnCharacter("captain", -70, player: true);
        var rod = SpawnItem(RodId, -70);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not equip the merchant scenario rod.");
        rod.AddTag(Active);
        RunPluginUpdate();
        Check(manager.ForcedOrder == null && manager.Objectives.Any(goal =>
                IsAvoidingThreat(goal, "Withdrawal")),
            "The merchant did not suspend the shop order to avoid the rod.");
        Until(() => merchant.CurrentHull is { } other && other != room && other.Submarine == outpost,
            18, "The merchant did not leave the exposed shop.");

        rod.Remove();
        RunPluginUpdate();
        Check(manager.ForcedOrder == shopOrder && merchant.CampaignInteractionType == CampaignMode.InteractionType.Store,
            "The merchant did not regain the original shop order and trading interaction.");
    }

    private void FallbackCleanup(bool onOutpost)
    {
        if (onOutpost) { RemoveEmergencyGear(); }
        Hull compartment = onOutpost ? room : GetSubmarineRoom();
        var responder = SpawnCharacter("assistant", 0, compartment: compartment);
        var crate = SpawnItem(CrateId, -55, compartment);
        var rod = SpawnItem(SpentRodId, -95, compartment);
        Check(rod.HasTag(Active), "The fallback cleanup rod was inactive.");
        if (!onOutpost)
        {
            Until(() => CleanupObjective(responder) != null, 6, "No backup cleanup was assigned on the submarine.");
        }
        Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), 24,
            "A non-technician did not put away the exposed rod.");
    }

    private void OceanCleanup(bool offerPressureSuit)
    {
        RemoveEmergencyGear();
        var exit = Gap.GapList.First(gap => gap.Submarine == outpost && !gap.IsRoomToRoom &&
            gap.ConnectedDoor != null && gap.linkedTo.OfType<Hull>().Any(hull => hull.IsAirlock));
        var airlock = exit.linkedTo.OfType<Hull>().Single();
        var deconstructors = Item.ItemList.Where(item => item.Submarine == outpost &&
            item.GetComponent<Deconstructor>() != null).Select(item => (Item: item, Condition: item.Condition)).ToArray();
        float originalWater = airlock.WaterVolume;
        try
        {
            foreach (var entry in deconstructors) { entry.Item.Condition = 0; }
            var worker = SpawnCharacter("engineer", 30, compartment: airlock);
            worker.GodMode = true;
            Item? ordinary = null;
            if (offerPressureSuit)
            {
                ordinary = SpawnChargedSuit(SuitId, 25);
                Check(worker.Inventory.TryPutItem(ordinary, worker, new[] { InvSlotType.OuterClothes }),
                    "Could not equip the original hazmat suit.");
                SpawnChargedSuit("hazmatsuit2".ToIdentifier(), 40);
            }
            Item rod = SpawnItem(SpentRodId, -45, airlock);
            Until(() => rod.GetRootInventoryOwner() == worker, 15, "The ocean disposal job did not pick up the rod.");
            if (ordinary != null)
            {
                Check(worker.HasEquippedItem(ordinary, InvSlotType.OuterClothes),
                    "The indoor pickup discarded the more protective suit.");
            }
            Until(() => !rod.Removed && rod.ParentInventory == null && rod.CurrentHull == null &&
                Vector2.DistanceSquared(rod.WorldPosition, exit.WorldPosition) < 300 * 300,
                45, "The worker did not release the rod into the ocean through the chosen airlock.");
            Check(worker.CurrentHull?.Submarine == outpost, "The worker left the outpost to dispose of the rod.");
            Until(() => exit.ConnectedDoor.IsFullyClosed, 5, "The worker left the outer hatch open.");
        }
        finally
        {
            foreach (var entry in deconstructors) { entry.Item.Condition = entry.Condition; }
            airlock.WaterVolume = originalWater;
        }

        Item SpawnChargedSuit(Identifier id, float offset)
        {
            Item suit = SpawnItem(id, offset, airlock);
            if (!suit.OwnInventory.AllItems.Any())
            {
                Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["oxygentank".ToIdentifier()],
                    suit.OwnInventory, spawnIfInventoryFull: false);
                Entity.Spawner.Update(createNetworkEvents: false);
            }
            return suit;
        }
    }

    private static Vector2 RoomCenter(Hull compartment) =>
        new(compartment.WorldPosition.X, compartment.WorldRect.Y - compartment.WorldRect.Height + 65);

    private Character SpawnCharacter(string job, float offset, bool player = false, Hull? compartment = null)
    {
        compartment ??= room;
        Vector2 position = RoomCenter(compartment) + new Vector2(offset, 0);
        var info = new CharacterInfo("human".ToIdentifier(), name: "Scenario " + job,
            jobOrJobPrefab: JobPrefab.Get(job.ToIdentifier()));
        var npc = Character.Create(info, position, "era-scenario",
            isRemotePlayer: player, hasAi: !player, spawnInitialItems: false);
        npc.TeamID = player || compartment.Submarine != outpost ? CharacterTeamType.Team1 : CharacterTeamType.FriendlyNPC;
        npc.TeleportTo(position);
        npc.Enabled = true;
        characters.Add(npc);
        Advance(Step);
        Check(npc.CurrentHull == compartment, $"Could not place {job} into the scenario room.");
        Check(npc.IsPlayer == player, $"The game assigned an unexpected player flag to {job}.");
        return npc;
    }

    private Item SpawnItem(Identifier identifier, float offset, Hull? compartment = null)
    {
        compartment ??= room;
        Check(ItemPrefab.Prefabs.TryGet(identifier, out var prefab), $"Missing item prefab {identifier}.");
        Item? result = null;
        Entity.Spawner.AddItemToSpawnQueue(prefab!, RoomCenter(compartment) + new Vector2(offset, 0),
            onSpawned: item => result = item);
        Entity.Spawner.Update(createNetworkEvents: false);
        Check(result != null, $"Could not spawn {identifier}.");
        items.Add(result!);
        Advance(Step);
        Check(result!.CurrentHull == compartment, $"Could not place {identifier} into the scenario room.");
        return result;
    }

    private Item SpawnRod(float offset)
    {
        Item rod = SpawnItem(RodId, offset);
        rod.AddTag(Active);
        return rod;
    }

    private void RemoveEmergencyGear()
    {
        foreach (Item item in Item.ItemList.Where(item => item.Submarine == outpost &&
            (item.Prefab.Identifier == CrateId || item.Prefab.Identifier == TongsId ||
             item.Prefab.Identifier == SuitId || item.Prefab.Identifier == "hazmatsuit2".ToIdentifier())).ToArray())
        {
            item.Remove();
        }
    }

    private static bool HasArrestOrder(Character guard, Character carrier) =>
        ((HumanAIController)guard.AIController).ObjectiveManager.Objectives.OfType<AIObjectiveCombat>()
            .Any(goal => goal.Enemy == carrier && goal.Mode == AIObjectiveCombat.CombatMode.Arrest && !goal.Abandon);

    private void Advance(float seconds) => Until(() => false, seconds, failure: null);

    private void Until(Func<bool> condition, float seconds, string? failure, Action? beforeStep = null)
    {
        for (int frame = 0; frame < Math.Ceiling(seconds / Step); frame++)
        {
            if (condition()) { return; }
            beforeStep?.Invoke();
            foreach (Character npc in Character.CharacterList.Where(npc =>
                npc.CurrentHull?.Submarine == outpost && !characters.Contains(npc)).ToArray())
            {
                npc.Remove();
            }
            AdvanceFrame();
        }
        if (failure != null) { Check(condition(), failure); }
    }

    // Crew drills use the same simulation clock without the single-case NPC cleanup.
    private void AdvanceFrame()
    {
        Timing.TotalTime += Step;
        Timing.TotalTimeUnpaused += Step;
        GameMain.GameScreen.Update(Step);
        Entity.Spawner.Update(createNetworkEvents: false);
        CoroutineManager.Update(paused: false, Step);
        foreach (var hook in postUpdate) { hook(Step); }
    }

    private static void Check(bool condition, string failure)
    {
        if (!condition) { throw new InvalidOperationException(failure); }
    }
}
