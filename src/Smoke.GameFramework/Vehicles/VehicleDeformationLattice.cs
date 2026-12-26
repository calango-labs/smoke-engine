using Smoke.Presentation;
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
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(severity);
        MeshDeformation.ApplyImpact(ref lattice, localPoint, localInward, halfSize,
            MathF.Min(severity * 0.34f, OuterCrumpleMaxCrushMeters), Responses, radiusNormalized);
    }

    private static readonly DeformationResponse[] Responses = CreateResponses();

    private static DeformationResponse[] CreateResponses()
    {
        var responses = new DeformationResponse[MeshDeformationLattice.NodeCount];
        for (var z = 0; z < MeshDeformationLattice.NodesZ; z++)
        for (var y = 0; y < MeshDeformationLattice.NodesY; y++)
        for (var x = 0; x < MeshDeformationLattice.NodesX; x++)
        {
            GetNodeLimits(x, y, z, out var maxCrush, out var compliance);
            responses[MeshDeformationLattice.NodeIndex(x, y, z)] = new(maxCrush, compliance,
                y == 1 && z is 0 or 3 ? 0.22f : 0f);
        }
        return responses;
    }
}
