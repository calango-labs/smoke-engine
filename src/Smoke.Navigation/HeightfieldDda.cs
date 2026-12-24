using System.Numerics;

namespace Smoke.Navigation;

/// <summary>Grid-column 3D DDA traversal shared by heightfield line-of-sight and surface steering queries.</summary>
public static class HeightfieldDda
{
    /// <summary>Receives each grid column a traversal visits, as a struct so the walk binds to it without boxing or capturing.</summary>
    public interface IColumnVisitor
    {
        /// <summary>Handles one column and the vertical span of the segment inside it; return <see langword="false"/> to stop the walk.</summary>
        bool Visit(int x, int z, float minY, float maxY);
    }

    /// <summary>Converts a cell-center coordinate into its integer grid column.</summary>
    public static int Column(float value) => (int)MathF.Floor(value + 0.5f);

    /// <summary>
    /// Walks every grid column intersected by the segment from <paramref name="start"/> to <paramref name="end"/>.
    /// Returns <see langword="true"/> if <paramref name="visitor"/> returns true for every visited column and corner.
    /// </summary>
    public static bool Traverse<TVisitor>(Vector3 start, Vector3 end, ref TVisitor visitor)
        where TVisitor : struct, IColumnVisitor
    {
        var offset = end - start;
        var x = Column(start.X);
        var z = Column(start.Z);
        var endX = Column(end.X);
        var endZ = Column(end.Z);
        var stepX = Math.Sign(endX - x);
        var stepZ = Math.Sign(endZ - z);
        var entry = 0f;
        while (true)
        {
            var crossX = x == endX ? float.PositiveInfinity : (x + stepX * 0.5f - start.X) / offset.X;
            var crossZ = z == endZ ? float.PositiveInfinity : (z + stepZ * 0.5f - start.Z) / offset.Z;
            var exit = MathF.Min(1f, MathF.Min(crossX, crossZ));
            var y0 = float.Lerp(start.Y, end.Y, entry);
            var y1 = float.Lerp(start.Y, end.Y, exit);
            if (!visitor.Visit(x, z, MathF.Min(y0, y1), MathF.Max(y0, y1)))
                return false;
            if (x == endX && z == endZ)
                return true;

            if (crossX == crossZ && (!visitor.Visit(x + stepX, z, y1, y1) || !visitor.Visit(x, z + stepZ, y1, y1)))
                return false;
            if (crossX <= crossZ)
                x += stepX;
            if (crossZ <= crossX)
                z += stepZ;
            entry = exit;
        }
    }
}
