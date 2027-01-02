using BepuPhysics;
using BepuPhysics.Collidables;
using BepuUtilities;
using System.Numerics;

namespace Smoke.Physics;

/// <summary>Receives live collision geometry on the physics thread. Callbacks must leave the world unchanged.</summary>
public interface IColliderGeometryVisitor
{
    void Box(Vector3 center, Quaternion orientation, Vector3 halfSize, bool isStatic, bool isTrigger);
    void Capsule(Vector3 center, Quaternion orientation, float radius, float halfLength, bool isCharacter);
    void Sphere(Vector3 center, float radius);
    /// <summary>A world-space triangle of a static mesh, such as terrain or a track.</summary>
    void TerrainTriangle(Vector3 a, Vector3 b, Vector3 c);
}

/// <summary>Read-only inspection snapshot of a single dynamic physics body without mutating simulation state.</summary>
public readonly record struct PhysicsBodyInfo(
    string ShapeKind,
    Vector3 Position,
    Quaternion Orientation,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    CollisionLayer Layer,
    CollisionLayer Mask,
    bool IsTrigger,
    bool IsAwake);

public sealed partial class PhysicsWorld
{
    /// <summary>Reads shape, bounds, pose, and filter of a dynamic body without mutating or draining events.</summary>
    public bool TryGetBodyInfo(PhysicsBodyId body, out PhysicsBodyInfo info)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryGetValidBodyHandle(body, out var handle))
        {
            info = default;
            return false;
        }

        var reference = _simulation.Bodies.GetBodyReference(handle);
        var collidable = new CollidableReference(CollidableMobility.Dynamic, handle);
        var filter = GetFilter(collidable);
        var shapeType = reference.Collidable.Shape.Type;
        var shapeKind = shapeType == Box.Id ? "box"
            : shapeType == Capsule.Id ? "capsule"
            : shapeType == Sphere.Id ? "sphere"
            : shapeType == Cylinder.Id ? "cylinder"
            : shapeType == Compound.Id || shapeType == BigCompound.Id ? "compound"
            : "unknown";
        var bounds = reference.BoundingBox;
        info = new PhysicsBodyInfo(
            shapeKind,
            reference.Pose.Position,
            reference.Pose.Orientation,
            bounds.Min,
            bounds.Max,
            filter.Layer,
            filter.Mask,
            (filter.Layer & CollisionLayer.Trigger) != 0,
            reference.Awake);
        return true;
    }

    /// <summary>Visits rigid colliders and character contact proxies from their current simulation poses.</summary>
    public void VisitColliderGeometry(IColliderGeometryVisitor visitor, Vector3 observer, float rigidRange, float terrainRange)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var rigidMin = observer - new Vector3(rigidRange);
        var rigidMax = observer + new Vector3(rigidRange);

        foreach (var handle in _statics.Keys)
        {
            var item = _simulation.Statics.GetStaticReference(handle);
            if (item.Shape.Type != Mesh.Id && Intersects(item.BoundingBox, rigidMin, rigidMax))
                VisitPrimitive(visitor, item.Shape, item.Pose, isStatic: true, isCharacter: false,
                    isTrigger: (GetFilter(new CollidableReference(handle)).Layer & CollisionLayer.Trigger) != 0);
        }

        foreach (var handle in _bodyIds.Keys)
            VisitBody(handle, isCharacter: false);
        if (_characterContacts is { Count: > 0 } characterContacts)
        {
            foreach (var handle in characterContacts.Keys)
                VisitBody(handle, isCharacter: true);
        }

        var terrainMin = observer - new Vector3(terrainRange);
        var terrainMax = observer + new Vector3(terrainRange);
        foreach (var handle in _statics.Keys)
        {
            var item = _simulation.Statics.GetStaticReference(handle);
            if (item.Shape.Type != Mesh.Id || !Intersects(item.BoundingBox, terrainMin, terrainMax))
                continue;
            ref var mesh = ref _simulation.Shapes.GetShape<Mesh>(item.Shape.Index);
            // The mesh tree is in the collider's local space, so bring the query box into it.
            var toLocal = Matrix4x4.CreateFromQuaternion(Quaternion.Conjugate(item.Pose.Orientation));
            var center = Vector3.Transform((terrainMin + terrainMax) * 0.5f - item.Pose.Position, toLocal);
            var half = (terrainMax - terrainMin) * 0.5f;
            var extent = Vector3.Abs(new Vector3(toLocal.M11, toLocal.M12, toLocal.M13)) * half.X +
                Vector3.Abs(new Vector3(toLocal.M21, toLocal.M22, toLocal.M23)) * half.Y +
                Vector3.Abs(new Vector3(toLocal.M31, toLocal.M32, toLocal.M33)) * half.Z;
            var triangles = new TerrainTriangleVisitor(mesh, item.Pose, visitor);
            mesh.Tree.GetOverlaps(center - extent, center + extent, _pool, ref triangles);
        }

        void VisitBody(BodyHandle handle, bool isCharacter)
        {
            var item = _simulation.Bodies.GetBodyReference(handle);
            if (Intersects(item.BoundingBox, rigidMin, rigidMax))
                VisitPrimitive(visitor, item.Collidable.Shape, item.Pose, isStatic: false, isCharacter);
        }
    }

    private void VisitPrimitive(IColliderGeometryVisitor visitor, TypedIndex index, in RigidPose pose,
        bool isStatic, bool isCharacter, bool isTrigger = false)
    {
        if (index.Type == Box.Id)
        {
            ref var box = ref _simulation.Shapes.GetShape<Box>(index.Index);
            visitor.Box(pose.Position, pose.Orientation, new Vector3(box.HalfWidth, box.HalfHeight, box.HalfLength),
                isStatic, isTrigger);
        }
        else if (index.Type == Capsule.Id)
        {
            ref var capsule = ref _simulation.Shapes.GetShape<Capsule>(index.Index);
            visitor.Capsule(pose.Position, pose.Orientation, capsule.Radius, capsule.HalfLength, isCharacter);
        }
        else if (index.Type == Sphere.Id)
        {
            ref var sphere = ref _simulation.Shapes.GetShape<Sphere>(index.Index);
            visitor.Sphere(pose.Position, sphere.Radius);
        }
        else if (index.Type == Compound.Id)
        {
            ref var compound = ref _simulation.Shapes.GetShape<Compound>(index.Index);
            for (var i = 0; i < compound.ChildCount; i++)
            {
                ref var child = ref compound.GetChild(i);
                var childPose = new RigidPose(pose.Position + Vector3.Transform(child.LocalPosition, pose.Orientation),
                    pose.Orientation * child.LocalOrientation);
                VisitPrimitive(visitor, child.ShapeIndex, in childPose, isStatic, isCharacter, isTrigger);
            }
        }
    }

    private static bool Intersects(in BoundingBox bounds, Vector3 min, Vector3 max) =>
        bounds.Min.X <= max.X && bounds.Max.X >= min.X &&
        bounds.Min.Y <= max.Y && bounds.Max.Y >= min.Y &&
        bounds.Min.Z <= max.Z && bounds.Max.Z >= min.Z;

    private struct TerrainTriangleVisitor(Mesh mesh, RigidPose pose, IColliderGeometryVisitor visitor) : IBreakableForEach<int>
    {
        public readonly bool LoopBody(int index)
        {
            ref var triangle = ref mesh.Triangles[index];
            visitor.TerrainTriangle(
                Vector3.Transform(triangle.A, pose.Orientation) + pose.Position,
                Vector3.Transform(triangle.B, pose.Orientation) + pose.Position,
                Vector3.Transform(triangle.C, pose.Orientation) + pose.Position);
            return true;
        }
    }
}
