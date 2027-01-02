using BepuPhysics;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuPhysics.Constraints.Contact;
using BepuUtilities;
using System.Numerics;

namespace Smoke.Physics;

/// <summary>Receives the contacts the solver holds, on the physics thread. Callbacks must leave the world unchanged.</summary>
public interface IContactVisitor
{
    /// <summary>A point where two colliders touch.</summary>
    /// <param name="point">The world position.</param>
    /// <param name="normal">Unit direction that pushes the first body away from the second.</param>
    /// <param name="depth">Overlap in metres. Negative when the surfaces are only about to touch.</param>
    void Contact(Vector3 point, Vector3 normal, float depth);
}

public sealed partial class PhysicsWorld
{
    /// <summary>Visits the contacts of rigid bodies near <paramref name="observer"/> as the last step left them.</summary>
    /// <remarks>It only reads the solver. Contact events, such as <see cref="VehicleController.DrainContacts"/>, stay for the game, and a world
    /// that never calls it does no extra work. Characters move by sweeps and have no contacts here, except for their contact proxies.</remarks>
    public void VisitContacts(IContactVisitor visitor, Vector3 observer, float range)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var handle in _bodyIds.Keys)
        {
            var body = _simulation.Bodies.GetBodyReference(handle);
            if (!Intersects(body.BoundingBox, observer - new Vector3(range), observer + new Vector3(range)))
                continue;
            ref var constraints = ref body.Constraints;
            for (var i = 0; i < constraints.Count; i++)
            {
                var extractor = new ContactExtractor(this, handle, visitor);
                _simulation.NarrowPhase.TryExtractSolverContactData(constraints[i].ConnectingConstraintHandle, ref extractor);
            }
        }
    }

    private readonly struct ContactExtractor(PhysicsWorld world, BodyHandle visited, IContactVisitor visitor) : ISolverContactDataExtractor
    {
        public void ConvexOneBody<TPrestep, TAccumulatedImpulses>(BodyHandle bodyHandle, ref TPrestep prestep, ref TAccumulatedImpulses impulses)
            where TPrestep : struct, IConvexContactPrestep<TPrestep>
            where TAccumulatedImpulses : struct, IConvexContactAccumulatedImpulses<TAccumulatedImpulses> =>
            Convex(bodyHandle, ref prestep);

        public void ConvexTwoBody<TPrestep, TAccumulatedImpulses>(BodyHandle bodyHandleA, BodyHandle bodyHandleB, ref TPrestep prestep, ref TAccumulatedImpulses impulses)
            where TPrestep : struct, ITwoBodyConvexContactPrestep<TPrestep>
            where TAccumulatedImpulses : struct, IConvexContactAccumulatedImpulses<TAccumulatedImpulses>
        {
            if (IsFirstVisit(bodyHandleA))
                Convex(bodyHandleA, ref prestep);
        }

        public void NonconvexOneBody<TPrestep, TAccumulatedImpulses>(BodyHandle bodyHandle, ref TPrestep prestep, ref TAccumulatedImpulses impulses)
            where TPrestep : struct, INonconvexContactPrestep<TPrestep>
            where TAccumulatedImpulses : struct, INonconvexContactAccumulatedImpulses<TAccumulatedImpulses> =>
            Nonconvex(bodyHandle, ref prestep);

        public void NonconvexTwoBody<TPrestep, TAccumulatedImpulses>(BodyHandle bodyHandleA, BodyHandle bodyHandleB, ref TPrestep prestep, ref TAccumulatedImpulses impulses)
            where TPrestep : struct, ITwoBodyNonconvexContactPrestep<TPrestep>
            where TAccumulatedImpulses : struct, INonconvexContactAccumulatedImpulses<TAccumulatedImpulses>
        {
            if (IsFirstVisit(bodyHandleA))
                Nonconvex(bodyHandleA, ref prestep);
        }

        // Both bodies of a pair hold the constraint. The first one reports it, unless only the second is visited.
        private bool IsFirstVisit(BodyHandle first) => first == visited || !world._bodyIds.ContainsKey(first);

        private void Convex<TPrestep>(BodyHandle body, ref TPrestep prestep) where TPrestep : struct, IConvexContactPrestep<TPrestep>
        {
            var origin = world._simulation.Bodies.GetBodyReference(body).Pose.Position;
            Vector3Wide.ReadFirst(TPrestep.GetNormal(ref prestep), out var normal);
            for (var i = 0; i < TPrestep.ContactCount; i++)
            {
                ref var contact = ref TPrestep.GetContact(ref prestep, i);
                Vector3Wide.ReadFirst(contact.OffsetA, out var offset);
                visitor.Contact(origin + offset, normal, contact.Depth[0]);
            }
        }

        private void Nonconvex<TPrestep>(BodyHandle body, ref TPrestep prestep) where TPrestep : struct, INonconvexContactPrestep<TPrestep>
        {
            var origin = world._simulation.Bodies.GetBodyReference(body).Pose.Position;
            for (var i = 0; i < TPrestep.ContactCount; i++)
            {
                ref var contact = ref TPrestep.GetContact(ref prestep, i);
                Vector3Wide.ReadFirst(contact.Offset, out var offset);
                Vector3Wide.ReadFirst(contact.Normal, out var normal);
                visitor.Contact(origin + offset, normal, contact.Depth[0]);
            }
        }
    }
}
