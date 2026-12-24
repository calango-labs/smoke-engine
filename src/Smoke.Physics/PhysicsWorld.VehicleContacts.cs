using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuUtilities;
using System.Numerics;

namespace Smoke.Physics;

internal interface IVehicleContactTracker
{
    void BeginStep(float deltaSeconds);
    void FlushPostStep();
    bool CollectConvex(int workerIndex, CollidablePair pair, ref ConvexContactManifold manifold);
    bool CollectNonconvex(int workerIndex, CollidablePair pair, ref NonconvexContactManifold manifold);
    bool Untrack(BodyHandle handle);
    void Clear();
}

internal sealed class VehicleContactTracker : IVehicleContactTracker
{
    private readonly record struct RagdollFlingEvent(BodyHandle Bone, Vector3 Impulse);

    private readonly PhysicsWorld _world;
    private readonly Dictionary<BodyHandle, VehicleContactBuffer> _vehicleContacts = new();
    private readonly List<RagdollFlingEvent>[] _ragdollFlingsByWorker;
    private float _stepSeconds;

    private VehicleContactTracker(PhysicsWorld world, int workerCount)
    {
        _world = world;
        _ragdollFlingsByWorker = new List<RagdollFlingEvent>[workerCount];
        for (var i = 0; i < workerCount; i++)
            _ragdollFlingsByWorker[i] = new List<RagdollFlingEvent>(16);
    }

    internal static VehicleContactBuffer Attach(PhysicsWorld world, PhysicsBodyId chassis)
    {
        var handle = world.RequireBodyForExtension(chassis);
        var tracker = world._vehicleContactTracker as VehicleContactTracker;
        if (tracker is null)
        {
            tracker = new VehicleContactTracker(world, world.WorkerThreadCount);
            world._vehicleContactTracker = tracker;
        }

        var contacts = new VehicleContactBuffer(world.WorkerThreadCount);
        tracker._vehicleContacts.Add(handle, contacts);
        return contacts;
    }

    public void BeginStep(float deltaSeconds)
    {
        _stepSeconds = deltaSeconds;
        foreach (var buffer in _vehicleContacts.Values)
            buffer.Reset();
        for (var i = 0; i < _ragdollFlingsByWorker.Length; i++)
            _ragdollFlingsByWorker[i].Clear();
    }

    public void FlushPostStep()
    {
        for (var i = 0; i < _ragdollFlingsByWorker.Length; i++)
        {
            var list = _ragdollFlingsByWorker[i];
            for (var j = 0; j < list.Count; j++)
            {
                var fling = list[j];
                _world.TryApplyDynamicLinearImpulse(fling.Bone, fling.Impulse);
            }
            list.Clear();
        }
    }

    public bool Untrack(BodyHandle handle)
    {
        _vehicleContacts.Remove(handle);
        if (_vehicleContacts.Count > 0)
            return false;
        Clear();
        return true;
    }

    public void Clear()
    {
        _vehicleContacts.Clear();
        for (var i = 0; i < _ragdollFlingsByWorker.Length; i++)
            _ragdollFlingsByWorker[i].Clear();
    }

    public bool CollectConvex(int workerIndex, CollidablePair pair, ref ConvexContactManifold manifold) =>
        CollectCore(workerIndex, pair, ref manifold);

    public bool CollectNonconvex(int workerIndex, CollidablePair pair, ref NonconvexContactManifold manifold) =>
        CollectCore(workerIndex, pair, ref manifold);

    private bool CollectCore<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        if (_vehicleContacts.Count == 0)
            return false;
        var suppressSolver = false;
        if (pair.A.Mobility == CollidableMobility.Dynamic &&
            _vehicleContacts.TryGetValue(pair.A.BodyHandle, out var a))
            suppressSolver |= CollectForChassis(workerIndex, pair.A, pair.B, true, a, ref manifold);
        if (pair.B.Mobility == CollidableMobility.Dynamic &&
            _vehicleContacts.TryGetValue(pair.B.BodyHandle, out var b))
            suppressSolver |= CollectForChassis(workerIndex, pair.B, pair.A, false, b, ref manifold);
        return suppressSolver;
    }

    private bool CollectForChassis<TManifold>(int workerIndex, CollidableReference chassis, CollidableReference other, bool chassisIsA,
        VehicleContactBuffer buffer, ref TManifold manifold)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        _world.ReadVehicleContactChassis(chassis.BodyHandle, out var aPosition, out var chassisOrientation,
            out var chassisVelocity, out var inverseMass, out var chassisLocalInverseInertia);
        var inverseOrientation = Quaternion.Conjugate(chassisOrientation);
        var chassisPosition = aPosition;
        var otherPosition = Vector3.Zero;
        var otherOrientation = Quaternion.Identity;
        var otherVelocity = default(BodyVelocity);
        var otherInverseMass = 0f;
        var otherInverseInertia = default(Symmetric3x3);
        var otherHasRotationalInertia = false;
        var otherFilter = _world.GetFilter(other);
        var resistance = otherFilter.VehicleResistance;
        var otherBody = default(PhysicsBodyId);
        var otherStatic = default(PhysicsStaticId);
        CharacterController? character = null;

        if (other.Mobility == CollidableMobility.Static)
        {
            _world.ReadStaticForVehicleContact(other.StaticHandle, out otherPosition, out otherStatic);
        }
        else
        {
            _world.ReadBodyForVehicleContact(other, out otherPosition, out otherOrientation, out otherVelocity,
                out otherInverseMass, out otherInverseInertia, out otherHasRotationalInertia, out otherBody,
                out var characterOverride);
            if (characterOverride is not null)
            {
                resistance = VehicleContactResistance.Character;
                character = characterOverride;
                otherInverseMass = 1f / character.Settings.VehicleContactMassKg;
                otherVelocity.Linear = character.State.Velocity;
                otherHasRotationalInertia = false;
            }
        }

        var isRagdoll = otherFilter.Layer == CollisionLayer.Ragdoll && other.Mobility == CollidableMobility.Dynamic;
        if (!chassisIsA)
            aPosition = otherPosition;
        var mass = otherInverseMass > 0f ? 1f / otherInverseMass : float.PositiveInfinity;
        var maxRagdollClosing = 0f;
        var ragdollFlingNormal = Vector3.Zero;
        for (var index = 0; index < manifold.Count; index++)
        {
            manifold.GetContact(index, out var offset, out var normal, out var depth, out _);
            var point = aPosition + offset;
            var relativePoint = point - chassisPosition;
            var outwardNormal = chassisIsA ? -normal : normal;
            var otherRelPoint = point - otherPosition;
            var relativeVelocity = chassisVelocity.Linear + Vector3.Cross(chassisVelocity.Angular, relativePoint) -
                otherVelocity.Linear - Vector3.Cross(otherVelocity.Angular, otherRelPoint);
            var closing = Vector3.Dot(relativeVelocity, outwardNormal);
            if (closing < 0.5f || depth + closing * _stepSeconds < -1e-4f)
                continue;

            if (isRagdoll)
            {
                if (closing > maxRagdollClosing)
                {
                    maxRagdollClosing = closing;
                    ragdollFlingNormal = outwardNormal;
                }
                continue;
            }

            var effectiveInvMass = inverseMass + otherInverseMass +
                AngularEffectiveInverseMass(relativePoint, outwardNormal, inverseOrientation, in chassisLocalInverseInertia);
            if (otherHasRotationalInertia)
            {
                effectiveInvMass += AngularEffectiveInverseMass(
                    otherRelPoint, outwardNormal, Quaternion.Conjugate(otherOrientation), in otherInverseInertia);
            }

            var estimatedImpulse = closing / MathF.Max(effectiveInvMass, 1e-6f);
            var contact = new VehicleContact(Vector3.Transform(relativePoint, inverseOrientation),
                Vector3.Transform(outwardNormal, inverseOrientation), point, outwardNormal,
                closing, estimatedImpulse, mass, resistance, otherBody, otherStatic, character);
            buffer.Record(workerIndex, other.Packed, in contact);
        }

        if (isRagdoll)
        {
            if (maxRagdollClosing > 0.5f && (uint)workerIndex < (uint)_ragdollFlingsByWorker.Length && float.IsFinite(mass))
            {
                var flingDir = Vector3.Normalize(ragdollFlingNormal + Vector3.UnitY * 0.45f);
                var flingSpeed = Math.Clamp(maxRagdollClosing * 0.65f, 2f, 18f);
                _ragdollFlingsByWorker[workerIndex].Add(new(other.BodyHandle, flingDir * (flingSpeed * mass)));
            }
            return true;
        }

        return resistance is VehicleContactResistance.PassThroughLight or VehicleContactResistance.Character;
    }

    private static float AngularEffectiveInverseMass(Vector3 relativePoint, Vector3 normal, Quaternion inverseOrientation,
        in Symmetric3x3 localInverseInertia)
    {
        var rCrossN = Vector3.Cross(relativePoint, normal);
        var local = Vector3.Transform(rCrossN, inverseOrientation);
        var ix = local.X * localInverseInertia.XX + local.Y * localInverseInertia.YX + local.Z * localInverseInertia.ZX;
        var iy = local.X * localInverseInertia.YX + local.Y * localInverseInertia.YY + local.Z * localInverseInertia.ZY;
        var iz = local.X * localInverseInertia.ZX + local.Y * localInverseInertia.ZY + local.Z * localInverseInertia.ZZ;
        return MathF.Max(0f, local.X * ix + local.Y * iy + local.Z * iz);
    }
}

public sealed partial class PhysicsWorld
{
    internal IVehicleContactTracker? _vehicleContactTracker;

    internal BodyHandle RequireBodyForExtension(PhysicsBodyId body) => RequireBody(body);

    internal void TryApplyDynamicLinearImpulse(BodyHandle boneHandle, Vector3 impulse)
    {
        if (!_simulation.Bodies.BodyExists(boneHandle))
            return;
        var bone = _simulation.Bodies.GetBodyReference(boneHandle);
        if (bone.Kinematic)
            return;
        bone.Awake = true;
        bone.ApplyLinearImpulse(impulse);
    }

    internal void ReadVehicleContactChassis(BodyHandle handle, out Vector3 position, out Quaternion orientation,
        out BodyVelocity velocity, out float inverseMass, out Symmetric3x3 localInverseInertia)
    {
        var body = _simulation.Bodies.GetBodyReference(handle);
        position = body.Pose.Position;
        orientation = body.Pose.Orientation;
        velocity = body.Velocity;
        inverseMass = body.LocalInertia.InverseMass;
        localInverseInertia = body.LocalInertia.InverseInertiaTensor;
    }

    internal void ReadStaticForVehicleContact(StaticHandle handle, out Vector3 position, out PhysicsStaticId staticId)
    {
        position = _simulation.Statics.GetStaticReference(handle).Pose.Position;
        staticId = _statics.TryGetValue(handle, out var record) ? record.Id : default;
    }

    internal void ReadBodyForVehicleContact(CollidableReference other, out Vector3 position, out Quaternion orientation,
        out BodyVelocity velocity, out float inverseMass, out Symmetric3x3 inverseInertia,
        out bool hasRotationalInertia, out PhysicsBodyId bodyId, out CharacterController? character)
    {
        var reference = _simulation.Bodies.GetBodyReference(other.BodyHandle);
        position = reference.Pose.Position;
        orientation = reference.Pose.Orientation;
        velocity = reference.Velocity;
        inverseMass = reference.LocalInertia.InverseMass;
        inverseInertia = reference.LocalInertia.InverseInertiaTensor;
        hasRotationalInertia = other.Mobility == CollidableMobility.Dynamic && inverseMass > 0f;
        _bodyIds.TryGetValue(other.BodyHandle, out bodyId);
        character = other.Mobility == CollidableMobility.Kinematic &&
            _characterContacts is { } contacts &&
            contacts.TryGetValue(other.BodyHandle, out var proxy)
                ? proxy.Controller
                : null;
    }
}
