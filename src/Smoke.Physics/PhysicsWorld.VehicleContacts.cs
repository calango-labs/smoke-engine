using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuUtilities;
using System.Numerics;

namespace Smoke.Physics;

public sealed partial class PhysicsWorld
{
    private readonly Dictionary<BodyHandle, VehicleContactBuffer> _vehicleContacts = new();
    private readonly record struct RagdollFlingEvent(BodyHandle Bone, Vector3 Impulse);
    private readonly List<RagdollFlingEvent>[] _ragdollFlingsByWorker = [];
    private float _vehicleContactStepSeconds;

    internal VehicleContactBuffer TrackVehicleContacts(PhysicsBodyId chassis)
    {
        var contacts = new VehicleContactBuffer(_threadDispatcher.ThreadCount);
        _vehicleContacts.Add(RequireBody(chassis), contacts);
        return contacts;
    }

    private void BeginVehicleContacts(float deltaSeconds)
    {
        _vehicleContactStepSeconds = deltaSeconds;
        foreach (var buffer in _vehicleContacts.Values)
            buffer.Reset();
        for (var i = 0; i < _ragdollFlingsByWorker.Length; i++)
            _ragdollFlingsByWorker[i].Clear();
    }

    private void FlushRagdollFlings()
    {
        for (var i = 0; i < _ragdollFlingsByWorker.Length; i++)
        {
            var list = _ragdollFlingsByWorker[i];
            for (var j = 0; j < list.Count; j++)
            {
                var fling = list[j];
                if (_simulation.Bodies.BodyExists(fling.Bone))
                {
                    var bone = _simulation.Bodies.GetBodyReference(fling.Bone);
                    if (!bone.Kinematic)
                    {
                        bone.Awake = true;
                        bone.ApplyLinearImpulse(fling.Impulse);
                    }
                }
            }
            list.Clear();
        }
    }

    private bool CollectVehicleContacts<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        if (_vehicleContacts.Count == 0)
            return false;
        var suppressSolver = false;
        if (pair.A.Mobility == CollidableMobility.Dynamic &&
            _vehicleContacts.TryGetValue(pair.A.BodyHandle, out var a))
            suppressSolver |= CollectVehicleContacts(workerIndex, pair.A, pair.B, true, a, ref manifold);
        if (pair.B.Mobility == CollidableMobility.Dynamic &&
            _vehicleContacts.TryGetValue(pair.B.BodyHandle, out var b))
            suppressSolver |= CollectVehicleContacts(workerIndex, pair.B, pair.A, false, b, ref manifold);
        return suppressSolver;
    }

    private bool CollectVehicleContacts<TManifold>(int workerIndex, CollidableReference chassis, CollidableReference other, bool chassisIsA,
        VehicleContactBuffer buffer, ref TManifold manifold)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        var body = _simulation.Bodies.GetBodyReference(chassis.BodyHandle);
        var inverseMass = body.LocalInertia.InverseMass;
        var inverseOrientation = Quaternion.Conjugate(body.Pose.Orientation);
        var aPosition = body.Pose.Position;
        var otherPosition = Vector3.Zero;
        var otherOrientation = Quaternion.Identity;
        var otherVelocity = default(BodyVelocity);
        var otherInverseMass = 0f;
        var otherInverseInertia = default(Symmetric3x3);
        var otherHasRotationalInertia = false;
        var otherFilter = GetFilter(other);
        var resistance = otherFilter.VehicleResistance;
        var otherBody = default(PhysicsBodyId);
        var otherStatic = default(PhysicsStaticId);
        CharacterController? character = null;

        if (other.Mobility == CollidableMobility.Static)
        {
            otherPosition = _simulation.Statics.GetStaticReference(other.StaticHandle).Pose.Position;
            if (_statics.TryGetValue(other.StaticHandle, out var record))
                otherStatic = record.Id;
        }
        else
        {
            var reference = _simulation.Bodies.GetBodyReference(other.BodyHandle);
            otherPosition = reference.Pose.Position;
            otherOrientation = reference.Pose.Orientation;
            otherVelocity = reference.Velocity;
            otherInverseMass = reference.LocalInertia.InverseMass;
            otherInverseInertia = reference.LocalInertia.InverseInertiaTensor;
            otherHasRotationalInertia = other.Mobility == CollidableMobility.Dynamic && otherInverseMass > 0f;
            _bodyIds.TryGetValue(other.BodyHandle, out otherBody);
            if (other.Mobility == CollidableMobility.Kinematic &&
                _characterContacts.TryGetValue(other.BodyHandle, out var proxy))
            {
                resistance = VehicleContactResistance.Character;
                character = proxy.Controller;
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
            var relativePoint = point - body.Pose.Position;
            var outwardNormal = chassisIsA ? -normal : normal;
            var otherRelPoint = point - otherPosition;
            var relativeVelocity = body.Velocity.Linear + Vector3.Cross(body.Velocity.Angular, relativePoint) -
                otherVelocity.Linear - Vector3.Cross(otherVelocity.Angular, otherRelPoint);
            var closing = Vector3.Dot(relativeVelocity, outwardNormal);
            if (closing < 0.5f || depth + closing * _vehicleContactStepSeconds < -1e-4f)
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
                AngularEffectiveInverseMass(relativePoint, outwardNormal, inverseOrientation, in body.LocalInertia.InverseInertiaTensor);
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
