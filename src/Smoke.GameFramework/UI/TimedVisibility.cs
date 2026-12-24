namespace Smoke.UI;

/// <summary>Tracks a transient UI element and its fade near expiration.</summary>
public struct TimedVisibility
{
    public float RemainingSeconds { get; private set; }
    public readonly bool IsVisible => RemainingSeconds > 0f;

    public void Show(float durationSeconds) => RemainingSeconds = durationSeconds;

    public void Step(float deltaSeconds) => RemainingSeconds = Advance(RemainingSeconds, deltaSeconds);

    public static float Advance(float remaining, float deltaSeconds) =>
        remaining > 0f ? MathF.Max(0f, remaining - deltaSeconds) : remaining;

    public readonly float Opacity(float fadeSeconds) =>
        fadeSeconds > 0f ? Math.Clamp(RemainingSeconds / fadeSeconds, 0f, 1f) : 0f;
}
