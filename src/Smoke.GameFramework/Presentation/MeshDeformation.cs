using Smoke.Extensions;
using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Presentation;

/// <summary>Per-node displacement limit in meters, response scale and vertical lift per horizontal meter.</summary>
public readonly record struct DeformationResponse(float MaxDisplacement, float Compliance, float Lift = 0f);

public static class MeshDeformation
{
    public static void ApplyImpact(
        ref MeshDeformationLattice lattice,
        Vector3 localPoint,
        Vector3 localInward,
        Vector3 halfSize,
        float displacementMeters,
        ReadOnlySpan<DeformationResponse> responses,
        float radiusNormalized = 1.25f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(localPoint);
        ArgumentOutOfRangeException.ThrowIfNotFinite(localInward);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(halfSize.X);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(halfSize.Y);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(halfSize.Z);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(displacementMeters);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(radiusNormalized);

        if (responses.Length != MeshDeformationLattice.NodeCount)
            throw new ArgumentException("Expected one response per lattice node.", nameof(responses));
        if (displacementMeters <= 0f || localInward.LengthSquared() <= 1e-8f)
            return;

        var inward = Vector3.Normalize(localInward);
        var normalizedPoint = new Vector3(
            localPoint.X / halfSize.X,
            localPoint.Y / halfSize.Y,
            localPoint.Z / halfSize.Z);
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
                    var index = MeshDeformationLattice.NodeIndex(ix, iy, iz);
                    var response = responses[index];
                    var maxCrush = response.MaxDisplacement;
                    var delta = inward * (displacementMeters * falloff * response.Compliance);
                    delta.Y += MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z) * response.Lift;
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
                        var maxCrush = responses[index].MaxDisplacement;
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
