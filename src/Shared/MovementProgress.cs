using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class MovementProgress
{
    private const double StallSeconds = 5;
    private double? lastProgress;
    private readonly Dictionary<WayPoint, float> bestByNode = new();
    private float bestWithoutNode = float.PositiveInfinity;
    private object? lastPath;
    private int lastNode;

    internal bool IsStalled(Character npc, ISpatialEntity target, bool active, double now)
    {
        if (!active)
        {
            lastProgress = null;
            bestByNode.Clear();
            bestWithoutNode = float.PositiveInfinity;
            lastPath = null;
            return false;
        }
        var path = (npc.AIController as HumanAIController)?.PathSteering.CurrentPath;
        int index = path?.CurrentIndex ?? 0;
        var node = path?.CurrentNode;
        float distance = Vector2.Distance(npc.WorldPosition, node?.WorldPosition ?? target.WorldPosition);
        lastProgress ??= now;
        if (node != null)
        {
            if (!bestByNode.TryGetValue(node, out float best))
            {
                bestByNode[node] = distance;
                if (ReferenceEquals(path, lastPath) && index > lastNode) { lastProgress = now; }
            }
            else if (distance <= best - 40)
            {
                bestByNode[node] = distance;
                lastProgress = now;
            }
        }
        else if (distance <= bestWithoutNode - 40)
        {
            bestWithoutNode = distance;
            lastProgress = now;
        }
        lastPath = path;
        lastNode = index;
        return now - lastProgress >= StallSeconds;
    }
}
