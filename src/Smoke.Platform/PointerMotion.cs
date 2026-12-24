namespace Smoke.Platform;

/// <summary>Platform-neutral relative state for a tracked desktop pointer.</summary>
public static class PointerMotion
{
    public static bool IsCancellation(in InputEvent input) =>
        input.Kind == InputEventKind.Focus && !input.IsDown ||
        input.Kind == InputEventKind.MousePosition && (input.X == float.MinValue || input.Y == float.MinValue);
}
