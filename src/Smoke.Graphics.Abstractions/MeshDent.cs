using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Mesh-local deformation. The displacement cap also bounds the maximum falloff gradient.</summary>
public readonly record struct MeshDent(Vector3 Center, Vector3 Inward, float Radius, float Depth)
{
    public const float MaximumDepth = 0.12f;

    public float ClampedDepth => Math.Clamp(Depth, 0f, MathF.Min(MaximumDepth, MathF.Max(0f, Radius) * 0.25f));

    public Vector3 Displace(Vector3 position)
    {
        var depth = ClampedDepth;
        if (depth <= 0f || Inward.LengthSquared() <= 1e-6f)
            return position;
        var fraction = Math.Clamp(1f - Vector3.Distance(position, Center) / Radius, 0f, 1f);
        var weight = fraction * fraction * (3f - 2f * fraction);
        return position + Vector3.Normalize(Inward) * (depth * weight);
    }
}
