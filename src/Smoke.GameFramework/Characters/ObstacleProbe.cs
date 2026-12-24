using Smoke.Physics;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>Static geometry probes shared by traversal controllers.</summary>
public static class ObstacleProbe
{
    internal const float MinObstacleHeightMeters = 0.38f;
    internal const float MaxObstacleHeightMeters = 2.95f;
    internal const float MinTopSurfaceNormalY = 0.65f;
    internal const float MaxWallFaceNormalY = 0.45f;

    public static bool TryProbeObstacleFront(
        IRaycastSource physics, Vector3 feet, Vector3 fwd3, float maxDistance, out PhysicsRayHit hit)
    {
        if (physics.Raycast(new Vector3(feet.X, feet.Y + 1.15f, feet.Z), fwd3,
                maxDistance, CollisionLayer.WorldStatic, out hit) && hit.Normal.Y < MaxWallFaceNormalY)
            return true;

        if (physics.Raycast(new Vector3(feet.X, feet.Y + 0.55f, feet.Z), fwd3,
                maxDistance, CollisionLayer.WorldStatic, out hit) && hit.Normal.Y < MaxWallFaceNormalY)
            return true;

        return physics.Raycast(new Vector3(feet.X, feet.Y + 0.39f, feet.Z), fwd3,
                   maxDistance, CollisionLayer.WorldStatic, out hit) && hit.Normal.Y < MaxWallFaceNormalY;
    }

    public static bool TryFindObstacleTop(
        IRaycastSource physics, Vector3 feet, Vector2 fwdXZ, Vector3 fwd3, float maxForwardDist, Vector3 frontHitPos,
        out PhysicsRayHit topHit, out Vector2 topProbeXZ)
    {
        // Probe medium/low ledges from 1.90 m first so low ceilings above climbable ledges still trigger headroom rejection.
        var lowProbeY = feet.Y + 1.90f;
        if (TryProbeTopAtHeight(physics, feet.Y, lowProbeY, 1.75f, fwdXZ, frontHitPos, 0.35f, out topHit, out topProbeXZ) ||
            TryProbeTopAtHeight(physics, feet.Y, lowProbeY, 1.75f, fwdXZ, frontHitPos, 0.08f, out topHit, out topProbeXZ))
        {
            return true;
        }

        // Fall back to tall continuous walls (up to MaxObstacleHeightMeters, e.g. 2.7 m compound walls).
        var highProbeY = feet.Y + MaxObstacleHeightMeters + 0.35f;
        var highRayLength = MaxObstacleHeightMeters + 0.25f;
        if (!(TryProbeTopAtHeight(physics, feet.Y, highProbeY, highRayLength, fwdXZ, frontHitPos, 0.28f, out topHit, out topProbeXZ) ||
              TryProbeTopAtHeight(physics, feet.Y, highProbeY, highRayLength, fwdXZ, frontHitPos, 0.08f, out topHit, out topProbeXZ)))
            return false;

        // Require a solid vertical wall face beneath the upper surface so an overhang/ceiling above an open gap is never mistaken for a tall wall.
        var topY = topHit.Position.Y;
        return physics.Raycast(new Vector3(feet.X, feet.Y + 1.70f, feet.Z), fwd3,
                   maxForwardDist, CollisionLayer.WorldStatic, out var midHit) &&
               midHit.Normal.Y < MaxWallFaceNormalY &&
               physics.Raycast(new Vector3(feet.X, topY - 0.30f, feet.Z), fwd3,
                   maxForwardDist, CollisionLayer.WorldStatic, out var upperHit) &&
               upperHit.Normal.Y < MaxWallFaceNormalY;
    }

    private static bool TryProbeTopAtHeight(
        IRaycastSource physics, float feetY, float probeY, float rayLength,
        Vector2 fwdXZ, Vector3 frontHitPos, float insetMeters,
        out PhysicsRayHit topHit, out Vector2 topProbeXZ)
    {
        topProbeXZ = new Vector2(frontHitPos.X, frontHitPos.Z) + fwdXZ * insetMeters;
        return physics.Raycast(new Vector3(topProbeXZ.X, probeY, topProbeXZ.Y), -Vector3.UnitY,
                   rayLength, CollisionLayer.WorldStatic, out topHit) &&
               topHit.Position.Y < probeY - 0.02f &&
               topHit.Normal.Y >= MinTopSurfaceNormalY &&
               topHit.Position.Y - feetY >= MinObstacleHeightMeters;
    }

    public static bool TryFindVaultLanding(
        IRaycastSource physics, Vector3 feet, Vector2 fwdXZ, Vector3 fwd3, Vector3 frontHitPos, float topY,
        float requiredClearance, out float landingGroundY, out Vector2 landingXZ)
    {
        landingGroundY = 0f;
        landingXZ = default;

        Span<float> distances = [1.15f, 1.50f];
        for (var i = 0; i < distances.Length; i++)
        {
            var dist = distances[i];
            var candidateXZ = new Vector2(frontHitPos.X, frontHitPos.Z) + fwdXZ * dist;
            var sweepStart = new Vector3(frontHitPos.X - fwdXZ.X * 0.10f, topY + 0.35f, frontHitPos.Z - fwdXZ.Y * 0.10f);
            if (physics.Raycast(sweepStart, fwd3, dist + 0.25f, CollisionLayer.WorldStatic, out _))
                continue;

            var downRayLength = topY - feet.Y + 1.85f;
            if (!physics.Raycast(new Vector3(candidateXZ.X, topY + 0.50f, candidateXZ.Y), -Vector3.UnitY,
                    downRayLength, CollisionLayer.WorldStatic, out var farHit))
                continue;

            if (farHit.Normal.Y < MinTopSurfaceNormalY ||
                farHit.Position.Y > topY - 0.20f ||
                MathF.Abs(farHit.Position.Y - feet.Y) > 1.60f)
                continue;

            if (requiredClearance > 0f)
            {
                var nearLanding = candidateXZ - fwdXZ * requiredClearance;
                if (physics.Raycast(new Vector3(nearLanding.X, topY + 0.25f, nearLanding.Y), -Vector3.UnitY,
                        0.35f, CollisionLayer.WorldStatic, out _))
                    continue;
            }

            landingGroundY = farHit.Position.Y;
            landingXZ = candidateXZ;
            return true;
        }

        return false;
    }
}
