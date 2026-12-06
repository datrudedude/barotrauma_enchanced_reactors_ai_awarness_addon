using System.Linq;
using Barotrauma;
#if SERVER
using System.Reflection;
using Barotrauma.Networking;
#endif

namespace EnhancedReactorAI;

internal static class GeigerCounter
{
    internal static readonly Identifier Id = "geigercounter".ToIdentifier();
    private static readonly Identifier Switch = "GreaterComponent".ToIdentifier();
    private static readonly Identifier TimeFrame = "timeframe".ToIdentifier();
    private static readonly Identifier Interface = "CustomInterface".ToIdentifier();
    private static readonly Identifier ElementStates = "elementstates".ToIdentifier();
#if SERVER
    private static MethodInfo? syncInterface;
#endif

    internal static bool IsCharged(Item item) => !item.Removed && item.Condition > 0 && item.Prefab.Identifier == Id;

    internal static bool IsSwitchedOn(Item counter) => counter.GetComponentByName(Switch) is { } component &&
        component.SerializableProperties.TryGetValue(TimeFrame, out var setting) && setting.GetValue(component) is 1f;

    internal static bool SetSwitch(Item counter, bool on)
    {
        if (counter.Removed || counter.GetComponentByName(Interface) is not { } panel ||
            !panel.SerializableProperties.TryGetValue(ElementStates, out var setting)) { return false; }
        if (IsSwitchedOn(counter) == on) { return true; }
        setting.SetValue(panel, on ? "True" : "False");
        // The ER toggle effects are contextual. A dropped counter can have no character for the effect.
        if (IsSwitchedOn(counter) != on && counter.GetComponentByName(Switch) is { } component &&
            component.SerializableProperties.TryGetValue(TimeFrame, out var state))
        {
            state.SetValue(component, on ? 1f : 0f);
        }
        if (IsSwitchedOn(counter) != on) { return false; }
#if SERVER
        if (GameMain.Server != null && panel is IServerSerializable)
        {
            // The native event requires the concrete component type, which is internal to Barotrauma.
            syncInterface ??= typeof(Item).GetMethods().Single(method => method.Name == "CreateServerEvent" &&
                method.IsGenericMethodDefinition && method.GetParameters().Length == 1).MakeGenericMethod(panel.GetType());
            syncInterface.Invoke(counter, new[] { panel });
        }
#endif
        return true;
    }

    internal static int FreeSlot(CharacterInventory inventory, ItemPrefab prefab) =>
        Enumerable.Range(0, inventory.Capacity).FirstOrDefault(index => inventory.SlotTypes[index] == InvSlotType.Any &&
            inventory.GetItemAt(index) == null && inventory.HowManyCanBePut(prefab, index, condition: null) > 0, -1);

    internal static bool IsSecurity(Character npc) => npc.IsSecurity || npc.HasJob("securityofficer");
}
