using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Hosting;

public static class PrimitiveMeshBuilder
{
    /// <summary>A white unit box centered on the origin, with flat face normals.</summary>
    public static MeshData CreateBox()
    {
        var vertices = new MeshVertex[24];
        var indices = new uint[36];
        for (var face = 0; face < 6; face++)
        {
            var normal = new Vector3(face / 2 == 0 ? 1 : 0, face / 2 == 1 ? 1 : 0, face / 2 == 2 ? 1 : 0) * (face % 2 == 0 ? 1f : -1f);
            var u = face / 2 == 1 ? Vector3.UnitX : Vector3.UnitY;
            var v = Vector3.Cross(normal, u);
            for (var corner = 0; corner < 4; corner++)
            {
                var p = (normal + u * (corner is 1 or 2 ? 1f : -1f) + v * (corner >= 2 ? 1f : -1f)) * 0.5f;
                vertices[face * 4 + corner] = new MeshVertex(p.X, p.Y, p.Z, 1, 1, 1, normal.X, normal.Y, normal.Z);
            }
            uint first = (uint)face * 4;
            uint[] quad = [first, first + 1, first + 2, first, first + 2, first + 3];
            quad.CopyTo(indices, face * 6);
        }
        return new MeshData("Unit box", vertices, indices);
    }

    /// <summary>A white UV sphere of diameter 1 centered on the origin, with outward unit normals.</summary>
    public static MeshData CreateSphere(int slices = 24, int stacks = 16)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slices, 3);
        ArgumentOutOfRangeException.ThrowIfLessThan(stacks, 2);

        int stride = slices + 1;
        var vertices = new MeshVertex[(stacks + 1) * stride];
        var indices = new uint[stacks * slices * 6];
        const float radius = 0.5f;

        for (int stack = 0; stack <= stacks; stack++)
        {
            float v = (float)stack / stacks;
            float theta = v * MathF.PI;
            float sinTheta = MathF.Sin(theta);
            float cosTheta = MathF.Cos(theta);

            for (int slice = 0; slice <= slices; slice++)
            {
                float u = (float)slice / slices;
                float phi = u * (MathF.PI * 2f);
                float nx = sinTheta * MathF.Cos(phi);
                float ny = cosTheta;
                float nz = sinTheta * MathF.Sin(phi);
                vertices[stack * stride + slice] = new MeshVertex(
                    nx * radius, ny * radius, nz * radius,
                    1, 1, 1,
                    nx, ny, nz,
                    u, v);
            }
        }

        int index = 0;
        for (int stack = 0; stack < stacks; stack++)
        {
            for (int slice = 0; slice < slices; slice++)
            {
                uint a = (uint)(stack * stride + slice);
                uint b = a + 1;
                uint d = (uint)((stack + 1) * stride + slice);
                uint c = d + 1;
                indices[index++] = a;
                indices[index++] = b;
                indices[index++] = c;
                indices[index++] = a;
                indices[index++] = c;
                indices[index++] = d;
            }
        }

        return new MeshData("Unit sphere", vertices, indices);
    }
}
