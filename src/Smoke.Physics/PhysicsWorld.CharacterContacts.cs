using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using System.Numerics;

namespace Smoke.Physics;

public sealed partial class PhysicsWorld
{
    private Dictionary<BodyHandle, CharacterContact>? _characterContacts;
    private float _characterContactDeltaSeconds;

    private sealed class CharacterContact(float radius, CharacterController controller)
    {
        public readonly Lock Sync = new();
        public readonly CharacterController Controller = controller;
        public readonly float MaxDisplacement = radius * 0.5f;
        public Vector3 Displacement;
        public float Distance;
    }

    internal BodyHandle AddCharacterProxy(in Capsule capsule, Vector3 center, CharacterController controller)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var contact = new CharacterContact(capsule.Radius, controller);
        _characterContacts ??= new Dictionary<BodyHandle, CharacterContact>();
        _characterContacts.EnsureCapacity(_characterContacts.Count + 1);
        var shape = _simulation.Shapes.Add(capsule);
        BodyHandle? body = null;
        try
        {
            var handle = _simulation.Bodies.Add(BodyDescription.CreateKinematic(new RigidPose(center),
                new CollidableDescription(shape), new BodyActivityDescription(-1f)));
            body = handle;
            _characterContacts.Add(handle, contact);
            SetBodyFilter(handle, CollisionFilter.DefaultCharacter);
            return handle;
        }
        catch
        {
            if (body is { } handle)
                _simulation.Bodies.Remove(handle);
            _simulation.Shapes.Remove(shape);
            throw;
        }
    }

    internal void ResizeCharacterProxy(BodyHandle handle, Capsule capsule, Vector3 center)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // AddCharacterProxy owns a unique shape for the lifetime of this body.
        var body = _simulation.Bodies.GetBodyReference(handle);
        _simulation.Shapes.GetShape<Capsule>(body.Collidable.Shape.Index) = capsule;
        MoveCharacterProxy(handle, center, body.Velocity.Linear);
    }

    /// <param name="velocity">Moves the proxy during the next world step only, see <see cref="CompleteCharacterSteps"/>.</param>
    internal void MoveCharacterProxy(BodyHandle handle, Vector3 center, Vector3 velocity = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var body = _simulation.Bodies.GetBodyReference(handle);
        body.Awake = true;
        body.Pose.Position = center;
        body.Velocity.Linear = velocity;
        body.UpdateBounds();
    }

    internal void SetCharacterProxyEnabled(BodyHandle handle, bool enabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SetBodyFilter(handle, enabled
            ? CollisionFilter.DefaultCharacter
            : new CollisionFilter(CollisionLayer.None, CollisionLayer.None));
        if (!enabled && _characterContacts is not null && _characterContacts.TryGetValue(handle, out var contact))
        {
            contact.Displacement = Vector3.Zero;
            contact.Distance = 0f;
        }
    }

    /// <summary>Reads the pose and velocity of a body that can carry a character. Fails for removed and dynamic bodies.</summary>
    internal bool TryGetKinematicMotion(PhysicsBodyId body, out RigidPose pose, out BodyVelocity velocity)
    {
        if (IsBodyValid(body))
        {
            var reference = _simulation.Bodies.GetBodyReference(new BodyHandle(body.Handle));
            if (reference.Kinematic)
            {
                pose = reference.Pose;
                velocity = reference.Velocity;
                return true;
            }
        }

        pose = default;
        velocity = default;
        return false;
    }

    internal Vector3 TakeCharacterPush(BodyHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var contact = _characterContacts![handle];
        var displacement = contact.Displacement;
        contact.Displacement = Vector3.Zero;
        contact.Distance = 0;
        return displacement;
    }

    internal void RemoveCharacterProxy(BodyHandle handle)
    {
        if (_disposed || _characterContacts is null || !_characterContacts.Remove(handle))
            return;
        RemoveBodyFilter(handle);
        var shape = _simulation.Bodies.GetBodyReference(handle).Collidable.Shape;
        _simulation.Bodies.Remove(handle);
        _simulation.Shapes.Remove(shape);
    }

    private void BeginCharacterContacts(float deltaSeconds)
    {
        if (_characterContacts is not { Count: > 0 } contacts)
            return;
        _characterContactDeltaSeconds = deltaSeconds;
        foreach (var contact in contacts.Values)
        {
            contact.Displacement = Vector3.Zero;
            contact.Distance = 0;
        }
    }

    private void CompleteCharacterSteps()
    {
        foreach (var contact in _characterContacts!.Values)
            contact.Controller.CompleteWorldStep();
    }

    private bool CollectCharacterPush<TManifold>(CollidablePair pair, ref TManifold manifold)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        if (_characterContacts is not { Count: > 0 } contacts)
            return false;
        var characterIsA = pair.A.Mobility == CollidableMobility.Kinematic;
        var character = characterIsA ? pair.A : pair.B;
        var other = characterIsA ? pair.B : pair.A;
        if (character.Mobility != CollidableMobility.Kinematic || other.Mobility != CollidableMobility.Dynamic ||
            !contacts.TryGetValue(character.BodyHandle, out var contact))
            return false;

        var layer = GetFilter(other).Layer;
        if ((layer & (CollisionLayer.Deformable | CollisionLayer.DeformableRope)) != 0)
            return (layer & CollisionLayer.Deformable) != 0;

        var body = _simulation.Bodies.GetBodyReference(other.BodyHandle);
        var proxy = _simulation.Bodies.GetBodyReference(character.BodyHandle);
        var offsetA = characterIsA ? proxy.Pose.Position - body.Pose.Position : Vector3.Zero;
        for (var index = 0; index < manifold.Count; index++)
        {
            manifold.GetContact(index, out var offset, out var normal, out var depth, out _);
            // Bepu's normal points from B to A. Convert it to the direction from the dynamic body into the character.
            if (!characterIsA)
                normal = -normal;
            var contactVelocity = body.Velocity.Linear + Vector3.Cross(body.Velocity.Angular, offset + offsetA) - proxy.Velocity.Linear;
            var approach = Vector3.Dot(contactVelocity, normal);
            if (approach <= 0)
                continue;

            // Negative depth is the gap at a speculative contact. Use only the travel after crossing that gap.
            var distance = MathF.Max(0, depth + approach * _characterContactDeltaSeconds);
            lock (contact.Sync)
            {
                if (distance <= contact.Distance)
                    continue;
                contact.Distance = distance;
                contact.Displacement = normal * MathF.Min(distance, contact.MaxDisplacement);
            }
        }
        return false;
    }
}
