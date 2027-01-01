using BepuPhysics;
using BepuPhysics.Collidables;
using System.Numerics;

namespace Smoke.Physics;

public sealed partial class PhysicsWorld
{
    // Bepu sweeps parameterize motion by t in [0, 1] when the velocity is the full displacement.
    // These thresholds bound the iterative capsule-versus-box solve to a tiny fraction of each move.
    private const float SweepMinimumProgression = 1e-3f;
    private const float SweepConvergenceThreshold = 1e-5f;
    private const int SweepMaximumIterations = 32;

    /// <summary>Sweeps a sphere against the chosen layers, excluding triggers and kinematic proxies.</summary>
    /// <remarks>The fraction is zero for an initial overlap and one when the full displacement is clear.</remarks>
    public bool SweepSphere(Vector3 center, float radius, Vector3 displacement, CollisionLayer layerMask, out float fraction) =>
        SweepSphere(center, radius, displacement, layerMask, ignoredBody: null, out fraction);

    /// <summary>Sweeps a sphere against the chosen layers, optionally ignoring a dynamic body (e.g. the approached vehicle).</summary>
    public bool SweepSphere(Vector3 center, float radius, Vector3 displacement, CollisionLayer layerMask,
        PhysicsBodyId? ignoredBody, out float fraction)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!float.IsFinite(radius) || radius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radius));
        ValidateFinite(center, nameof(center));
        ValidateFinite(displacement, nameof(displacement));

        var hasIgnoredBody = ignoredBody.HasValue;
        var ignoredHandle = ignoredBody is { } body ? RequireBody(body).Value : -1;
        var handler = new ClosestSweepHit
        {
            World = this,
            LayerMask = layerMask,
            IgnoreTriggers = true,
            HasIgnoredBody = hasIgnoredBody,
            IgnoredBodyHandle = ignoredHandle
        };
        _simulation.Sweep(new Sphere(radius), new RigidPose(center), new BodyVelocity(displacement), 1, _pool, ref handler,
            SweepMinimumProgression, SweepConvergenceThreshold, SweepMaximumIterations);
        fraction = handler.Found ? handler.T : 1f;
        return handler.Found;
    }

    /// <summary>
    /// Sweeps a sphere of <paramref name="radius"/> from <paramref name="center"/> along <paramref name="displacement"/>
    /// against colliders matching <paramref name="layerMask"/>, omitting <paramref name="ignoredCharacter"/>.
    /// Reports sphere-center travel distance in <see cref="PhysicsRayHit.Distance"/>, surface contact position in
    /// <see cref="PhysicsRayHit.Position"/>, and outward surface normal in <see cref="PhysicsRayHit.Normal"/>.
    /// </summary>
    public bool SweepSphere(
        Vector3 center,
        float radius,
        Vector3 displacement,
        CollisionLayer layerMask,
        CharacterController? ignoredCharacter,
        out PhysicsRayHit hit)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!float.IsFinite(radius) || radius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radius));
        ValidateFinite(center, nameof(center));
        ValidateFinite(displacement, nameof(displacement));

        var dispLenSq = displacement.LengthSquared();
        var isZeroDisplacement = dispLenSq <= 1e-12f;
        var handler = new ClosestSweepHit
        {
            World = this,
            LayerMask = layerMask,
            IgnoreTriggers = (layerMask & CollisionLayer.Trigger) == 0,
            Character = ignoredCharacter?.GetActiveContactProxy(this),
            IncludeOtherCharacters = (layerMask & CollisionLayer.Character) != 0
        };

        var velocity = isZeroDisplacement ? new Vector3(0f, 1e-5f, 0f) : displacement;
        _simulation.Sweep(new Sphere(radius), new RigidPose(center), new BodyVelocity(velocity), 1, _pool, ref handler,
            SweepMinimumProgression, SweepConvergenceThreshold, SweepMaximumIterations);

        if (!handler.Found || (isZeroDisplacement && !handler.StartsOverlapping))
        {
            hit = default;
            return false;
        }

        var dispLen = isZeroDisplacement ? 0f : MathF.Sqrt(dispLenSq);
        var unitDir = isZeroDisplacement ? Vector3.Zero : displacement / dispLen;

        float distance;
        Vector3 position;
        Vector3 normal;
        if (handler.StartsOverlapping)
        {
            distance = 0f;
            position = center;
            normal = isZeroDisplacement ? Vector3.UnitY : -unitDir;
        }
        else
        {
            distance = Math.Clamp(handler.T, 0f, 1f) * dispLen;
            position = handler.Location;
            normal = handler.Normal;
            var normalLen = normal.Length();
            normal = normalLen > 1e-6f && float.IsFinite(normalLen) ? normal / normalLen : -unitDir;
            if (Vector3.Dot(normal, displacement) > 0f)
                normal = -normal;
        }

        var character = GetCharacterProxy(handler.Collidable);
        var body = GetBodyId(handler.Collidable);
        hit = new PhysicsRayHit(distance, position, normal, body)
        {
            Layer = GetFilter(handler.Collidable).Layer,
            SurfaceTag = GetSurfaceTag(handler.Collidable),
            IsCharacter = character is not null,
            Character = character
        };
        return true;
    }

    /// <summary>
    /// Sweeps an upright character capsule along a displacement and reports the closest blocking collider. Colliders
    /// whose filter does not collide with <see cref="CollisionFilter.DefaultCharacter"/>, such as ragdoll bones, are
    /// skipped. Deformable sheets take contacts from the character proxy without blocking movement.
    /// </summary>
    /// <param name="ignored">Colliders to skip, such as ones the capsule already overlaps. May be null.</param>
    internal bool SweepCapsule(in Capsule capsule, Vector3 center, Vector3 displacement,
        List<CollidableReference>? ignored, BodyHandle? character, out CapsuleSweepHit hit)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var handler = new ClosestSweepHit
        {
            World = this,
            LayerMask = CollisionLayer.All & ~CollisionLayer.Deformable,
            IgnoreTriggers = true,
            Ignored = ignored,
            Character = character,
            CharacterFilter = CollisionFilter.DefaultCharacter
        };
        _simulation.Sweep(capsule, new RigidPose(center), new BodyVelocity(displacement), 1, _pool, ref handler,
            SweepMinimumProgression, SweepConvergenceThreshold, SweepMaximumIterations);
        if (!handler.Found)
        {
            hit = default;
            return false;
        }

        var normal = handler.Normal;
        if (!handler.StartsOverlapping)
        {
            var length = normal.Length();
            normal = length > 0 && float.IsFinite(length) ? normal / length : -Vector3.Normalize(displacement);
            // Report the obstacle's outward normal: it opposes the motion that reached it.
            if (Vector3.Dot(normal, displacement) > 0)
                normal = -normal;
        }

        hit = new CapsuleSweepHit(handler.T, handler.Location, normal, handler.Collidable, handler.StartsOverlapping, GetCharacterProxy(handler.Collidable) is not null);
        return true;
    }

    /// <summary>
    /// Sweeps an upright capsule against one kinematic body while both move, the body with <paramref name="velocity"/>. The end poses
    /// are exact. Between them the capsule follows a straight line in the body's frame.
    /// </summary>
    internal bool SweepCapsuleAgainstMoving(in Capsule capsule, Vector3 center, Vector3 displacement, CollidableReference body,
        BodyVelocity velocity, float deltaSeconds, out bool startsOverlapping)
    {
        var reference = _simulation.Bodies.GetBodyReference(body.BodyHandle);
        var turn = -velocity.Angular * deltaSeconds;
        var fromBody = center + displacement - reference.Pose.Position - velocity.Linear * deltaSeconds;
        var angle = turn.Length();
        if (angle > 0)
            fromBody = Vector3.Transform(fromBody, Quaternion.CreateFromAxisAngle(turn / angle, angle));
        var relativeMove = reference.Pose.Position + fromBody - center;
        startsOverlapping = false;
        if (relativeMove == Vector3.Zero && angle == 0)
            return false;

        var handler = new ClosestSweepHit { World = this, LayerMask = CollisionLayer.All, IncludeOtherCharacters = true, Only = body.Packed };
        _simulation.Sweep(capsule, new RigidPose(center), new BodyVelocity(relativeMove, turn), 1, _pool, ref handler,
            SweepMinimumProgression, SweepConvergenceThreshold, SweepMaximumIterations);
        startsOverlapping = handler.StartsOverlapping;
        return handler.Found;
    }

    /// <summary>
    /// Checks whether a vertical capsule overlaps any collider matching <paramref name="layerMask"/>.
    /// Does not mutate physics state or teleport any body.
    /// </summary>
    public bool CheckCapsuleOverlap(
        Vector3 center,
        float radius,
        float halfLength,
        CollisionLayer layerMask = CollisionLayer.All,
        bool ignoreTriggers = true,
        CharacterController? ignoredCharacter = null,
        PhysicsBodyId? ignoredBody = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(center, nameof(center));
        if (!float.IsFinite(radius) || radius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radius));
        if (!float.IsFinite(halfLength) || halfLength < 0f)
            throw new ArgumentOutOfRangeException(nameof(halfLength));

        var hasIgnoredBody = ignoredBody.HasValue;
        var ignoredHandle = ignoredBody is { } body ? RequireBody(body).Value : -1;
        var handler = new ClosestSweepHit
        {
            World = this,
            LayerMask = layerMask,
            IgnoreTriggers = ignoreTriggers,
            Character = ignoredCharacter?.GetActiveContactProxy(this),
            IncludeOtherCharacters = (layerMask & CollisionLayer.Character) != 0,
            HasIgnoredBody = hasIgnoredBody,
            IgnoredBodyHandle = ignoredHandle
        };
        _simulation.Sweep(new Capsule(radius, halfLength * 2f), new RigidPose(center),
            new BodyVelocity(new Vector3(0f, 1e-5f, 0f)), 1, _pool, ref handler,
            SweepMinimumProgression, SweepConvergenceThreshold, SweepMaximumIterations);
        return handler.Found && handler.StartsOverlapping;
    }

    /// <summary>
    /// Checks whether a vertical capsule overlaps any collider matching <paramref name="layerMask"/>, optionally
    /// excluding all colliders belonging to <paramref name="ignoredNonCollidingGroup"/> (for example, a character's own ragdoll).
    /// </summary>
    public bool CheckCapsuleOverlap(
        Vector3 center,
        float radius,
        float halfLength,
        CollisionLayer layerMask,
        bool ignoreTriggers,
        CharacterController? ignoredCharacter,
        PhysicsBodyId? ignoredBody,
        uint ignoredNonCollidingGroup)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(center, nameof(center));
        if (!float.IsFinite(radius) || radius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radius));
        if (!float.IsFinite(halfLength) || halfLength < 0f)
            throw new ArgumentOutOfRangeException(nameof(halfLength));

        var hasIgnoredBody = ignoredBody.HasValue;
        var ignoredHandle = ignoredBody is { } body ? RequireBody(body).Value : -1;
        var handler = new ClosestSweepHit
        {
            World = this,
            LayerMask = layerMask,
            IgnoreTriggers = ignoreTriggers,
            Character = ignoredCharacter?.GetActiveContactProxy(this),
            IncludeOtherCharacters = (layerMask & CollisionLayer.Character) != 0,
            HasIgnoredBody = hasIgnoredBody,
            IgnoredBodyHandle = ignoredHandle,
            IgnoredNonCollidingGroup = ignoredNonCollidingGroup
        };
        _simulation.Sweep(new Capsule(radius, halfLength * 2f), new RigidPose(center),
            new BodyVelocity(new Vector3(0f, 1e-5f, 0f)), 1, _pool, ref handler,
            SweepMinimumProgression, SweepConvergenceThreshold, SweepMaximumIterations);
        return handler.Found && handler.StartsOverlapping;
    }

    internal bool SweepSphereFiltered(
        Vector3 center,
        float radius,
        Vector3 displacement,
        CollisionLayer layerMask,
        bool ignoreTriggers,
        CharacterController? ignoredCharacter,
        uint ignoredNonCollidingGroup,
        out float fraction,
        out Vector3 location,
        out Vector3 normal,
        out bool startsOverlapping)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var handler = new ClosestSweepHit
        {
            World = this,
            LayerMask = layerMask,
            IgnoreTriggers = ignoreTriggers,
            Character = ignoredCharacter?.GetActiveContactProxy(this),
            IncludeOtherCharacters = (layerMask & CollisionLayer.Character) != 0,
            IgnoredNonCollidingGroup = ignoredNonCollidingGroup
        };
        _simulation.Sweep(new Sphere(radius), new RigidPose(center), new BodyVelocity(displacement), 1, _pool, ref handler,
            SweepMinimumProgression, SweepConvergenceThreshold, SweepMaximumIterations);
        if (!handler.Found)
        {
            fraction = 1f;
            location = default;
            normal = default;
            startsOverlapping = false;
            return false;
        }
        fraction = handler.T;
        location = handler.Location;
        normal = handler.Normal;
        startsOverlapping = handler.StartsOverlapping;
        if (!startsOverlapping)
        {
            var len = normal.Length();
            normal = len > 1e-6f && float.IsFinite(len) ? normal / len : -Vector3.Normalize(displacement);
            if (Vector3.Dot(normal, displacement) > 0f)
                normal = -normal;
        }
        return true;
    }

    /// <summary>
    /// Checks whether an oriented box overlaps any collider matching <paramref name="layerMask"/>.
    /// </summary>
    public bool CheckBoxOverlap(
        Vector3 center,
        Vector3 halfExtents,
        Quaternion orientation,
        CollisionLayer layerMask = CollisionLayer.All,
        bool ignoreTriggers = true,
        CharacterController? ignoredCharacter = null,
        PhysicsBodyId? ignoredBody = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(center, nameof(center));
        ValidateFinite(halfExtents, nameof(halfExtents));
        if (halfExtents.X <= 0f || halfExtents.Y <= 0f || halfExtents.Z <= 0f)
            throw new ArgumentOutOfRangeException(nameof(halfExtents));

        var hasIgnoredBody = ignoredBody.HasValue;
        var ignoredHandle = ignoredBody is { } body ? RequireBody(body).Value : -1;
        var handler = new ClosestSweepHit
        {
            World = this,
            LayerMask = layerMask,
            IgnoreTriggers = ignoreTriggers,
            Character = ignoredCharacter?.GetActiveContactProxy(this),
            IncludeOtherCharacters = (layerMask & CollisionLayer.Character) != 0,
            HasIgnoredBody = hasIgnoredBody,
            IgnoredBodyHandle = ignoredHandle
        };
        var q = orientation == default ? Quaternion.Identity : Quaternion.Normalize(orientation);
        _simulation.Sweep(new Box(halfExtents.X * 2f, halfExtents.Y * 2f, halfExtents.Z * 2f), new RigidPose(center, q),
            new BodyVelocity(new Vector3(0f, 1e-5f, 0f)), 1, _pool, ref handler,
            SweepMinimumProgression, SweepConvergenceThreshold, SweepMaximumIterations);
        return handler.Found && handler.StartsOverlapping;
    }

    /// <summary>
    /// Checks whether a sphere overlaps any collider matching <paramref name="layerMask"/>.
    /// </summary>
    public bool CheckSphereOverlap(
        Vector3 center,
        float radius,
        CollisionLayer layerMask = CollisionLayer.All,
        bool ignoreTriggers = true,
        CharacterController? ignoredCharacter = null,
        PhysicsBodyId? ignoredBody = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateFinite(center, nameof(center));
        if (!float.IsFinite(radius) || radius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(radius));

        var hasIgnoredBody = ignoredBody.HasValue;
        var ignoredHandle = ignoredBody is { } body ? RequireBody(body).Value : -1;
        var handler = new ClosestSweepHit
        {
            World = this,
            LayerMask = layerMask,
            IgnoreTriggers = ignoreTriggers,
            Character = ignoredCharacter?.GetActiveContactProxy(this),
            IncludeOtherCharacters = (layerMask & CollisionLayer.Character) != 0,
            HasIgnoredBody = hasIgnoredBody,
            IgnoredBodyHandle = ignoredHandle
        };
        _simulation.Sweep(new Sphere(radius), new RigidPose(center),
            new BodyVelocity(new Vector3(0f, 1e-5f, 0f)), 1, _pool, ref handler,
            SweepMinimumProgression, SweepConvergenceThreshold, SweepMaximumIterations);
        return handler.Found && handler.StartsOverlapping;
    }

    /// <summary>Whether a collider is a static triangle mesh or compound, such as a terrain chunk, that a character must never ignore.</summary>
    internal bool IsStaticMesh(CollidableReference collidable)
    {
        if (collidable.Mobility != CollidableMobility.Static)
            return false;
        var type = _simulation.Statics[collidable.StaticHandle].Shape.Type;
        return type == Mesh.Id || type == Compound.Id || type == BigCompound.Id;
    }

    internal (Vector3 Min, Vector3 Max) GetColliderBounds(CollidableReference collidable)
    {
        var bounds = collidable.Mobility == CollidableMobility.Static
            ? _simulation.Statics.GetStaticReference(collidable.StaticHandle).BoundingBox
            : _simulation.Bodies.GetBodyReference(collidable.BodyHandle).BoundingBox;
        return (bounds.Min, bounds.Max);
    }

    internal BodyVelocity GetBodyVelocity(CollidableReference body) => _simulation.Bodies.GetBodyReference(body.BodyHandle).Velocity;

    internal CharacterController? GetCharacterProxy(CollidableReference collidable) =>
        collidable.Mobility == CollidableMobility.Kinematic && _characterContacts is not null &&
        _characterContacts.TryGetValue(collidable.BodyHandle, out var contact) ? contact.Controller : null;

    /// <summary>Returns the world ID of a registered rigid body, including a kinematic rig member.</summary>
    internal PhysicsBodyId? GetBodyId(CollidableReference collidable) =>
        collidable.Mobility != CollidableMobility.Static && _bodyIds.TryGetValue(collidable.BodyHandle, out var body) ? body : null;

    /// <summary>Wakes a dynamic collider and applies a linear impulse through its center of mass.</summary>
    internal void ApplyLinearImpulse(CollidableReference collidable, Vector3 impulse)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (collidable.Mobility != CollidableMobility.Dynamic)
            return;
        var body = _simulation.Bodies.GetBodyReference(collidable.BodyHandle);
        body.Awake = true;
        body.ApplyLinearImpulse(impulse);
    }

    private struct ClosestSweepHit : ISweepHitHandler
    {
        public PhysicsWorld World;
        public CollisionLayer LayerMask;
        public bool IgnoreTriggers;
        public bool IncludeOtherCharacters;
        public List<CollidableReference>? Ignored;
        public BodyHandle? Character;
        public bool HasIgnoredBody;
        public int IgnoredBodyHandle;
        public uint IgnoredNonCollidingGroup;
        /// <summary>When nonzero, only the collidable with this packed reference is tested.</summary>
        public uint Only;
        /// <summary>When set, colliders that do not collide with this filter are skipped.</summary>
        public CollisionFilter? CharacterFilter;
        public bool Found;
        public bool StartsOverlapping;
        public float T;
        public Vector3 Location;
        public Vector3 Normal;
        public CollidableReference Collidable;

        public readonly bool AllowTest(CollidableReference collidable) => !IsIgnored(collidable);
        public readonly bool AllowTest(CollidableReference collidable, int childIndex) => !IsIgnored(collidable);

        public void OnHit(ref float maximumT, float t, Vector3 hitLocation, Vector3 hitNormal, CollidableReference collidable)
        {
            // Ties resolve toward the first candidate the tree visits, which is stable for a fixed world.
            if (Found && t >= T)
                return;
            Found = true;
            StartsOverlapping = false;
            T = maximumT = t;
            Location = hitLocation;
            Normal = hitNormal;
            Collidable = collidable;
        }

        public void OnHitAtZeroT(ref float maximumT, CollidableReference collidable)
        {
            if (Found && StartsOverlapping)
                return;
            Found = true;
            StartsOverlapping = true;
            T = maximumT = 0;
            Location = default;
            Normal = default;
            Collidable = collidable;
        }

        private readonly bool IsIgnored(CollidableReference collidable)
        {
            if (Only != 0)
                return Only != collidable.Packed;
            var filter = World.GetFilter(collidable);
            var layer = filter.Layer;
            if ((IgnoreTriggers && (layer & CollisionLayer.Trigger) != 0) ||
                (LayerMask != CollisionLayer.All && (layer & LayerMask) == 0))
                return true;
            if (CharacterFilter is { } character && !filter.CollidesWith(character))
                return true;
            if (IgnoredNonCollidingGroup != 0 && filter.NonCollidingGroup == IgnoredNonCollidingGroup)
                return true;
            if (collidable.Mobility == CollidableMobility.Kinematic)
            {
                if (Character == collidable.BodyHandle)
                    return true;
                if (!IncludeOtherCharacters && Character is null && World.GetCharacterProxy(collidable) is not null)
                    return true;
            }
            if (HasIgnoredBody && collidable.Mobility != CollidableMobility.Static &&
                collidable.BodyHandle.Value == IgnoredBodyHandle)
                return true;
            if (Ignored is null)
                return false;
            foreach (var ignored in Ignored)
                if (ignored.Packed == collidable.Packed)
                    return true;
            return false;
        }
    }
}

/// <summary>The closest collider along a capsule sweep, in fraction of the requested displacement.</summary>
internal readonly record struct CapsuleSweepHit(
    float Fraction, Vector3 Location, Vector3 Normal, CollidableReference Collidable, bool StartsOverlapping, bool IsCharacter);
