using Smoke.Graphics.Abstractions;
using System.Numerics;

internal static class CourseMesh
{
    /// <summary>A gray box of one unit.</summary>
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
                vertices[face * 4 + corner] = new MeshVertex(p.X, p.Y, p.Z, 0.6f, 0.6f, 0.6f);
            }
            uint first = (uint)face * 4;
            uint[] quad = [first, first + 1, first + 2, first, first + 2, first + 3];
            quad.CopyTo(indices, face * 6);
        }
        return new MeshData("Flight course box", vertices, indices);
    }
}
