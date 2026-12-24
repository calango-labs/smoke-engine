using System.Numerics;

namespace Smoke.UI;

/// <summary>Positions four slots in top, right, bottom, left order.</summary>
public static class DirectionalSlots
{
    public static Vector2 Origin(Vector2 topLeft, Vector2 step, int slot) => slot switch
    {
        0 => topLeft + new Vector2(step.X, 0f),
        1 => topLeft + new Vector2(step.X * 2f, step.Y),
        2 => topLeft + new Vector2(step.X, step.Y * 2f),
        3 => topLeft + new Vector2(0f, step.Y),
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };
}
