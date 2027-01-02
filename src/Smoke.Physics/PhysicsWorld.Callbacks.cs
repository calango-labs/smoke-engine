using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Physics;

public sealed partial class PhysicsWorld
{
    private readonly struct ContactCallbacks(PhysicsWorld world) : INarrowPhaseCallbacks
    {
        public readonly void Initialize(Simulation simulation) { }
        public readonly void Dispose() { }

        public readonly bool AllowContactGeneration(int workerIndex, CollidableReference a,
            CollidableReference b, ref float speculativeMargin)
        {
            var filterA = world.GetFilter(a);
            var filterB = world.GetFilter(b);
            if (!filterA.CollidesWith(in filterB))
                return false;

            if (world._triggerColliderCount > 0 &&
                ((filterA.Layer & CollisionLayer.Trigger) != 0 || (filterB.Layer & CollisionLayer.Trigger) != 0))
            {
                if (a.Mobility == CollidableMobility.Static && b.Mobility == CollidableMobility.Static)
                    return false;
                speculativeMargin = 0f;
                return true;
            }

            if (a.Mobility != CollidableMobility.Dynamic && b.Mobility != CollidableMobility.Dynamic)
                return false;
            if (world._usesContinuousCollision)
                world.ExtendContinuousMargin(a, b, ref speculativeMargin);
            return true;
        }

        public readonly bool AllowContactGeneration(int workerIndex, CollidablePair pair,
            int childIndexA, int childIndexB) => true;

        public readonly bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair,
            ref TManifold manifold, out PairMaterialProperties pairMaterial)
            where TManifold : unmanaged, IContactManifold<TManifold>
        {
            var filterA = world.GetFilter(pair.A);
            var filterB = world.GetFilter(pair.B);
            if (world._triggerColliderCount > 0 &&
                ((filterA.Layer & CollisionLayer.Trigger) != 0 || (filterB.Layer & CollisionLayer.Trigger) != 0))
            {
                pairMaterial = default;
                world.TryRecordTriggerOverlap(pair, ref manifold);
                return false;
            }

            // Sample vehicle impacts before character push so suppressed vehicle-character pairs do not also
            // enqueue a kinematic character push displacement on top of combat knockback.
            if (world._vehicleContactTracker is { } vehicleTracker)
            {
                var suppress = typeof(TManifold) == typeof(ConvexContactManifold)
                    ? vehicleTracker.CollectConvex(workerIndex, pair, ref Unsafe.As<TManifold, ConvexContactManifold>(ref manifold))
                    : vehicleTracker.CollectNonconvex(workerIndex, pair, ref Unsafe.As<TManifold, NonconvexContactManifold>(ref manifold));
                if (suppress)
                {
                    pairMaterial = default;
                    return false;
                }
            }
            var softPropContact = world._characterContacts is { Count: > 0 } && world.CollectCharacterPush(pair, ref manifold);
            var friction = CollisionFilter.ResolveFriction(filterA.SurfaceMaterial, filterB.SurfaceMaterial);
            var maxRecoveryVelocity = softPropContact ? 10f : 2f;
            if (filterA.SeparatesGently || filterB.SeparatesGently)
                maxRecoveryVelocity = 0.5f;

            // Cap lateral friction and recovery speed on shallow lateral vehicle contacts so scraping glides smoothly.
            if (world._vehicleBodyCount > 0 && manifold.Count > 0)
            {
                var isVehicleVsStatic =
                    (filterA.VehicleResistance == VehicleContactResistance.Vehicle && pair.B.Mobility == CollidableMobility.Static) ||
                    (filterB.VehicleResistance == VehicleContactResistance.Vehicle && pair.A.Mobility == CollidableMobility.Static);
                var isVehicleVsVehicle =
                    filterA.VehicleResistance == VehicleContactResistance.Vehicle &&
                    filterB.VehicleResistance == VehicleContactResistance.Vehicle;
                if (isVehicleVsStatic || isVehicleVsVehicle)
                {
                    manifold.GetContact(0, out _, out var contactNormal, out _, out _);
                    if (MathF.Abs(contactNormal.Y) < 0.45f)
                    {
                        friction = MathF.Min(friction, isVehicleVsStatic ? 0.12f : 0.20f);
                        maxRecoveryVelocity = MathF.Min(maxRecoveryVelocity, 1.2f);
                    }
                }
            }

            var spring = world._usesContinuousCollision && world.IsFastContinuousImpact(pair, ref manifold)
                ? world.FastImpactSpring
                : new SpringSettings(30f, 1f);
            pairMaterial = new PairMaterialProperties(friction, maxRecoveryVelocity, spring);
            return true;
        }

        public readonly bool ConfigureContactManifold(int workerIndex, CollidablePair pair, int childIndexA,
            int childIndexB, ref ConvexContactManifold manifold) => true;
    }

    private struct GravityCallbacks(Vector3 gravity) : IPoseIntegratorCallbacks
    {
        private readonly Vector3 _gravity = gravity;
        private Vector3Wide _gravityWide;

        public readonly AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;
        public readonly bool AllowSubstepsForUnconstrainedBodies => false;
        public readonly bool IntegrateVelocityForKinematics => false;
        public readonly void Initialize(Simulation simulation) { }
        public void PrepareForIntegration(float dt) => _gravityWide = Vector3Wide.Broadcast(_gravity);

        public readonly void IntegrateVelocity(Vector<int> bodyIndices, Vector3Wide position, QuaternionWide orientation,
            BodyInertiaWide localInertia, Vector<int> integrationMask, int workerIndex, Vector<float> dt,
            ref BodyVelocityWide velocity)
        {
            velocity.Linear += _gravityWide * dt;
        }
    }
}
