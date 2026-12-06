using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class MovementProgress
{
    private const double StallSeconds = 5;
    private double? lastProgress;
    private Vector2 lastPosition;
    private object? lastPath;
    private int lastNode;

    internal bool IsStalled(Character npc, bool active, double now)
    {
        if (!active)
        {
            lastProgress = null;
            return false;
        }
        var path = (npc.AIController as HumanAIController)?.PathSteering.CurrentPath;
        int node = path?.CurrentIndex ?? 0;
        // Local coordinates exclude movement of the submarine itself.
        if (lastProgress == null || Vector2.DistanceSquared(npc.Position, lastPosition) >= 40 * 40 ||
            path != null && ReferenceEquals(path, lastPath) && node > lastNode)
        {
            lastProgress = now;
            lastPosition = npc.Position;
        }
        lastPath = path;
        lastNode = node;
        return now - lastProgress >= StallSeconds;
    }
}
