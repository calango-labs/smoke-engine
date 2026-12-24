using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Signed 8-bit octahedral normal projection/reconstruction helpers mapping unit 3D normals onto 2 bytes (<c>VK_FORMAT_R8G8_SNORM</c>).
/// </summary>
public static class OctahedralNormal
{
    public static (sbyte X, sbyte Y) Encode(Vector3 normal)
    {
        var lenSq = normal.LengthSquared();
        var n = lenSq >= 1e-12f ? normal / MathF.Sqrt(lenSq) : Vector3.UnitY;

        var invL1 = 1f / (MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z));
        var ox = n.X * invL1;
        var oy = n.Y * invL1;

        if (n.Z < 0f)
        {
            var foldedX = (1f - MathF.Abs(oy)) * (ox >= 0f ? 1f : -1f);
            var foldedY = (1f - MathF.Abs(ox)) * (oy >= 0f ? 1f : -1f);
            ox = foldedX;
            oy = foldedY;
        }

        var sx = (sbyte)Math.Clamp((int)MathF.Round(ox * 127f), -127, 127);
        var sy = (sbyte)Math.Clamp((int)MathF.Round(oy * 127f), -127, 127);
        return (sx, sy);
    }

    public static Vector3 Decode(sbyte x, sbyte y)
    {
        var ex = Math.Clamp(x / 127f, -1f, 1f);
        var ey = Math.Clamp(y / 127f, -1f, 1f);
        var nz = 1f - MathF.Abs(ex) - MathF.Abs(ey);
        if (nz < 0f)
        {
            var nx = (1f - MathF.Abs(ey)) * (ex >= 0f ? 1f : -1f);
            var ny = (1f - MathF.Abs(ex)) * (ey >= 0f ? 1f : -1f);
            return Vector3.Normalize(new Vector3(nx, ny, nz));
        }

        return Vector3.Normalize(new Vector3(ex, ey, nz));
    }
}

/// <summary>
/// Compact 32-byte GPU vertex layout (<c>46.7%</c> smaller than <see cref="MeshVertex"/>):
/// full-precision position, RGBA8 vertex color, 2-byte signed octahedral normal, and FP16 (<see cref="Half"/>) UVs and tangents.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
public readonly struct CompressedMeshVertex
{
    public const int StrideBytes = 32;

    public readonly float X;
    public readonly float Y;
    public readonly float Z;
    public readonly byte R;
    public readonly byte G;
    public readonly byte B;
    public readonly byte A;
    public readonly sbyte OctNormalX;
    public readonly sbyte OctNormalY;
    public readonly ushort Reserved;
    public readonly Half U;
    public readonly Half V;
    public readonly Half TX;
    public readonly Half TY;
    public readonly Half TZ;
    public readonly Half TW;

    public CompressedMeshVertex(
        float x, float y, float z,
        byte r, byte g, byte b, byte a,
        sbyte octNormalX, sbyte octNormalY,
        Half u, Half v,
        Half tx, Half ty, Half tz, Half tw)
    {
        X = x; Y = y; Z = z;
        R = r; G = g; B = b; A = a;
        OctNormalX = octNormalX;
        OctNormalY = octNormalY;
        Reserved = 0;
        U = u; V = v;
        TX = tx; TY = ty; TZ = tz; TW = tw;
    }

    public static CompressedMeshVertex FromMeshVertex(in MeshVertex v)
    {
        var (nx, ny) = OctahedralNormal.Encode(new Vector3(v.NX, v.NY, v.NZ));
        return new CompressedMeshVertex(
            v.X, v.Y, v.Z,
            (byte)MathF.Round(Math.Clamp(v.R, 0f, 1f) * 255f),
            (byte)MathF.Round(Math.Clamp(v.G, 0f, 1f) * 255f),
            (byte)MathF.Round(Math.Clamp(v.B, 0f, 1f) * 255f),
            255,
            nx, ny,
            (Half)v.U, (Half)v.V,
            (Half)v.TX, (Half)v.TY, (Half)v.TZ, (Half)v.TW);
    }

    /// <summary>Packs uncompressed <see cref="MeshVertex"/> inputs into 32-byte GPU vertices with zero allocations.</summary>
    public static void Pack(ReadOnlySpan<MeshVertex> source, Span<CompressedMeshVertex> destination)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Length, source.Length);
        for (var i = 0; i < source.Length; i++)
            destination[i] = FromMeshVertex(in source[i]);
    }
}

/// <summary>
/// Compact 8-byte GPU skinning influence layout (<c>66.7%</c> smaller than <see cref="MeshSkinWeights"/>):
/// four 8-bit joint indices (matching <see cref="SkinnedMeshData.MaximumJoints"/> = 256) and four 8-bit UNORM weights
/// adjusted so their quantized sum equals 255.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public readonly struct CompressedSkinWeights
{
    public const int StrideBytes = 8;

    public readonly byte Joint0;
    public readonly byte Joint1;
    public readonly byte Joint2;
    public readonly byte Joint3;
    public readonly byte Weight0;
    public readonly byte Weight1;
    public readonly byte Weight2;
    public readonly byte Weight3;

    public CompressedSkinWeights(byte joint0, byte joint1, byte joint2, byte joint3,
        byte weight0, byte weight1, byte weight2, byte weight3)
    {
        Joint0 = joint0; Joint1 = joint1; Joint2 = joint2; Joint3 = joint3;
        Weight0 = weight0; Weight1 = weight1; Weight2 = weight2; Weight3 = weight3;
    }

    public static CompressedSkinWeights From(in MeshSkinWeights w)
    {
        var q0 = (int)MathF.Round(Math.Clamp(w.Weight0, 0f, 1f) * 255f);
        var q1 = (int)MathF.Round(Math.Clamp(w.Weight1, 0f, 1f) * 255f);
        var q2 = (int)MathF.Round(Math.Clamp(w.Weight2, 0f, 1f) * 255f);
        var q3 = (int)MathF.Round(Math.Clamp(w.Weight3, 0f, 1f) * 255f);
        var sum = q0 + q1 + q2 + q3;
        if (sum != 255)
        {
            var delta = 255 - sum;
            if (w.Weight0 >= w.Weight1 && w.Weight0 >= w.Weight2 && w.Weight0 >= w.Weight3)
                q0 = Math.Clamp(q0 + delta, 0, 255);
            else if (w.Weight1 >= w.Weight2 && w.Weight1 >= w.Weight3)
                q1 = Math.Clamp(q1 + delta, 0, 255);
            else if (w.Weight2 >= w.Weight3)
                q2 = Math.Clamp(q2 + delta, 0, 255);
            else
                q3 = Math.Clamp(q3 + delta, 0, 255);
        }

        return new CompressedSkinWeights(
            (byte)w.Joint0, (byte)w.Joint1, (byte)w.Joint2, (byte)w.Joint3,
            (byte)q0, (byte)q1, (byte)q2, (byte)q3);
    }

    public static void Pack(ReadOnlySpan<MeshSkinWeights> source, Span<CompressedSkinWeights> destination)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Length, source.Length);
        for (var i = 0; i < source.Length; i++)
            destination[i] = From(in source[i]);
    }
}
