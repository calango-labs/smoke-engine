namespace Smoke.Graphics.Abstractions;

/// <summary>Finds a conservative near cutoff for instanced foliage cards using the viewport foliage vertex shader.</summary>
public static class FoliageFadeDrawDistance
{
    // Allow for CPU/GPU rounding in world-eye reconstruction and distance at kilometre-scale scene coordinates.
    private const float DistanceMargin = 0.25f;

    /// <summary>
    /// Retains the caller's far cutoff. Apply this range only to color-only instances in a world-space viewport camera.
    /// </summary>
    public static MeshDistanceRange ForInstancedCards(MeshData mesh, float maximum)
    {
        var fallback = new MeshDistanceRange(0f, maximum);
        var near = maximum;
        var vertices = mesh.Vertices.Span;
        var indices = mesh.Indices.Span;
        foreach (var primitive in mesh.Primitives.Span)
        {
            var end = primitive.FirstIndex + primitive.IndexCount;
            for (var i = primitive.FirstIndex; i < end; i += 3)
            {
                ref readonly var a = ref vertices[(int)indices[(int)i]];
                ref readonly var b = ref vertices[(int)indices[(int)i + 1]];
                ref readonly var c = ref vertices[(int)indices[(int)i + 2]];
                if (!HasNearFade(in a) || !HasNearFade(in b) || !HasNearFade(in c))
                    return fallback;

                // Below the authored near fade, all three vertices start wind evaluation at the instance origin.
                // Two equal wind weights give identical final clip positions regardless of wind or transform.
                if (a.TW != b.TW && a.TW != c.TW && b.TW != c.TW)
                    return fallback;

                near = MathF.Min(near, MathF.Min(a.TY, MathF.Min(b.TY, c.TY)));
            }
        }

        return near < maximum ? new MeshDistanceRange(MathF.Max(0f, near - DistanceMargin), maximum) : fallback;
    }

    // This subset of the viewport shader's foliageFadeCoded predicate guarantees dot(tangent.xyz, tangent.xyz) > 4.
    // The encoded near fade is a lower bound on the randomized grow-start distance in both color paths.
    private static bool HasNearFade(in MeshVertex vertex)
    {
        // Oversized distances can round both smoothstep edges to the same float, which GLSL leaves undefined.
        var latestGrowStart = vertex.TY + 2.4f;
        return vertex.TX > 2f && vertex.TY > 0f && vertex.TW <= -0.05f && latestGrowStart + 0.6f > latestGrowStart;
    }
}
