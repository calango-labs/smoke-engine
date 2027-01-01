using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Navigation;

/// <summary>Snapshot of an agent participating in local horizontal crowd avoidance.</summary>
public readonly record struct AvoidanceAgent(Vector3 Position, Vector3 Velocity, float Radius, float MaxSpeed);

/// <summary>Tuning parameters for <see cref="LocalAvoidanceSolver"/>.</summary>
public readonly record struct AvoidanceSettings(
    float NeighborDistance,
    float TimeHorizon,
    float SeparationWeight,
    float VelocityObstacleWeight,
    float MaxAcceleration)
{
    public float VerticalSeparation { get; init; } = 2f;

    /// <summary>Default crowd avoidance tuning.</summary>
    public static AvoidanceSettings Default => new();

    /// <summary>Creates default crowd avoidance settings.</summary>
    public AvoidanceSettings()
        : this(NeighborDistance: 4f, TimeHorizon: 1.5f, SeparationWeight: 1.5f, VelocityObstacleWeight: 1.25f, MaxAcceleration: 12f)
    {
    }
}

/// <summary>
/// Zero-allocation, deterministic local crowd avoidance solver in the XZ plane combining
/// personal-space separation with time-horizon velocity-obstacle steering.
/// </summary>
public static class LocalAvoidanceSolver
{
    /// <summary>Computes an obstacle-avoiding velocity for <paramref name="self"/> while preserving <paramref name="preferredVelocity"/>.Y.</summary>
    public static Vector3 ComputeVelocity(
        in AvoidanceAgent self,
        Vector3 preferredVelocity,
        ReadOnlySpan<AvoidanceAgent> neighbors,
        in AvoidanceSettings settings,
        int selfIndex = -1)
    {
        ValidateAgent(in self);
        ArgumentOutOfRangeException.ThrowIfNotFinite(preferredVelocity);
        ValidateSettings(in settings);

        var prefXZ = new Vector2(preferredVelocity.X, preferredVelocity.Z);
        var prefSpeed = prefXZ.Length();
        if (prefSpeed > self.MaxSpeed && prefSpeed > 1e-6f)
            prefXZ *= self.MaxSpeed / prefSpeed;

        var selfPosXZ = new Vector2(self.Position.X, self.Position.Z);
        var avoidanceXZ = Vector2.Zero;

        for (var i = 0; i < neighbors.Length; i++)
        {
            if (i == selfIndex)
                continue;

            ref readonly var other = ref neighbors[i];
            ValidateAgent(in other);

            if (MathF.Abs(other.Position.Y - self.Position.Y) > settings.VerticalSeparation)
                continue;

            var combinedRadius = self.Radius + other.Radius;
            var maxRange = settings.NeighborDistance + combinedRadius;
            var relPos = new Vector2(other.Position.X, other.Position.Z) - selfPosXZ;
            var distSq = relPos.LengthSquared();
            if (distSq > maxRange * maxRange)
                continue;

            var dist = MathF.Sqrt(distSq);

            // 1. Personal-space separation when overlapping or within safety buffer.
            var comfortRadius = combinedRadius + 0.1f;
            if (dist < comfortRadius)
            {
                Vector2 pushDir;
                if (dist > 1e-5f)
                {
                    pushDir = -relPos / dist;
                }
                else
                {
                    var angle = (selfIndex >= 0 ? selfIndex : 0) * 2.3999632f;
                    var (sin, cos) = MathF.SinCos(angle);
                    pushDir = new Vector2(cos, sin);
                }

                var penetration = (comfortRadius - dist) / MathF.Max(0.1f, comfortRadius);
                avoidanceXZ += pushDir * (penetration * settings.SeparationWeight * MathF.Max(1f, self.MaxSpeed));
            }

            // 2. Reciprocal time-horizon velocity-obstacle steering.
            var otherVelXZ = new Vector2(other.Velocity.X, other.Velocity.Z);
            var relVel = prefXZ - otherVelXZ;
            var relVelSq = relVel.LengthSquared();
            if (relVelSq <= 1e-6f)
                continue;

            var closingDot = Vector2.Dot(relPos, relVel);
            if (closingDot <= 0f)
                continue;

            var tClosest = Math.Clamp(closingDot / relVelSq, 0f, settings.TimeHorizon);
            var closestOffset = relPos - relVel * tClosest;
            var closestDistSq = closestOffset.LengthSquared();
            if (closestDistSq >= combinedRadius * combinedRadius)
                continue;

            var closestDist = MathF.Sqrt(closestDistSq);
            var invRelSpeed = 1f / MathF.Sqrt(relVelSq);
            var rightPerp = new Vector2(relVel.Y, -relVel.X) * invRelSpeed;

            // Choose away-from-collision direction blended with right-hand tie-breaker when nearly head-on.
            Vector2 avoidDir;
            if (closestDist > 1e-4f)
            {
                var away = -closestOffset / closestDist;
                var crossMag = MathF.Abs(relPos.X * relVel.Y - relPos.Y * relVel.X) * invRelSpeed;
                var headOnBlend = crossMag < combinedRadius * 0.25f ? 0.65f : 0.2f;
                avoidDir = Vector2.Normalize(away + rightPerp * headOnBlend);
            }
            else
            {
                avoidDir = rightPerp;
            }

            var timeUrgency = 1f - (tClosest / settings.TimeHorizon) * 0.6f;
            var clearanceDeficit = (combinedRadius - closestDist) / MathF.Max(0.1f, combinedRadius);
            var strength = settings.VelocityObstacleWeight * (0.5f + clearanceDeficit) * timeUrgency * MathF.Max(1f, self.MaxSpeed);
            avoidanceXZ += avoidDir * strength;
        }

        var avoidMag = avoidanceXZ.Length();
        if (avoidMag > settings.MaxAcceleration)
            avoidanceXZ *= settings.MaxAcceleration / avoidMag;

        var resultXZ = prefXZ + avoidanceXZ;
        var resultSpeed = resultXZ.Length();
        if (resultSpeed > self.MaxSpeed && resultSpeed > 1e-6f)
            resultXZ *= self.MaxSpeed / resultSpeed;

        return new Vector3(resultXZ.X, preferredVelocity.Y, resultXZ.Y);
    }

    /// <summary>Computes avoidance velocities for a batch of agents without managed allocations.</summary>
    public static void ComputeBatch(
        ReadOnlySpan<AvoidanceAgent> agents,
        ReadOnlySpan<Vector3> preferredVelocities,
        Span<Vector3> outputVelocities,
        in AvoidanceSettings settings)
    {
        if (agents.Length != preferredVelocities.Length || agents.Length != outputVelocities.Length)
            throw new ArgumentException("Agents, preferredVelocities, and outputVelocities spans must have equal length.");

        ValidateSettings(in settings);
        for (var i = 0; i < agents.Length; i++)
            outputVelocities[i] = ComputeVelocity(in agents[i], preferredVelocities[i], agents, in settings, selfIndex: i);
    }

    private static void ValidateAgent(in AvoidanceAgent agent)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(agent.Position);
        ArgumentOutOfRangeException.ThrowIfNotFinite(agent.Velocity);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(agent.Radius);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(agent.MaxSpeed);
    }

    private static void ValidateSettings(in AvoidanceSettings settings)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(settings.NeighborDistance);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(settings.TimeHorizon);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(settings.SeparationWeight);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(settings.VelocityObstacleWeight);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(settings.MaxAcceleration);
        if (float.IsNaN(settings.VerticalSeparation) || settings.VerticalSeparation < 0f)
            throw new ArgumentOutOfRangeException(nameof(settings), settings.VerticalSeparation, "VerticalSeparation must be non-negative or positive infinity.");
    }
}
