using Barotrauma;

namespace EnhancedReactorAI;

internal static class ResponseEligibility
{
    internal static bool CanWork(Character npc) => !npc.Removed && !npc.IsDead && !npc.IsIncapacitated &&
        !npc.IsHandcuffed && !npc.CharacterHealth.IsParalyzed && npc.CanMove && npc.Stun <= 0;
}
