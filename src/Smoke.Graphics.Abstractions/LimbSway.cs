namespace Smoke.Graphics.Abstractions;

/// <summary>
/// The per-vertex number that lets <c>viewport.vert</c> sway each limb of a plant on its own: 64 + 32 * flex (0..60) + limb (0..31).
/// Flex grows from the trunk to the twigs. Every vertex of a limb, its twigs and its leaves shares the limb number.
/// </summary>
/// <remarks>
/// Solid meshes multiply the tangent handedness by the code. Foliage cards, whose tangent w is the wind weight, keep it in tangent z.
/// Codes start above the magnitudes that octahedral impostors store in tangent w and stay exact in half precision.
/// </remarks>
public static class LimbSway
{
    public const float MinimumCode = 64f;
    public const float MaximumCode = MinimumCode + 32f * 60f + 31f;

    /// <summary>The farthest <c>limbOffset</c> in <c>viewport.vert</c> moves a vertex at full wind, in metres.</summary>
    public const float Reach = 0.8f;

    public static bool IsValidCode(float code) => code is >= MinimumCode and <= MaximumCode && code == MathF.Floor(code);

    /// <summary>Whether a solid mesh stores a sway code in this tangent handedness.</summary>
    public static bool IsCoded(float handedness) => MathF.Abs(handedness) >= MinimumCode;

    /// <summary>Whether the vertex sways with a limb, as part of a solid mesh or of a foliage card.</summary>
    public static bool IsCoded(in MeshVertex vertex) =>
        IsCoded(vertex.TW) || (vertex.TW is > -1.5f and < -0.04f && vertex.TZ >= MinimumCode);
}
