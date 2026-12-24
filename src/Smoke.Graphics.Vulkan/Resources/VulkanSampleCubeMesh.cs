using Smoke.Graphics.Abstractions;

namespace Smoke.Graphics.Vulkan;

/// <summary>Procedural fallback colored cube geometry used before an application uploads scene meshes.</summary>
internal static class VulkanSampleCubeMesh
{
    public static readonly MeshVertex[] Vertices = CreateVertices();
    public static readonly uint[] Indices = CreateIndices();

    private static MeshVertex[] CreateVertices()
    {
        ReadOnlySpan<float> positions =
        [
            -1,-1, 1,  1,-1, 1,  1, 1, 1, -1, 1, 1,
             1,-1,-1, -1,-1,-1, -1, 1,-1,  1, 1,-1,
             1,-1, 1,  1,-1,-1,  1, 1,-1,  1, 1, 1,
            -1,-1,-1, -1,-1, 1, -1, 1, 1, -1, 1,-1,
            -1, 1, 1,  1, 1, 1,  1, 1,-1, -1, 1,-1,
            -1,-1,-1,  1,-1,-1,  1,-1, 1, -1,-1, 1
        ];
        ReadOnlySpan<float> colors =
        [
            0.92f,0.30f,0.22f, 0.40f,0.18f,0.16f,
            0.25f,0.62f,0.95f, 0.18f,0.34f,0.58f,
            0.42f,0.84f,0.55f, 0.25f,0.48f,0.31f
        ];
        ReadOnlySpan<float> normals =
        [
            0,0,1, 0,0,-1, 1,0,0, -1,0,0, 0,1,0, 0,-1,0
        ];
        var vertices = new MeshVertex[24];
        for (var face = 0; face < 6; face++)
        {
            var colorOffset = face * 3;
            for (var vertex = 0; vertex < 4; vertex++)
            {
                var positionOffset = (face * 4 + vertex) * 3;
                vertices[face * 4 + vertex] = new MeshVertex(
                    positions[positionOffset] * 0.72f,
                    positions[positionOffset + 1] * 0.72f,
                    positions[positionOffset + 2] * 0.72f,
                    colors[colorOffset], colors[colorOffset + 1], colors[colorOffset + 2],
                    normals[face * 3], normals[face * 3 + 1], normals[face * 3 + 2]);
            }
        }
        return vertices;
    }

    private static uint[] CreateIndices()
    {
        var indices = new uint[36];
        for (uint face = 0; face < 6; face++)
        {
            var vertex = face * 4;
            var index = face * 6;
            indices[index] = vertex;
            indices[index + 1] = vertex + 1;
            indices[index + 2] = vertex + 2;
            indices[index + 3] = vertex;
            indices[index + 4] = vertex + 2;
            indices[index + 5] = vertex + 3;
        }
        return indices;
    }
}
