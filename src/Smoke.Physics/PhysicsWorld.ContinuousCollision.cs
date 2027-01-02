using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Physics;

public sealed partial class PhysicsWorld
{
    private const float ContinuousSpeculativeMargin = 0.1f;

    // Bepu forces the sweep to advance by at least this time and may skip any overlap that lasts less. Its defaults of
    // one millisecond skip 10 cm at 100 m/s, and can also report a hit so deep that the contact faces the far side.
    private const float ContinuousSweepResolution = 1e-6f;

    // The default two iterations leave part of the speed of a face impact, which has several contacts, unsolved.
    private const int FastImpactVelocityIterationCount = 8;

    private const int MaximumManifoldContactCount = NonconvexContactManifold.MaximumContactCount;

    // Set by the first body with continuous collision, so worlds without one skip all the work in this file.
    private bool _usesContinuousCollision;
    private bool _fastImpactInStep;
    private float _stepSeconds;

    private CollidableDescription CreateDynamicCollidable(TypedIndex shape, bool continuousCollision)
    {
        if (!continuousCollision)
            return new CollidableDescription(shape);

        if (!_usesContinuousCollision)
        {
            _usesContinuousCollision = true;
            _simulation.Solver.VelocityIterationScheduler = _ =>
                Volatile.Read(ref _fastImpactInStep) ? Math.Max(VelocityIterationCount, FastImpactVelocityIterationCount) : 0;
        }

        return new CollidableDescription(shape, ContinuousSpeculativeMargin,
            ContinuousDetection.Continuous(ContinuousSweepResolution, ContinuousSweepResolution));
    }

    /// <summary>
    /// Bepu limits the sweep against the children of a mesh or compound to a fraction of the step, so it misses most of
    /// them. Speculative contacts over the whole displacement replace the sweep for those pairs.
    /// </summary>
    private void ExtendContinuousMargin(CollidableReference a, CollidableReference b, ref float speculativeMargin)
    {
        GetContinuousState(a, out var shapeA, out var continuousA, out var velocityA, out var radiusA);
        GetContinuousState(b, out var shapeB, out var continuousB, out var velocityB, out var radiusB);
        if (!continuousA && !continuousB || !HasChildren(shapeA) && !HasChildren(shapeB))
            return;

        var speed = (velocityA.Linear - velocityB.Linear).Length() +
            velocityA.Angular.Length() * radiusA + velocityB.Angular.Length() * radiusB;
        speculativeMargin = MathF.Max(speculativeMargin, speed * _stepSeconds);
    }

    /// <summary>
    /// Returns whether a pair with continuous collision would touch in this step at a speed the regular contact spring
    /// cannot stop, and keeps the middle of its bodies out of the surface when it does.
    /// </summary>
    private bool IsFastContinuousImpact<TManifold>(CollidablePair pair, ref TManifold manifold)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        if (manifold.Count == 0)
            return false;
        GetContinuousState(pair.A, out _, out var continuousA, out var velocityA, out _);
        GetContinuousState(pair.B, out _, out var continuousB, out var velocityB, out _);
        if (!continuousA && !continuousB)
            return false;

        var offsetB = pair.B.Mobility == CollidableMobility.Static
            ? _simulation.Statics[pair.B.StaticHandle].Pose.Position
            : _simulation.Bodies[pair.B.BodyHandle].Pose.Position;
        offsetB -= _simulation.Bodies[pair.A.BodyHandle].Pose.Position;

        // What the spring lets through only matters next to the size of the body: it is harmless until it can carry the
        // center past a surface.
        var fastDisplacement = ContinuousSpeculativeMargin;
        if (continuousA)
            fastDisplacement = MathF.Min(fastDisplacement, GetInnerRadius(pair.A) * 0.25f);
        if (continuousB)
            fastDisplacement = MathF.Min(fastDisplacement, GetInnerRadius(pair.B) * 0.25f);
        for (var i = 0; i < manifold.Count; i++)
        {
            // Normals point from B to A.
            manifold.GetContact(i, out var offset, out var normal, out var depth, out _);
            var approach = velocityB.Linear + Vector3.Cross(velocityB.Angular, offset - offsetB) -
                velocityA.Linear - Vector3.Cross(velocityA.Angular, offset);
            var closing = Vector3.Dot(approach, normal) * _stepSeconds;
            if (closing > fastDisplacement && depth + closing > 0f)
            {
                if (continuousA)
                    AddInnerSphereContact(pair.A, pair.B, Vector3.Zero, normal, depth, normal, -approach, ref manifold);
                if (continuousB)
                    AddInnerSphereContact(pair.B, pair.A, offsetB, normal, depth, -normal, approach, ref manifold);
                if (manifold.Count > 1)
                    Volatile.Write(ref _fastImpactInStep, true);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A tilted body hits with a corner or an end, which stops while the rest swings through the surface within the same
    /// step. A contact for the largest sphere inside the body stops its center as well.
    /// </summary>
    private void AddInnerSphereContact<TManifold>(CollidableReference body, CollidableReference other, Vector3 center,
        Vector3 normal, float depth, Vector3 outward, Vector3 relativeVelocity, ref TManifold manifold)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        var reference = _simulation.Bodies[body.BodyHandle];
        ref var pose = ref reference.Pose;
        var shape = reference.Collidable.Shape;
        float extent;
        var innerRadius = GetInnerRadius(body);
        if (shape.Type == Box.Id)
        {
            ref var box = ref _simulation.Shapes.GetShape<Box>(shape.Index);
            var local = Vector3.Abs(Vector3.Transform(outward, Quaternion.Conjugate(pose.Orientation)));
            extent = Vector3.Dot(local, new Vector3(box.HalfWidth, box.HalfHeight, box.HalfLength));
        }
        else if (shape.Type == Capsule.Id)
        {
            ref var capsule = ref _simulation.Shapes.GetShape<Capsule>(shape.Index);
            extent = innerRadius + capsule.HalfLength * MathF.Abs(Vector3.Dot(outward, Vector3.Transform(Vector3.UnitY, pose.Orientation)));
        }
        else
        {
            return;
        }

        // A body that only clips an edge, with its center passing by, must be free to spin past it.
        var bounds = other.Mobility == CollidableMobility.Static
            ? _simulation.Statics[other.StaticHandle].BoundingBox
            : _simulation.Bodies[other.BodyHandle].BoundingBox;
        if (!RayTouchesBounds(pose.Position, relativeVelocity, bounds.Min, bounds.Max))
            return;

        var inner = new Contact
        {
            Offset = center - outward * innerRadius,
            Depth = depth - (extent - innerRadius),
            Normal = normal,
            FeatureId = int.MinValue,
        };
        // The solver handles contacts in order, so the last one holds exactly even when the others have not converged.
        var slot = manifold.Count;
        if (slot == MaximumManifoldContactCount)
        {
            var shallowest = float.MaxValue;
            slot = -1;
            for (var i = 0; i < MaximumManifoldContactCount; i++)
            {
                manifold.GetContact(i, out var candidate);
                if (candidate.Depth < shallowest && Vector3.Dot(candidate.Normal, normal) > 0.99f)
                {
                    shallowest = candidate.Depth;
                    slot = i;
                }
            }

            if (slot < 0)
                return;
            manifold.GetContact(MaximumManifoldContactCount - 1, out var last);
            manifold[slot] = last;
            slot = MaximumManifoldContactCount - 1;
        }
        else if (typeof(TManifold) == typeof(ConvexContactManifold))
        {
            Unsafe.As<TManifold, ConvexContactManifold>(ref manifold).Count++;
        }
        else
        {
            Unsafe.As<TManifold, NonconvexContactManifold>(ref manifold).Count++;
        }

        manifold[slot] = inner;
    }

    /// <summary>Returns the radius of the largest sphere inside a body. Compounds may be hollow, so they use a fixed size.</summary>
    private float GetInnerRadius(CollidableReference body)
    {
        var shape = _simulation.Bodies[body.BodyHandle].Collidable.Shape;
        switch (shape.Type)
        {
            case Sphere.Id:
                return _simulation.Shapes.GetShape<Sphere>(shape.Index).Radius;
            case Capsule.Id:
                return _simulation.Shapes.GetShape<Capsule>(shape.Index).Radius;
            case Box.Id:
                ref var box = ref _simulation.Shapes.GetShape<Box>(shape.Index);
                return MathF.Min(box.HalfWidth, MathF.Min(box.HalfHeight, box.HalfLength));
            default:
                return ContinuousSpeculativeMargin;
        }
    }

    private static bool RayTouchesBounds(Vector3 start, Vector3 direction, Vector3 min, Vector3 max)
    {
        float enter = 0f, exit = float.MaxValue;
        for (var axis = 0; axis < 3; axis++)
        {
            if (MathF.Abs(direction[axis]) < 1e-12f)
            {
                if (start[axis] < min[axis] || start[axis] > max[axis])
                    return false;
                continue;
            }

            var first = (min[axis] - start[axis]) / direction[axis];
            var second = (max[axis] - start[axis]) / direction[axis];
            enter = MathF.Max(enter, MathF.Min(first, second));
            exit = MathF.Min(exit, MathF.Max(first, second));
        }

        return enter <= exit;
    }

    // The regular contact spring lets about 15% of the speed through each substep, which is enough to put a fast body
    // past the middle of a thin wall. This one is stiff enough to remove it at any step length.
    private SpringSettings FastImpactSpring => new(100f / _stepSeconds, 1f);

    private static bool HasChildren(TypedIndex shape) => shape.Type is Mesh.Id or Compound.Id or BigCompound.Id;

    private unsafe void GetContinuousState(CollidableReference reference, out TypedIndex shape, out bool continuous,
        out BodyVelocity velocity, out float radius)
    {
        if (reference.Mobility == CollidableMobility.Static)
        {
            shape = _simulation.Statics[reference.StaticHandle].Shape;
            continuous = false;
            velocity = default;
            radius = 0f;
            return;
        }

        var body = _simulation.Bodies[reference.BodyHandle];
        ref var collidable = ref body.Collidable;
        shape = collidable.Shape;
        continuous = collidable.Continuity.Mode == ContinuousDetectionMode.Continuous;
        velocity = body.Velocity;
        var bounds = body.BoundingBox;
        radius = (bounds.Max - bounds.Min).Length() * 0.5f;
    }
}
