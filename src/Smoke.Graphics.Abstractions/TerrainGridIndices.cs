namespace Smoke.Graphics.Abstractions;

/// <summary>Writes a regular surface grid with upward-facing triangles and a consistent cell diagonal.</summary>
public static class TerrainGridIndices
{
    public static int Write(Span<uint> indices, int cellsX, int cellsZ)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cellsX);
        ArgumentOutOfRangeException.ThrowIfNegative(cellsZ);
        if (indices.Length < checked(cellsX * cellsZ * 6))
            throw new ArgumentException("The index buffer is too small for the grid.", nameof(indices));

        var idx = 0;
        for (var cellZ = 0; cellZ < cellsZ; cellZ++)
        {
            for (var cellX = 0; cellX < cellsX; cellX++)
            {
                var i00 = (uint)(cellZ * (cellsX + 1) + cellX);
                var i10 = i00 + 1u;
                var i01 = i00 + (uint)(cellsX + 1);
                var i11 = i01 + 1u;

                indices[idx++] = i00;
                indices[idx++] = i01;
                indices[idx++] = i11;

                indices[idx++] = i00;
                indices[idx++] = i11;
                indices[idx++] = i10;
            }
        }

        return idx;
    }
}
