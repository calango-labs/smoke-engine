using System.Numerics;

namespace Smoke.AI;

/// <summary>Parameters for deterministic 3D ring/sector approach position selection around a target.</summary>
public readonly record struct ApproachRingQuery(
    Vector3 TargetPosition,
    float MinDistanceMeters,
    float MaxDistanceMeters,
    float AgentClearanceMeters,
    Vector3 PreferredDirection = default,
    float HalfSectorRadians = MathF.PI,
    int RadialBands = 2,
    int AngularSamples = 12,
    Vector3? PreviousPosition = null,
    float ContinuityBonus = 0.25f);

/// <summary>
/// Consumer callback validating and optionally projecting a candidate approach position (e.g., onto a navmesh,
/// verifying reachability or line-of-sight) and returning a game-defined preference score (higher is better).
/// </summary>
public delegate bool ApproachCandidateValidator(
    Vector3 candidatePosition,
    out Vector3 projectedPosition,
    out float score);

/// <summary>Tests whether two planned approaches overlap near a common destination and selects spaced approach positions.</summary>
public static class ApproachReservation
{
    public static bool Overlaps(Vector3 first, Vector3 second, float clearance)
    {
        var x = first.X - second.X;
        var z = first.Z - second.Z;
        return x * x + z * z < clearance * clearance;
    }

    /// <summary>
    /// Deterministically selects a spaced 3D approach position around <see cref="ApproachRingQuery.TargetPosition"/>,
    /// avoiding <paramref name="reservedPositions"/> within <see cref="ApproachRingQuery.AgentClearanceMeters"/>
    /// and delegating navmesh projection, line-of-sight, and custom scoring to <paramref name="validator"/>.
    /// Zero heap allocations.
    /// </summary>
    public static bool TrySelectPosition(
        in ApproachRingQuery query,
        Vector3 agentPosition,
        ReadOnlySpan<Vector3> reservedPositions,
        out Vector3 selectedPosition,
        ApproachCandidateValidator? validator = null)
    {
        selectedPosition = default;
        if (!IsFinite(query.TargetPosition) || !IsFinite(agentPosition) ||
            !IsFinite(query.PreferredDirection) ||
            !float.IsFinite(query.MinDistanceMeters) || query.MinDistanceMeters < 0f ||
            !float.IsFinite(query.MaxDistanceMeters) || query.MaxDistanceMeters < query.MinDistanceMeters ||
            !float.IsFinite(query.AgentClearanceMeters) || query.AgentClearanceMeters < 0f ||
            !float.IsFinite(query.HalfSectorRadians) || query.HalfSectorRadians < 0f ||
            !float.IsFinite(query.ContinuityBonus))
        {
            return false;
        }

        var bands = Math.Clamp(query.RadialBands, 1, 4);
        var angularCount = Math.Clamp(query.AngularSamples, 1, 32);
        var halfSector = Math.Clamp(query.HalfSectorRadians, 0f, MathF.PI);

        // Determine base horizontal angle from PreferredDirection, or from target -> agent if zero.
        var prefXZ = new Vector2(query.PreferredDirection.X, query.PreferredDirection.Z);
        if (prefXZ.LengthSquared() < 1e-8f)
            prefXZ = new Vector2(agentPosition.X - query.TargetPosition.X, agentPosition.Z - query.TargetPosition.Z);
        var baseAngle = prefXZ.LengthSquared() >= 1e-8f ? MathF.Atan2(prefXZ.Y, prefXZ.X) : 0f;

        var hasBest = false;
        var bestScore = float.NegativeInfinity;
        var bestPos = Vector3.Zero;

        for (var b = 0; b < bands; b++)
        {
            var radius = bands == 1
                ? (query.MinDistanceMeters + query.MaxDistanceMeters) * 0.5f
                : query.MinDistanceMeters + (query.MaxDistanceMeters - query.MinDistanceMeters) * (b / (float)(bands - 1));

            for (var a = 0; a < angularCount; a++)
            {
                float offsetAngle;
                if (halfSector >= MathF.PI - 1e-4f)
                {
                    // Full 360 ring: alternate + and - around baseAngle for deterministic symmetry.
                    var step = (2f * MathF.PI) / angularCount;
                    var ringIndex = (a + 1) / 2;
                    var sign = (a & 1) == 0 ? 1f : -1f;
                    offsetAngle = a == 0 ? 0f : sign * ringIndex * step;
                }
                else if (angularCount == 1)
                {
                    offsetAngle = 0f;
                }
                else
                {
                    var t = a / (float)(angularCount - 1);
                    offsetAngle = -halfSector + 2f * halfSector * t;
                }

                var angle = baseAngle + offsetAngle;
                var candidate = new Vector3(
                    query.TargetPosition.X + MathF.Cos(angle) * radius,
                    query.TargetPosition.Y,
                    query.TargetPosition.Z + MathF.Sin(angle) * radius);

                var projected = candidate;
                var score = 0f;
                if (validator is not null)
                {
                    if (!validator(candidate, out projected, out score) || !IsFinite(projected) || !float.IsFinite(score))
                        continue;

                    // Re-enforce planar ring distance bounds after consumer projection.
                    var dx = projected.X - query.TargetPosition.X;
                    var dz = projected.Z - query.TargetPosition.Z;
                    var planarDistSq = dx * dx + dz * dz;
                    var minBound = MathF.Max(0f, query.MinDistanceMeters - 1e-3f);
                    var maxBound = query.MaxDistanceMeters + 1e-3f;
                    if (!float.IsFinite(planarDistSq) ||
                        planarDistSq < minBound * minBound ||
                        planarDistSq > maxBound * maxBound)
                    {
                        continue;
                    }
                }
                else
                {
                    // Default geometric score prefers closer distance to agent (minimizes travel) with deterministic ties.
                    score = -Vector3.Distance(agentPosition, projected);
                }

                if (OverlapsAny(projected, reservedPositions, query.AgentClearanceMeters))
                    continue;

                if (query.PreviousPosition is Vector3 prev && IsFinite(prev) && query.ContinuityBonus > 0f)
                {
                    var prevDist = Vector3.Distance(projected, prev);
                    var continuity = MathF.Max(0f, 1f - prevDist / MathF.Max(0.5f, query.AgentClearanceMeters * 2f));
                    score += continuity * query.ContinuityBonus;
                }

                if (!hasBest || score > bestScore + 1e-5f)
                {
                    hasBest = true;
                    bestScore = score;
                    bestPos = projected;
                }
            }
        }

        if (!hasBest)
            return false;

        selectedPosition = bestPos;
        return true;
    }

    private static bool OverlapsAny(Vector3 position, ReadOnlySpan<Vector3> reserved, float clearance)
    {
        if (clearance <= 0f)
            return false;

        for (var i = 0; i < reserved.Length; i++)
        {
            if (Overlaps(position, reserved[i], clearance))
                return true;
        }
        return false;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
