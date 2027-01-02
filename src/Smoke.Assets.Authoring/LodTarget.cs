namespace Smoke.Assets;

/// <summary>Requests one level of detail.</summary>
/// <param name="ScreenSize">The level is drawn below this size, in (0, 1]: the diameter of the mesh as a fraction of the view height.</param>
/// <param name="TriangleRatio">The share of the full triangle count to aim for, in (0, 1).</param>
public readonly record struct LodTarget(float ScreenSize, float TriangleRatio);