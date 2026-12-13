using Barotrauma;

namespace EnhancedReactorAI;

// Reaching a native GoTo radius does not guarantee access to the inventory.
internal sealed class PickupTravel : AIObjectiveGoTo
{
    internal PickupTravel(ISpatialEntity target, Character npc, AIObjectiveManager manager, bool closer)
        : base(target, npc, manager, getDivingGearIfNeeded: false)
    {
        IgnoreIfTargetDead = false;
        AllowGoingOutside = false;
        SpeakIfFails = false;
        if (closer) { CloseEnough = 20; }
    }
}
