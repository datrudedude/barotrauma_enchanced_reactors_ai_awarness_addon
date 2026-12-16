#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class ManualScenario
{
    internal enum SourceKind { Item, Character, Area }
    internal sealed record Settings(string Name, bool Gear = true, SourceKind Source = SourceKind.Item, bool SpawnNpcs = true);
    internal const string StartUsage = "start rod-floor [gear|none] [spawn-npcs|no-npcs] | " +
        "start rod-carry [spawn-npcs|no-npcs] | start geiger <item|character|area> [spawn-npcs|no-npcs]";

    private static readonly InvSlotType[] Hands = { InvSlotType.LeftHand, InvSlotType.RightHand };
    private static readonly Identifier Contamination = "contaminated".ToIdentifier();
    private static readonly Identifier Handcuffs = "handcuffs".ToIdentifier();
    private readonly List<Character> characters = new();
    private readonly List<Item> items = new();
    private readonly List<Source> sources = new();
    private readonly Participant[] participants;
    private readonly Reputation? reputation;
    private readonly float initialReputation;
    private readonly HashSet<Item> initialCuffs;
    internal Item? FloorRod { get; private set; }

    internal Settings Options { get; }
    internal Character Player { get; }
    internal Hull Room { get; }

    internal ManualScenario(Settings options, Character player, Hull room)
    {
        Options = options;
        Player = player;
        Room = room;
        participants = Character.CharacterList.Where(character => !character.Removed && !character.IsDead &&
                character.CurrentHull?.Submarine is { } sub && (sub == room.Submarine || sub == Submarine.MainSub))
            .Append(player).Distinct().Select(character => new Participant(character, character.IsCriminal)).ToArray();
        reputation = GameMain.GameSession?.Campaign?.Map?.CurrentLocation?.Reputation;
        initialReputation = reputation?.Value ?? 0;
        initialCuffs = player.Inventory.AllItems.Where(item => item.Prefab.Identifier == Handcuffs).ToHashSet();
    }

    internal static Settings Parse(string[] args)
    {
        bool? spawnNpcs = args.LastOrDefault() switch
        {
            "spawn-npcs" => true,
            "no-npcs" => false,
            _ => null
        };
        if (spawnNpcs.HasValue) { args = args[..^1]; }
        Settings settings = args switch
        {
            ["rod-floor"] or ["rod-floor", "gear"] => new("rod-floor"),
            ["rod-floor", "none"] => new("rod-floor", Gear: false),
            ["rod-carry"] => new("rod-carry", SpawnNpcs: false),
            ["geiger", var kind] => new("geiger", Source: ParseSource(kind)),
            _ => throw new ArgumentException($"Use {StartUsage}.")
        };
        return spawnNpcs.HasValue ? settings with { SpawnNpcs = spawnNpcs.Value } : settings;
    }

    internal static SourceKind ParseSource(string value) => value switch
    {
        "item" => SourceKind.Item,
        "character" => SourceKind.Character,
        "area" => SourceKind.Area,
        _ => throw new ArgumentException("Choose an item, character, or area source.")
    };

    internal void Build()
    {
        switch (Options.Name)
        {
            case "rod-floor":
                if (Options.Gear && Room.WorldRect.Width < 450)
                {
                    throw new InvalidOperationException("Choose a wider room for rod-floor gear so the crate and rod can start apart.");
                }
                FloorRod = SpawnRod(Room, "emptyfuelrod", Options.Gear ? 185 : 0);
                if (Options.SpawnNpcs)
                {
                    SpawnNpc(Room, "engineer", "ERA Engineer", -85);
                    SpawnNpc(Room, "assistant", "ERA Civilian", 70);
                }
                if (Options.Gear)
                {
                    SpawnSuit(Room, -185);
                    SpawnItem(Room, "fuelrodtongs", -110);
                    SpawnItem(Room, "fuelrodcrate", -145);
                }
                if (FloorRod.ParentInventory != null)
                {
                    throw new InvalidOperationException("The test rod was spawned inside an inventory.");
                }
                break;
            case "rod-carry":
                EquipRod();
                if (Options.SpawnNpcs)
                {
                    SpawnNpc(Room, "assistant", "ERA Witness", -45);
                    if (Room.Submarine.Info.IsOutpost)
                    {
                        SpawnNpc(Room, "securityofficer", "ERA Guard", 70);
                    }
                }
                break;
            case "geiger":
                var counter = SpawnItem(Room, "geigercounter", 0);
                Equip(counter, InvSlotType.Any);
                var panel = counter.GetComponentByName("CustomInterface".ToIdentifier()) ??
                    throw new InvalidOperationException("The Geiger counter switch is unavailable.");
                panel.SerializableProperties["elementstates".ToIdentifier()].SetValue(panel, "True");
                if (Options.SpawnNpcs) { SpawnNpc(Room, "assistant", "ERA Witness", -45); }
                AddSource(Options.Source, Room);
                break;
        }
    }

    private void EquipRod()
    {
        var clothing = Player.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes);
        if (clothing != null && !OutpostEquipment.IsUsableSuit(clothing))
        {
            throw new InvalidOperationException("Free the outer clothing slot or equip a charged Enhanced Reactors hazmat suit.");
        }
        if (Hands.Any(slot => Player.Inventory.GetItemInLimbSlot(slot) != null))
        {
            throw new InvalidOperationException("Free both hands before starting the rod-carry scene.");
        }
        if (clothing == null) { Equip(SpawnSuit(Room, 0), InvSlotType.OuterClothes); }
        var tongs = SpawnItem(Room, "fuelrodtongs", 0);
        string uranium = ExposedRod.UsesVanillaRodIds ? "fuelrod" :
            ItemPrefab.Prefabs.Find(p => p.Tags.Contains("fuelrod".ToIdentifier()) &&
                p.Tags.Contains("fuelroditem".ToIdentifier()))?.Identifier.Value ??
            throw new InvalidOperationException("Missing Enhanced Reactors uranium rod.");
        if (tongs.OwnInventory?.TryPutItem(SpawnRod(Room, uranium, 0), user: null) != true)
        {
            throw new InvalidOperationException("The active rod could not be placed in the tongs.");
        }
        Equip(tongs, Hands);
    }

    internal string AddSource(SourceKind kind, Hull room)
    {
        int id = sources.Count + 1;
        Entity entity = kind switch
        {
            SourceKind.Item => SpawnItem(room, "radioactivewaste", 55),
            SourceKind.Area => SpawnItem(room, "effect_trigger_radiation_high", 55),
            SourceKind.Character => SpawnContaminatedNpc(room, id),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var source = new Source(id, kind, entity);
        sources.Add(source);
        return source.Describe();
    }

    private Character SpawnContaminatedNpc(Hull room, int id)
    {
        if (!AfflictionPrefab.Prefabs.TryGet(Contamination, out var contamination))
        {
            throw new InvalidOperationException("Enhanced Reactors contamination is unavailable.");
        }
        var npc = SpawnNpc(room, "assistant", $"ERA Source {id}", 65);
        npc.CharacterHealth.ApplyAffliction(null, contamination.Instantiate(45));
        return npc;
    }

    internal IEnumerable<string> DescribeSources() => sources.Select(source => source.Describe());

    internal string StopSources(string selection)
    {
        if (selection == "all")
        {
            int count = sources.Count(source => source.Stop());
            return $"Stopped {count} test sources.";
        }
        if (!int.TryParse(selection, out int id) || id < 1 || id > sources.Count)
        {
            throw new ArgumentException("Unknown source ID. Use erai_test sources to list IDs.");
        }
        return sources[id - 1].Stop() ? $"Stopped source {id}." : $"Source {id} was already stopped or removed.";
    }

    internal void RemoveObjects()
    {
        // Remove the contained equipment before its holder or container.
        for (int index = items.Count - 1; index >= 0; index--)
        {
            if (!items[index].Removed) { items[index].Remove(); }
        }
        foreach (var npc in characters)
        {
            if (!npc.Removed) { npc.Remove(); }
        }
    }

    internal bool RestoreParticipants()
    {
        reputation?.SetReputation(initialReputation);
        bool restored = true;
        foreach (var participant in participants)
        {
            var npc = participant.Character;
            if (npc.Removed)
            {
                restored = false;
                continue;
            }
            if (npc.IsDead) { npc.Revive(); }
            if (npc.IsDead)
            {
                restored = false;
                continue;
            }
            npc.IsCriminal = participant.WasCriminal;
            // ER can turn radiation sickness into ordinary burns and other afflictions.
            npc.CharacterHealth.RemoveAllAfflictions();
            if (npc == Player)
            {
                foreach (var cuffs in npc.Inventory.AllItems.Where(item =>
                    item.Prefab.Identifier == Handcuffs && !initialCuffs.Contains(item) && npc.HasEquippedItem(item)).ToArray())
                {
                    cuffs.Drop(npc);
                }
                Character.Controlled = npc;
            }
        }
        return restored;
    }

    internal static bool IsUsableRoom(Hull room) => !room.Removed && room.OxygenPercentage > 35 &&
        room.WaterPercentage < 50 && room.LethalPressure <= 0 && room.FireSources.Count == 0;

    internal static Vector2 Position(Hull room, float offset = 0)
    {
        float margin = Math.Max(0, room.WorldRect.Width / 2f - 35);
        return new Vector2(room.WorldPosition.X + Math.Clamp(offset, -margin, margin),
            room.WorldRect.Y - room.WorldRect.Height + Math.Min(65, room.WorldRect.Height / 2f));
    }

    private Item SpawnRod(Hull room, string identifier, float offset)
    {
        var rod = SpawnItem(room, identifier, offset);
        rod.AddTag("activefuelrod".ToIdentifier());
        return rod;
    }

    private Item SpawnSuit(Hull room, float offset)
    {
        var suit = SpawnItem(room, "hazmatsuit1", offset);
        if (!OutpostEquipment.IsUsableSuit(suit))
        {
            var tank = SpawnItem(room, "oxygentank", offset);
            if (suit.OwnInventory?.TryPutItem(tank, user: null) != true)
            {
                throw new InvalidOperationException("Could not fill the hazmat suit with oxygen.");
            }
        }
        return suit;
    }

    private Item SpawnItem(Hull room, string identifier, float offset)
    {
        if (!ItemPrefab.Prefabs.TryGet(identifier.ToIdentifier(), out var prefab))
        {
            throw new InvalidOperationException($"Missing item prefab {identifier}.");
        }
        var spawner = Entity.Spawner ?? throw new InvalidOperationException("The round spawner is unavailable.");
        Item? spawned = null;
        spawner.AddItemToSpawnQueue(prefab, Position(room, offset), onSpawned: item =>
        {
            items.Add(item);
            spawned = item;
        });
        spawner.Update(createNetworkEvents: false);
        return spawned ?? throw new InvalidOperationException($"Could not spawn {identifier}.");
    }

    private Character SpawnNpc(Hull room, string job, string name, float offset)
    {
        var info = new CharacterInfo("human".ToIdentifier(), name: name, jobOrJobPrefab: JobPrefab.Get(job.ToIdentifier()));
        var position = Position(room, offset);
        var npc = Character.Create(info, position, "era-manual-scenario", spawnInitialItems: false);
        characters.Add(npc);
        npc.TeamID = room.Submarine.Info.IsOutpost ? CharacterTeamType.FriendlyNPC : Player.TeamID;
        npc.TeleportTo(position);
        npc.Enabled = true;
        return npc;
    }

    private void Equip(Item item, params InvSlotType[] slots)
    {
        if (!Player.Inventory.TryPutItem(item, Player, slots))
        {
            throw new InvalidOperationException($"Make room for {item.Name} in the requested inventory slot.");
        }
    }

    private sealed record Participant(Character Character, bool WasCriminal);

    private sealed class Source(int id, SourceKind kind, Entity entity)
    {
        private bool stopped;

        internal string Describe()
        {
            var room = entity.Removed ? null : RadiationSources.Locate(entity).Room;
            bool active = !stopped && !entity.Removed && entity is not Character { IsDead: true };
            return $"#{id} {kind.ToString().ToLowerInvariant()} in {room?.DisplayName.Value ?? "no compartment"}, " +
                (active ? "active" : "stopped");
        }

        internal bool Stop()
        {
            if (stopped || entity.Removed) { return false; }
            stopped = true;
            if (entity is Character npc && !npc.IsDead) { npc.CharacterHealth.ReduceAfflictionOnAllLimbs(Contamination, 1000); }
            else { entity.Remove(); }
            return true;
        }
    }
}
#endif
