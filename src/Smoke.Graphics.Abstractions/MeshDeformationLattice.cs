using Smoke.Extensions;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>
/// Compact 3×2×4 (24-node) volumetric Free-Form Deformation (FFD) lattice in mesh-local coordinates.
/// Supports zero-allocation trilinear displacement, exact analytic Jacobian normal/tangent transforms,
/// and 16-bit fixed-point quantization (144 bytes) for compact serialization.
/// </summary>
public struct MeshDeformationLattice
{
    public const int NodesX = 3;
    public const int NodesY = 2;
    public const int NodesZ = 4;
    public const int NodeCount = NodesX * NodesY * NodesZ;
    public const int QuantizedShortCount = NodeCount * 3;
    public const float MaxQuantizedMeters = 2f;
    public const float QuantizeScale = 16384f;

    [InlineArray(NodeCount)]
    public struct NodeBuffer
    {
        private Vector3 _first;
    }

    public Vector3 HalfSize;
    public NodeBuffer Displacements;
    private byte _active;

    public bool IsActive
    {
        readonly get => _active != 0;
        set => _active = value ? (byte)1 : (byte)0;
    }

    public static int NodeIndex(int ix, int iy, int iz) => (iz * NodesY + iy) * NodesX + ix;

    public static Vector3 NodeRestNormalized(int ix, int iy, int iz)
    {
        var nx = ix * (2f / (NodesX - 1)) - 1f;
        var ny = iy * (2f / (NodesY - 1)) - 1f;
        var nz = iz * (2f / (NodesZ - 1)) - 1f;
        return new Vector3(nx, ny, nz);
    }

    public void RefreshActive()
    {
        for (var i = 0; i < NodeCount; i++)
        {
            if (Displacements[i].LengthSquared() > 1e-8f)
            {
                _active = 1;
                return;
            }
        }
        _active = 0;
    }

    public void Clear()
    {
        for (var i = 0; i < NodeCount; i++)
            Displacements[i] = Vector3.Zero;
        _active = 0;
    }

    /// <summary>
    /// Evaluates trilinear displacement and exact analytic Jacobian normal/tangent deformation at <paramref name="localPosition"/>.
    /// </summary>
    public readonly void Evaluate(
        Vector3 localPosition,
        Vector3 localNormal,
        Vector3 localTangent,
        out Vector3 displacedPosition,
        out Vector3 displacedNormal,
        out Vector3 displacedTangent)
    {
        if (_active == 0 || HalfSize.X <= 1e-5f || HalfSize.Y <= 1e-5f || HalfSize.Z <= 1e-5f)
        {
            displacedPosition = localPosition;
            displacedNormal = localNormal;
            displacedTangent = localTangent;
            return;
        }

        var sx = Math.Clamp(localPosition.X / HalfSize.X, -1f, 1f);
        var sy = Math.Clamp(localPosition.Y / HalfSize.Y, -1f, 1f);
        var sz = Math.Clamp(localPosition.Z / HalfSize.Z, -1f, 1f);

        var u = (sx + 1f) * (0.5f * (NodesX - 1));
        var v = (sy + 1f) * (0.5f * (NodesY - 1));
        var w = (sz + 1f) * (0.5f * (NodesZ - 1));

        var ix = Math.Min((int)MathF.Floor(u), NodesX - 2);
        var iy = Math.Min((int)MathF.Floor(v), NodesY - 2);
        var iz = Math.Min((int)MathF.Floor(w), NodesZ - 2);

        var fx = u - ix;
        var fy = v - iy;
        var fz = w - iz;

        var c000 = Displacements[NodeIndex(ix, iy, iz)];
        var c100 = Displacements[NodeIndex(ix + 1, iy, iz)];
        var c010 = Displacements[NodeIndex(ix, iy + 1, iz)];
        var c110 = Displacements[NodeIndex(ix + 1, iy + 1, iz)];
        var c001 = Displacements[NodeIndex(ix, iy, iz + 1)];
        var c101 = Displacements[NodeIndex(ix + 1, iy, iz + 1)];
        var c011 = Displacements[NodeIndex(ix, iy + 1, iz + 1)];
        var c111 = Displacements[NodeIndex(ix + 1, iy + 1, iz + 1)];

        var d00 = Vector3.Lerp(c000, c100, fx);
        var d10 = Vector3.Lerp(c010, c110, fx);
        var d01 = Vector3.Lerp(c001, c101, fx);
        var d11 = Vector3.Lerp(c011, c111, fx);
        var d0 = Vector3.Lerp(d00, d10, fy);
        var d1 = Vector3.Lerp(d01, d11, fy);
        var displacement = Vector3.Lerp(d0, d1, fz);

        var ux0 = Vector3.Lerp(c100 - c000, c110 - c010, fy);
        var ux1 = Vector3.Lerp(c101 - c001, c111 - c011, fy);
        var dDdx = Vector3.Lerp(ux0, ux1, fz) * ((NodesX - 1) / (2f * HalfSize.X));
        var dDdy = Vector3.Lerp(d10 - d00, d11 - d01, fz) * ((NodesY - 1) / (2f * HalfSize.Y));
        var dDdz = (d1 - d0) * ((NodesZ - 1) / (2f * HalfSize.Z));

        var col0 = Vector3.UnitX + dDdx;
        var col1 = Vector3.UnitY + dDdy;
        var col2 = Vector3.UnitZ + dDdz;

        var cof0 = Vector3.Cross(col1, col2);
        var cof1 = Vector3.Cross(col2, col0);
        var cof2 = Vector3.Cross(col0, col1);

        var n = cof0 * localNormal.X + cof1 * localNormal.Y + cof2 * localNormal.Z;
        var t = col0 * localTangent.X + col1 * localTangent.Y + col2 * localTangent.Z;

        displacedPosition = localPosition + displacement;
        displacedNormal = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : localNormal;
        displacedTangent = t.LengthSquared() > 1e-12f ? Vector3.Normalize(t) : localTangent;
    }

    /// <summary>Writes the 24 node displacements into <paramref name="destination"/> (72 Int16 values = 144 bytes).</summary>
    public readonly void WriteQuantizedInt16(Span<short> destination)
    {
        if (destination.Length < QuantizedShortCount)
            throw new ArgumentOutOfRangeException(nameof(destination), $"Requires at least {QuantizedShortCount} Int16 slots.");

        for (var i = 0; i < NodeCount; i++)
        {
            var d = Displacements[i];
            var baseIndex = i * 3;
            destination[baseIndex] = QuantizeScalar(d.X);
            destination[baseIndex + 1] = QuantizeScalar(d.Y);
            destination[baseIndex + 2] = QuantizeScalar(d.Z);
        }
    }

    /// <summary>Reconstructs a lattice from 72 quantized Int16 values and <paramref name="halfSize"/>.</summary>
    public static MeshDeformationLattice ReadQuantizedInt16(Vector3 halfSize, ReadOnlySpan<short> source)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(halfSize.X);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(halfSize.Y);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(halfSize.Z);
        if (source.Length < QuantizedShortCount)
            throw new ArgumentOutOfRangeException(nameof(source), $"Requires at least {QuantizedShortCount} Int16 slots.");

        var lattice = new MeshDeformationLattice { HalfSize = halfSize };
        for (var i = 0; i < NodeCount; i++)
        {
            var baseIndex = i * 3;
            lattice.Displacements[i] = new Vector3(
                source[baseIndex] * (1f / QuantizeScale),
                source[baseIndex + 1] * (1f / QuantizeScale),
                source[baseIndex + 2] * (1f / QuantizeScale));
        }
        lattice.RefreshActive();
        return lattice;
    }

    private static short QuantizeScalar(float meters)
    {
        var clamped = Math.Clamp(meters, -MaxQuantizedMeters, MaxQuantizedMeters);
        var scaled = MathF.Round(clamped * QuantizeScale);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }
}
