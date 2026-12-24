using Smoke.Physics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>A swept parabolic flight. Advance on the simulation clock or use a copy to predict the impact.</summary>
public struct ProjectileFlight(Vector3 origin, Vector3 velocity, float gravity,
    float duration, float groundY, float elapsed = 0f)
{
    public const float PredictionStepSeconds = 1f / 60f;
    public readonly Vector3 Origin = origin;
    public readonly Vector3 InitialVelocity = velocity;
    public readonly float Gravity = gravity;
    public readonly float Duration = duration;
    public readonly float GroundY = groundY;
    public float Elapsed { get; private set; } = elapsed;
    public readonly Vector3 Position => Sample(Elapsed);
    public readonly bool IsInFlight => float.IsFinite(Duration) && Elapsed >= 0f && Elapsed < Duration;

    public readonly Vector3 Sample(float seconds) => ParabolicArc.Sample(Origin, InitialVelocity, seconds, Gravity);

    /// <summary>Returns true once, on the step that contacts a collider or reaches the flight limit.</summary>
    public bool Step(float seconds, IRaycastSource? world, CharacterController? thrower, CollisionLayer mask,
        out Vector3 impact)
    {
        impact = default;
        if (!IsInFlight || !float.IsFinite(seconds) || seconds <= 0f)
            return false;

        var start = Position;
        var next = MathF.Min(Elapsed + seconds, Duration);
        if (next <= Elapsed)
            return false;
        Elapsed = next;
        var end = Position;
        var delta = end - start;
        var distance = delta.Length();
        if (world is not null && distance > 1e-4f && world.Raycast(start, delta, distance, mask, thrower, out var hit))
        {
            Elapsed = Duration;
            impact = hit.Position;
            return true;
        }
        if (IsInFlight)
            return false;

        if (end.Y <= GroundY + 1e-3f)
            end.Y = GroundY;
        impact = end;
        return true;
    }

    public readonly Vector3 PredictImpact(IRaycastSource? world, CharacterController? thrower, CollisionLayer mask)
    {
        var flight = this;
        while (flight.IsInFlight && flight.Elapsed + PredictionStepSeconds > flight.Elapsed)
        {
            if (flight.Step(PredictionStepSeconds, world, thrower, mask, out var impact))
                return impact;
        }
        return flight.Position;
    }
}
