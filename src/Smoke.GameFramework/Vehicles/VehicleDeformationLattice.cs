using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Vehicles;

/// <summary>
/// Accumulates plastic impacts into a 24-node volumetric vehicle lattice while enforcing a structural safety cage
/// (outer crumple zones absorb up to 0.42 m; engine core and rocker sills 0.20 m; occupant cabin cage 0.08 m).
/// </summary>
public static class VehicleDeformationLattice
{
    public const float OuterCrumpleMaxCrushMeters = 0.42f;
    public const float FrontLowerApronMaxCrushMeters = 0.34f;
    public const float EngineAndSillMaxCrushMeters = 0.20f;
    public const float CabinSafetyCageMaxCrushMeters = 0.08f;

    public static void GetNodeLimits(int ix, int iy, int iz, out float maxCrushMeters, out float stiffness)
    {
        if (iz is 0 or 3)
        {
            if (ix == 1 && iy == 0 && iz == 0)
            {
                maxCrushMeters = FrontLowerApronMaxCrushMeters;
                stiffness = 0.85f;
                return;
            }
            maxCrushMeters = OuterCrumpleMaxCrushMeters;
            stiffness = 1f;
            return;
        }

        if (iy == 1 || ix == 1)
        {
            maxCrushMeters = CabinSafetyCageMaxCrushMeters;
            stiffness = 0.35f;
            return;
        }

        maxCrushMeters = EngineAndSillMaxCrushMeters;
        stiffness = 0.65f;
    }

    public static void ApplyImpact(
        ref MeshDeformationLattice lattice,
        Vector3 localPoint,
        Vector3 localInward,
        Vector3 halfSize,
        float severity,
        float radiusNormalized = 1.25f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(localPoint);
        ArgumentOutOfRangeException.ThrowIfNotFinite(localInward);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(halfSize.X);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(halfSize.Y);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(halfSize.Z);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(severity);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radiusNormalized);

        if (severity <= 0f || localInward.LengthSquared() <= 1e-8f)
            return;

        var inward = Vector3.Normalize(localInward);
        var normalizedPoint = new Vector3(
            localPoint.X / halfSize.X,
            localPoint.Y / halfSize.Y,
            localPoint.Z / halfSize.Z);
        var baseDisplacement = MathF.Min(severity * 0.34f, OuterCrumpleMaxCrushMeters);
        var anyActive = lattice.IsActive;

        lattice.HalfSize = halfSize;
        for (var iz = 0; iz < MeshDeformationLattice.NodesZ; iz++)
        {
            for (var iy = 0; iy < MeshDeformationLattice.NodesY; iy++)
            {
                for (var ix = 0; ix < MeshDeformationLattice.NodesX; ix++)
                {
                    var deltaRest = MeshDeformationLattice.NodeRestNormalized(ix, iy, iz) - normalizedPoint;
                    // Y has 2 lattice layers (-1, +1) vs 3 in X and 4 in Z; scale dy by 0.5 so mid-height hits engage both Y layers cleanly.
                    deltaRest.Y *= 0.5f;
                    var dist = deltaRest.Length();
                    var t = Math.Clamp(dist / radiusNormalized, 0f, 1f);
                    if (t >= 1f)
                        continue;

                    var falloff = 1f - t * t * (3f - 2f * t);
                    GetNodeLimits(ix, iy, iz, out var maxCrush, out var stiffness);
                    var delta = inward * (baseDisplacement * falloff * stiffness);
                    if (iy == 1 && iz is 0 or 3)
                    {
                        var horizontalLen = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
                        delta.Y += horizontalLen * 0.22f;
                    }
                    var index = MeshDeformationLattice.NodeIndex(ix, iy, iz);
                    var next = lattice.Displacements[index] + delta;
                    var lenSq = next.LengthSquared();
                    if (lenSq > maxCrush * maxCrush)
                        next *= maxCrush / MathF.Sqrt(lenSq);
                    lattice.Displacements[index] = next;
                    if (next.LengthSquared() > 1e-8f)
                        anyActive = true;
                }
            }
        }
        if (anyActive)
        {
            Span<Vector3> scratch = stackalloc Vector3[MeshDeformationLattice.NodeCount];
            for (var i = 0; i < MeshDeformationLattice.NodeCount; i++)
                scratch[i] = lattice.Displacements[i];

            anyActive = false;
            for (var iz = 0; iz < MeshDeformationLattice.NodesZ; iz++)
            {
                for (var iy = 0; iy < MeshDeformationLattice.NodesY; iy++)
                {
                    for (var ix = 0; ix < MeshDeformationLattice.NodesX; ix++)
                    {
                        var neighborSum = Vector3.Zero;
                        var neighborCount = 0;
                        if (ix > 0) { neighborSum += scratch[MeshDeformationLattice.NodeIndex(ix - 1, iy, iz)]; neighborCount++; }
                        if (ix + 1 < MeshDeformationLattice.NodesX) { neighborSum += scratch[MeshDeformationLattice.NodeIndex(ix + 1, iy, iz)]; neighborCount++; }
                        if (iy > 0) { neighborSum += scratch[MeshDeformationLattice.NodeIndex(ix, iy - 1, iz)]; neighborCount++; }
                        if (iy + 1 < MeshDeformationLattice.NodesY) { neighborSum += scratch[MeshDeformationLattice.NodeIndex(ix, iy + 1, iz)]; neighborCount++; }
                        if (iz > 0) { neighborSum += scratch[MeshDeformationLattice.NodeIndex(ix, iy, iz - 1)]; neighborCount++; }
                        if (iz + 1 < MeshDeformationLattice.NodesZ) { neighborSum += scratch[MeshDeformationLattice.NodeIndex(ix, iy, iz + 1)]; neighborCount++; }

                        var index = MeshDeformationLattice.NodeIndex(ix, iy, iz);
                        var next = neighborCount > 0
                            ? Vector3.Lerp(scratch[index], neighborSum / neighborCount, 0.16f)
                            : scratch[index];
                        GetNodeLimits(ix, iy, iz, out var maxCrush, out _);
                        var lenSq = next.LengthSquared();
                        if (lenSq > maxCrush * maxCrush)
                            next *= maxCrush / MathF.Sqrt(lenSq);
                        lattice.Displacements[index] = next;
                        if (next.LengthSquared() > 1e-8f)
                            anyActive = true;
                    }
                }
            }
        }
        lattice.IsActive = anyActive;
    }

    public static void Repair(ref MeshDeformationLattice lattice, float recoveryFraction01)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(recoveryFraction01);
        if (!lattice.IsActive || recoveryFraction01 <= 0f)
            return;

        var keep = Math.Clamp(1f - recoveryFraction01, 0f, 1f);
        var anyActive = false;
        for (var i = 0; i < MeshDeformationLattice.NodeCount; i++)
        {
            var next = keep <= 1e-4f ? Vector3.Zero : lattice.Displacements[i] * keep;
            if (next.LengthSquared() <= 1e-8f)
                next = Vector3.Zero;
            else
                anyActive = true;
            lattice.Displacements[i] = next;
        }
        lattice.IsActive = anyActive;
    }
}
