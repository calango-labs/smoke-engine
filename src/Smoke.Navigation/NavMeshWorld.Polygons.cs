using DotRecast.Detour;
using System.Numerics;

namespace Smoke.Navigation;

/// <summary>Receives the walkable polygons of a <see cref="NavMeshWorld"/>.</summary>
public interface INavMeshPolygonVisitor
{
    /// <summary>A convex polygon. <paramref name="vertices"/> is valid only during the call.</summary>
    /// <param name="vertices">World positions in order around the polygon.</param>
    /// <param name="area">The surface.</param>
    /// <param name="borders">Bit i is set when nothing walkable lies beyond the edge from vertex i to the next one.</param>
    void Polygon(ReadOnlySpan<Vector3> vertices, NavMeshArea area, uint borders);
}

public sealed partial class NavMeshWorld
{
    private const int ExternalLink = 0x8000;

    /// <summary>Visits the polygons whose bounds touch the box. Off-mesh links are left out. Call it on the thread that changes the mesh.</summary>
    public void VisitPolygons(Vector3 min, Vector3 max, INavMeshPolygonVisitor visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        Span<Vector3> vertices = stackalloc Vector3[32];
        for (var t = 0; t < _navMesh.GetMaxTiles(); t++)
        {
            var tile = _navMesh.GetTile(t);
            if (tile?.data?.header is not { } header || !Overlaps(ToVector3(header.bmin), ToVector3(header.bmax), min, max))
                continue;
            for (var p = 0; p < header.polyCount; p++)
            {
                var polygon = tile.data.polys[p];
                if (polygon.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION || polygon.vertCount > vertices.Length)
                    continue;
                var low = new Vector3(float.PositiveInfinity);
                var high = new Vector3(float.NegativeInfinity);
                var borders = 0u;
                for (var i = 0; i < polygon.vertCount; i++)
                {
                    var at = polygon.verts[i] * 3;
                    var vertex = new Vector3(tile.data.verts[at], tile.data.verts[at + 1], tile.data.verts[at + 2]);
                    vertices[i] = vertex;
                    low = Vector3.Min(low, vertex);
                    high = Vector3.Max(high, vertex);
                    if (polygon.neis[i] == 0 || ((polygon.neis[i] & ExternalLink) != 0 && !HasLink(tile, polygon, i)))
                        borders |= 1u << i;
                }
                if (Overlaps(low, high, min, max))
                    visitor.Polygon(vertices[..polygon.vertCount], (NavMeshArea)polygon.GetArea(), borders);
            }
        }

        static bool HasLink(DtMeshTile tile, DtPoly polygon, int edge)
        {
            for (var link = polygon.firstLink; link != DtDetour.DT_NULL_LINK; link = tile.links[link].next)
                if (tile.links[link].edge == edge)
                    return true;
            return false;
        }

        static bool Overlaps(Vector3 lowA, Vector3 highA, Vector3 lowB, Vector3 highB) =>
            lowA.X <= highB.X && highA.X >= lowB.X && lowA.Y <= highB.Y && highA.Y >= lowB.Y && lowA.Z <= highB.Z && highA.Z >= lowB.Z;

        static Vector3 ToVector3(DotRecast.Core.Numerics.RcVec3f value) => new(value.X, value.Y, value.Z);
    }
}
