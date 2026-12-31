using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities.Memory;
using System.Numerics;

namespace Smoke.Physics;

public sealed partial class PhysicsWorld
{
    private const float MinimumTriangleCrossLengthSquared = 1e-12f;

    /// <summary>Adds a stationary triangle-mesh collider, for surfaces that boxes and heightmaps cannot represent.</summary>
    /// <remarks>
    /// Triangles are one-sided and use the winding of engine render meshes: a face is solid on the side from which its
    /// vertices appear counter-clockwise, so its outward normal is <c>cross(b - a, c - a)</c>. Rays and bodies arriving
    /// from the other side pass through. The vertices and indices are copied. Degenerate triangles are dropped.
    /// </remarks>
    /// <param name="vertices">Positions relative to <paramref name="position"/>, before rotation.</param>
    /// <param name="indices">Three vertex indices per triangle.</param>
    /// <param name="position">World position of the mesh origin.</param>
    /// <param name="orientation">World orientation, a unit quaternion.</param>
    /// <param name="filter">Defaults to <see cref="CollisionFilter.DefaultStatic"/>.</param>
    /// <param name="surfaceTag">See <see cref="SetStaticSurfaceTag"/>. Zero leaves the collider untagged.</param>
    /// <exception cref="ArgumentException">A vertex is not finite, or no triangle has an area.</exception>
    public PhysicsStaticId AddStaticMesh(
        ReadOnlySpan<Vector3> vertices,
        ReadOnlySpan<uint> indices,
        Vector3 position,
        Quaternion orientation,
        CollisionFilter? filter = null,
        uint surfaceTag = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(position, nameof(position));
        var unitOrientation = ValidateUnitQuaternion(orientation, nameof(orientation));
        if (indices.Length == 0 || indices.Length % 3 != 0)
            throw new ArgumentException("A mesh needs a nonzero index count divisible by three.", nameof(indices));
        foreach (var vertex in vertices)
            ValidateFinite(vertex, nameof(vertices));

        var triangleCount = 0;
        for (var i = 0; i < indices.Length; i += 3)
        {
            if (indices[i] >= (uint)vertices.Length || indices[i + 1] >= (uint)vertices.Length || indices[i + 2] >= (uint)vertices.Length)
                throw new ArgumentOutOfRangeException(nameof(indices), "An index is outside the vertex span.");
            if (HasArea(vertices, indices, i))
                triangleCount++;
        }
        if (triangleCount == 0)
            throw new ArgumentException("A mesh needs at least one triangle with an area.", nameof(indices));

        _pool.Take<Triangle>(triangleCount, out var triangles);
        Mesh mesh;
        try
        {
            var next = 0;
            for (var i = 0; i < indices.Length; i += 3)
            {
                // BepuPhysics triangles face the clockwise side, so b and c swap.
                if (HasArea(vertices, indices, i))
                    triangles[next++] = new Triangle(vertices[(int)indices[i]], vertices[(int)indices[i + 2]], vertices[(int)indices[i + 1]]);
            }
            mesh = new Mesh(triangles, Vector3.One, _pool);
        }
        catch
        {
            _pool.Return(ref triangles);
            throw;
        }

        TypedIndex shape;
        try
        {
            shape = _simulation.Shapes.Add(mesh);
        }
        catch
        {
            mesh.Dispose(_pool);
            throw;
        }
        var handle = _simulation.Statics.Add(new StaticDescription(new RigidPose(position, unitOrientation), shape));
        return RegisterStatic(handle, filter ?? CollisionFilter.DefaultStatic, usesSharedShape: false, TriggerZoneKind.Generic, surfaceTag);
    }

    /// <summary>
    /// Attaches a value to a static collider, reported as <see cref="PhysicsRayHit.SurfaceTag"/> by rays and sphere sweeps
    /// that hit it. The game defines what values mean; zero is untagged.
    /// </summary>
    /// <remarks>A trigger has one value: this replaces the <c>userTag</c> it was added with.</remarks>
    public void SetStaticSurfaceTag(PhysicsStaticId staticId, uint surfaceTag)
    {
        var handle = RequireStatic(staticId, out var record);
        _taggedStaticCount += (surfaceTag != 0 ? 1 : 0) - (record.UserTag != 0 ? 1 : 0);
        _statics[handle] = record with { UserTag = surfaceTag };
    }

    // Worlds without tags skip the lookup.
    private uint GetSurfaceTag(CollidableReference collidable) =>
        _taggedStaticCount != 0 && collidable.Mobility == CollidableMobility.Static &&
        _statics.TryGetValue(collidable.StaticHandle, out var record) ? record.UserTag : 0;

    private static bool HasArea(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<uint> indices, int first)
    {
        var a = vertices[(int)indices[first]];
        var cross = Vector3.Cross(vertices[(int)indices[first + 1]] - a, vertices[(int)indices[first + 2]] - a);
        var lengthSquared = cross.LengthSquared();
        return lengthSquared > MinimumTriangleCrossLengthSquared && float.IsFinite(lengthSquared);
    }

    /// <summary>Bytes the shape buffer pool holds, for leak tests.</summary>
    internal ulong ShapePoolBytes => _pool.GetTotalAllocatedByteCount();
}
