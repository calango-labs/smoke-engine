using Smoke.Graphics.Abstractions;
using Smoke.Physics;
using System.Buffers.Binary;
using System.Numerics;

namespace Smoke.World;

/// <summary>
/// Water coverage grid baked from the same cell layout and triangle split as a rendered water surface,
/// supporting depth/submersion queries and <see cref="IRainImpactSurface"/> ray intersection.
/// </summary>
public sealed class WaterDepthGrid : IRainImpactSurface
{
    private const int HeaderBytes = 24;

    public static WaterDepthGrid Empty { get; } = new();

    private readonly int _width;
    private readonly int _height;
    private readonly float _x;
    private readonly float _z;
    private readonly float _stepX;
    private readonly float _stepZ;
    private readonly float[] _depths = [];

    private WaterDepthGrid() { }

    private WaterDepthGrid(ReadOnlySpan<byte> data, float level)
    {
        if (data.Length < HeaderBytes)
            throw new InvalidDataException("Invalid baked water grid.");

        Level = level;
        _width = BinaryPrimitives.ReadInt32LittleEndian(data[..4]);
        _height = BinaryPrimitives.ReadInt32LittleEndian(data[4..8]);
        _x = BinaryPrimitives.ReadSingleLittleEndian(data[8..12]);
        _z = BinaryPrimitives.ReadSingleLittleEndian(data[12..16]);
        _stepX = BinaryPrimitives.ReadSingleLittleEndian(data[16..20]);
        _stepZ = BinaryPrimitives.ReadSingleLittleEndian(data[20..24]);

        if (_width < 2 || _height < 2 || !float.IsFinite(_x) || !float.IsFinite(_z) ||
            !float.IsFinite(_stepX) || !float.IsFinite(_stepZ) || _stepX <= 0f || _stepZ <= 0f ||
            (long)_width * _height * sizeof(float) != data.Length - HeaderBytes)
            throw new InvalidDataException("Invalid baked water grid.");

        _depths = new float[_width * _height];
        var depthBytes = data[HeaderBytes..];
        for (var i = 0; i < _depths.Length; i++)
            _depths[i] = BinaryPrimitives.ReadSingleLittleEndian(depthBytes[(i * sizeof(float))..]);
    }

    public float Level { get; }

    public static WaterDepthGrid FromBytes(ReadOnlyMemory<byte> data, float level) =>
        new(data.Span, level);

    private bool Covers(float x, float z)
    {
        if (_width == 0)
            return false;
        var u = (x - _x) / _stepX;
        var v = (z - _z) / _stepZ;
        if (u < 0f || v < 0f || u >= _width - 1 || v >= _height - 1)
            return false;

        var cellX = (int)u;
        var cellZ = (int)v;
        u -= cellX;
        v -= cellZ;
        var a = cellZ * _width + cellX;
        var b = a + 1;
        var c = a + _width;
        var d = c + 1;
        var depth = u >= v
            ? _depths[a] * (1f - u) + _depths[b] * (u - v) + _depths[d] * v
            : _depths[a] * (1f - v) + _depths[c] * (v - u) + _depths[d] * u;
        return depth > 0f;
    }

    public float Depth(float x, float z, float elevation) =>
        elevation < Level && Covers(x, z) ? Level - elevation : 0f;

    public float DepthAt(float x, float z, in WorldHeightmapDescriptor heightmap, ushort[] samples) =>
        Covers(x, z) ? MathF.Max(0f, Level - heightmap.SampleHeightMeters(samples, x, z)) : 0f;

    public float Submersion(Vector3 point, in WorldHeightmapDescriptor heightmap, ushort[] samples) =>
        point.Y < Level && DepthAt(point.X, point.Z, in heightmap, samples) > 0f ? Level - point.Y : 0f;

    /// <summary>
    /// Writes into the alpha of a terrain control map how far the ground stands above the water, 0 at or under the surface and
    /// 255 from <see cref="Smoke.Graphics.Abstractions.MeshMaterial.SplatShoreHeightMeters"/> up, inside the area this grid
    /// covers. The terrain shader soaks the ground with it. Texels outside the grid keep their value.
    /// </summary>
    public void WriteShoreHeights(Span<byte> controlRgba, int size, SplatControlRect rect,
        in WorldHeightmapDescriptor heightmap, ReadOnlySpan<ushort> samples)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        ArgumentOutOfRangeException.ThrowIfNotEqual(controlRgba.Length, size * size * 4);
        if (_width == 0)
            return;
        var cellX = rect.SizeX / size;
        var cellZ = rect.SizeZ / size;
        var minX = Math.Clamp((int)MathF.Ceiling((_x - rect.OriginX) / cellX - 0.5f), 0, size);
        var maxX = Math.Clamp((int)MathF.Floor((_x + (_width - 1) * _stepX - rect.OriginX) / cellX - 0.5f), -1, size - 1);
        var minZ = Math.Clamp((int)MathF.Ceiling((_z - rect.OriginZ) / cellZ - 0.5f), 0, size);
        var maxZ = Math.Clamp((int)MathF.Floor((_z + (_height - 1) * _stepZ - rect.OriginZ) / cellZ - 0.5f), -1, size - 1);
        for (var z = minZ; z <= maxZ; z++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                var ground = heightmap.SampleHeightMeters(samples, rect.OriginX + (x + 0.5f) * cellX, rect.OriginZ + (z + 0.5f) * cellZ);
                controlRgba[(z * size + x) * 4 + 3] = (byte)MathF.Round(
                    Math.Clamp((ground - Level) / MeshMaterial.SplatShoreHeightMeters, 0f, 1f) * 255f);
            }
        }
    }

    bool IRainImpactSurface.TryRaycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance, out Vector3 normal)
    {
        distance = (Level - origin.Y) / direction.Y;
        normal = Vector3.UnitY;
        if (!(distance > 0f && distance < maxDistance))
            return false;
        var crossing = origin + direction * distance;
        return Covers(crossing.X, crossing.Z);
    }
}
