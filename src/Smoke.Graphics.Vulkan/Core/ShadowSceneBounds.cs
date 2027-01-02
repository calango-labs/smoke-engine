using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Graphics.Vulkan;

/// <summary>World bounds that directional shadows cover. They grow with the visible instances and never shrink on their own.</summary>
internal struct ShadowSceneBounds(Vector3 min, Vector3 max)
{
    /// <summary>Instances beyond this distance from the origin, such as one that fell out of the world, do not stretch the shadow depth range.</summary>
    public const float MaxCoordinate = 50_000f;

    public Vector3 Min { get; private set; } = min;
    public Vector3 Max { get; private set; } = max;

    public void Include(in ViewFrustum.TransformedBox box)
    {
        box.GetAxisAlignedBounds(out var center, out var extent);
        var min = center - extent;
        var max = center + extent;
        if (Vector3.Min(Min, min) == Min && Vector3.Max(Max, max) == Max)
            return;
        if (Vector3.Max(Vector3.Abs(min), Vector3.Abs(max)) is not { X: <= MaxCoordinate, Y: <= MaxCoordinate, Z: <= MaxCoordinate })
            return;
        Min = Vector3.Min(Min, min);
        Max = Vector3.Max(Max, max);
    }
}
