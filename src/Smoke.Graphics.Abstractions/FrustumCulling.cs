using Smoke.Mathematics;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Allocation-free SIMD batch frustum culling entry points over contiguous Structure-of-Arrays (SoA) bounds.
/// </summary>
public static class FrustumCulling
{
    public static int CullBoundingSpheresSimd(
        in ViewFrustum frustum,
        ReadOnlySpan<float> centerX,
        ReadOnlySpan<float> centerY,
        ReadOnlySpan<float> centerZ,
        ReadOnlySpan<float> radius,
        Span<byte> visible) =>
        frustum.IntersectsSpheres(centerX, centerY, centerZ, radius, visible);

    public static int CullAxisAlignedBoxesSimd(
        in ViewFrustum frustum,
        ReadOnlySpan<float> centerX,
        ReadOnlySpan<float> centerY,
        ReadOnlySpan<float> centerZ,
        ReadOnlySpan<float> extentX,
        ReadOnlySpan<float> extentY,
        ReadOnlySpan<float> extentZ,
        Span<byte> visible) =>
        frustum.IntersectsAxisAlignedBoxes(centerX, centerY, centerZ, extentX, extentY, extentZ, visible);
}
