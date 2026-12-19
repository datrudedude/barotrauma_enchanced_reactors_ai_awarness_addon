using System;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedReactorAI;

// ER's reactor activation sets two tags, lights the rod and inserts the hidden
// item that drives OnContaining. A tag alone creates a false alarm with no dose.
internal static class ManualRod
{
    internal static void Activate(Item rod, Action<Item> register)
    {
        const string effect = "effect_active_fuelrod_er";
        if (rod.OwnInventory is not { } contents || rod.GetComponent<LightComponent>() is not { } light)
        {
            throw new InvalidOperationException("The uranium rod has no ER emitter slot or light.");
        }
        var id = effect.ToIdentifier();
        if (!contents.AllItems.Any(item => item.Prefab.Identifier == id))
        {
            var spawner = Entity.Spawner ?? throw new InvalidOperationException("The round spawner is unavailable.");
            // ER removes a loose effect on the first update. Spawn it directly in the rod.
            spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs[id], contents, spawnIfInventoryFull: false);
            spawner.Update(createNetworkEvents: false);
            register(contents.AllItems.FirstOrDefault(item => item.Prefab.Identifier == id)
                ?? throw new InvalidOperationException("Could not install the ER radiation emitter."));
        }
        rod.AddTag("activefuelrod".ToIdentifier());
        rod.AddTag("provocative".ToIdentifier());
        light.IsOn = true;
    }
}
