using Barotrauma;

namespace EnhancedReactorAI;

// Observe only trips owned by the addon. GoTo clears its path in OnAbandon.
internal abstract class ResponseTravel : AIObjectiveGoTo
{
    protected ResponseTravel(ISpatialEntity target, Character npc, AIObjectiveManager manager,
        bool repeat = false, float minimumCloseEnoughDistance = 0)
        : base(target, npc, manager, repeat, minimumCloseEnoughDistance: minimumCloseEnoughDistance)
    {
        AllowGoingOutside = false;
        SpeakIfFails = false;
    }

    protected override void OnAbandon()
    {
        DebugTelemetry.TravelAbandoned(this);
        base.OnAbandon();
    }

    private AIObjectiveFindDivingGear? observedGear;

    public override void Update(float deltaTime)
    {
        if (Diagnostics.Enabled && CurrentSubObjective is AIObjectiveFindDivingGear gear && gear != observedGear)
        {
            observedGear = gear;
            DebugTelemetry.ObserveDivingGear(this, gear);
        }
        base.Update(deltaTime);
    }
}

// Reaching a native GoTo radius does not guarantee access to the inventory.
internal sealed class PickupTravel : ResponseTravel
{
    internal PickupTravel(ISpatialEntity target, Character npc, AIObjectiveManager manager, bool closer)
        : base(target, npc, manager)
    {
        IgnoreIfTargetDead = false;
        if (closer) { CloseEnough = 20; }
    }
}
