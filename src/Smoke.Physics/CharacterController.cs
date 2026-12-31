using BepuPhysics;
using BepuPhysics.Collidables;
using System.Numerics;

namespace Smoke.Physics;

/// <summary>A kinematic upright capsule that walks, steps, slides and falls through a <see cref="PhysicsWorld"/>.</summary>
/// <remarks>
/// Each <see cref="Step"/> sweeps the capsule against the world's colliders and resolves the move.
/// Opted-in controllers also have a kinematic contact proxy. Dispose the controller to remove that proxy.
/// Step the controllers in a stable order, then the world, from one thread with fixed time steps.
///
/// </remarks>
public sealed class CharacterController : IDisposable
{
    private const int MaxSlideIterations = 4;
    private const int MaxIgnoredOverlaps = 4;
    private const int LiftRefinements = 4;
    private const float MinMoveDistance = 1e-6f;
    private const float MinBackOffCosine = 0.2f;
    private const float SupportProbeInset = 0.02f;
    private const float SupportProbeLift = 0.05f;

    // Surfaces a character can stand on: ragdoll bones, triggers and other characters' proxies do not support it.
    private const CollisionLayer SupportProbeLayers =
        CollisionLayer.All & ~(CollisionLayer.Character | CollisionLayer.Trigger | CollisionLayer.Ragdoll | CollisionLayer.Deformable | CollisionLayer.DeformableRope);

    private readonly PhysicsWorld _world;
    private readonly CharacterControllerSettings _settings;
    private Capsule _queryShape;
    private readonly BodyHandle? _contactProxy;
    private float _centerHeight;
    private readonly float _minGroundNormalY;
    private readonly List<CollidableReference> _ignored = new(MaxIgnoredOverlaps);
    private readonly List<CollidableReference> _pushed = new(MaxSlideIterations);
    private Vector3 _position;
    private float _verticalSpeed;
    private bool _grounded;
    private Vector3 _groundNormal = Vector3.UnitY;
    private Vector3 _velocity;
    private float _liftBudget;
    private bool _disposed;

    /// <param name="world">The world to collide with. The controller uses the Y component of its gravity.</param>
    /// <param name="settings">Validated shape and limits. The controller keeps its own reference.</param>
    /// <param name="feetPosition">The initial bottom of the capsule.</param>
    public CharacterController(PhysicsWorld world, CharacterControllerSettings settings, Vector3 feetPosition)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        _world = world;
        _settings = settings;
        _queryShape = new Capsule(settings.Radius - settings.ContactSkin, settings.Height - 2 * settings.Radius);
        _centerHeight = settings.Height * 0.5f;
        _minGroundNormalY = settings.MinGroundNormalY;
        Teleport(feetPosition);
        if (settings.EnableCharacterContacts)
            _contactProxy = _world.AddCharacterProxy(new Capsule(settings.Radius, settings.Height - 2 * settings.Radius),
                _position + _centerHeight * Vector3.UnitY, this);
    }

    /// <summary>The settings given at creation.</summary>
    public CharacterControllerSettings Settings => _settings;

    internal bool IsLiveIn(PhysicsWorld world) => !_disposed && ReferenceEquals(_world, world);

    internal BodyHandle? ContactProxy => _contactProxy;

    internal BodyHandle? GetActiveContactProxy(PhysicsWorld world) =>
        IsLiveIn(world) ? _contactProxy : null;

    /// <summary>Current capsule height in meters. Settings retains the initial height.</summary>
    public float Height => 2 * _centerHeight;

    /// <summary>Changes total height at fixed feet. A blocked expansion leaves the capsule unchanged.</summary>
    public bool TrySetHeight(float height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var radius = _settings.Radius;
        if (!float.IsFinite(height) || height <= 2 * radius)
            throw new ArgumentOutOfRangeException(nameof(height));
        var growth = height - Height;
        if (growth == 0)
            return true;

        // The new volume is exactly the path of the upper hemisphere and its equator.
        if (growth > 0 && _world.SweepCapsule(new Capsule(radius, 0),
            _position + (Height - radius) * Vector3.UnitY, growth * Vector3.UnitY,
            ignored: null, _contactProxy, out _))
            return false;

        var length = height - 2 * radius;
        if (_contactProxy is { } proxy)
            _world.ResizeCharacterProxy(proxy, new Capsule(radius, length), _position + height * .5f * Vector3.UnitY);
        _queryShape = new Capsule(radius - _settings.ContactSkin, length);
        _centerHeight = height * .5f;
        return true;
    }

    /// <summary>The feet position, velocity and ground contact after the last step or teleport.</summary>
    public CharacterState State => new(_position, _velocity, _grounded, _grounded ? _groundNormal : Vector3.UnitY);

    /// <summary>Enables or disables collisions on the character's kinematic contact proxy (e.g. while seated in a vehicle).</summary>
    public void SetContactProxyEnabled(bool enabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_contactProxy is { } proxy)
            _world.SetCharacterProxyEnabled(proxy, enabled);
    }

    /// <summary>Probes a capsule displacement against scenery and dynamic bodies, omitting other characters.</summary>
    public bool TryGetPathObstacle(Vector3 fromFeet, Vector3 toFeet, out (Vector3 Min, Vector3 Max) bounds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireFiniteFeet(fromFeet);
        RequireFiniteFeet(toFeet);
        bounds = default;
        if (fromFeet == toFeet ||
            !_world.SweepCapsule(in _queryShape, fromFeet + _centerHeight * Vector3.UnitY,
                toFeet - fromFeet, ignored: null, character: null, out var hit))
            return false;

        bounds = _world.GetColliderBounds(hit.Collidable);
        return true;
    }

    /// <summary>Moves the capsule along a scripted action if its full displacement is clear.</summary>
    public bool TryMoveAlong(Vector3 feet, float deltaSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));
        RequireFiniteFeet(feet);
        var movement = feet - _position;
        if (movement != Vector3.Zero &&
            _world.SweepCapsule(in _queryShape, _position + _centerHeight * Vector3.UnitY,
                movement, ignored: null, _contactProxy, out _))
            return false;

        Teleport(feet);
        _velocity = movement / deltaSeconds;
        return true;
    }

    /// <summary>Places the feet without collision checks and clears velocity and ground contact.</summary>
    public void Teleport(Vector3 feetPosition)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireFiniteFeet(feetPosition);
        if (_contactProxy is { } proxy)
        {
            _world.MoveCharacterProxy(proxy, feetPosition + _centerHeight * Vector3.UnitY);
            _world.TakeCharacterPush(proxy);
        }
        _position = feetPosition;
        _verticalSpeed = 0;
        _velocity = Vector3.Zero;
        _grounded = false;
        _groundNormal = Vector3.UnitY;
    }

    private static void RequireFiniteFeet(Vector3 feet,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(feet))] string? paramName = null)
    {
        if (!float.IsFinite(feet.X) || !float.IsFinite(feet.Y) || !float.IsFinite(feet.Z))
            throw new ArgumentException("The position must be finite.", paramName);
    }

    /// <summary>Moves the character for one fixed step and returns its resolved state.</summary>
    public CharacterState Step(in CharacterInput input, float deltaSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "The step must be finite and positive.");
        var desired = input.HorizontalVelocity;
        if (!float.IsFinite(desired.X) || !float.IsFinite(desired.Y))
            throw new ArgumentException("The horizontal velocity must be finite.", nameof(input));

        _ignored.Clear();
        _pushed.Clear();
        _liftBudget = Height;
        var start = _position;
        if (_contactProxy is { } proxy)
        {
            var displacement = _world.TakeCharacterPush(proxy);
            if (displacement != Vector3.Zero)
                Slide(displacement, horizontal: false, deltaSeconds, push: false);
        }
        var wasGrounded = _grounded;
        var jumped = wasGrounded && input.Jump && _settings.JumpSpeed > 0;
        var vertical = jumped ? _settings.JumpSpeed : wasGrounded ? 0 : _verticalSpeed;
        if (!wasGrounded || jumped)
            vertical += _world.Gravity.Y * deltaSeconds;

        // Walk first, then resolve vertical motion. A grounded walk follows the ground plane at full speed.
        var walk = new Vector3(desired.X, 0, desired.Y) * deltaSeconds;
        var stayOnGround = wasGrounded && !jumped;
        if (stayOnGround && walk != Vector3.Zero && _groundNormal != Vector3.UnitY)
        {
            var along = walk - _groundNormal * Vector3.Dot(walk, _groundNormal);
            if (along.LengthSquared() > 0)
                walk = Vector3.Normalize(along) * walk.Length();
        }

        if (walk != Vector3.Zero)
            Walk(walk, stayOnGround, deltaSeconds);

        if (vertical > 0)
        {
            if (Slide(vertical * deltaSeconds * Vector3.UnitY, horizontal: false, deltaSeconds) is { } ceiling &&
                ceiling.Normal.Y < 0)
                vertical = 0;
            _grounded = false;
        }
        else
        {
            vertical = Settle(-vertical * deltaSeconds, stayOnGround, vertical, deltaSeconds);
        }

        _verticalSpeed = _grounded ? 0 : vertical;
        _velocity = (_position - start) / deltaSeconds;
        if (_position != start && _contactProxy is { } movedProxy)
            _world.MoveCharacterProxy(movedProxy, _position + _centerHeight * Vector3.UnitY);
        return State;
    }

    /// <summary>Sweeps a caller-controlled 3D velocity without gravity, stepping or ground snapping.</summary>
    public CharacterState StepFree(Vector3 desiredVelocity, float deltaSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "The step must be finite and positive.");
        if (!float.IsFinite(desiredVelocity.X) || !float.IsFinite(desiredVelocity.Y) || !float.IsFinite(desiredVelocity.Z))
            throw new ArgumentException("The velocity must be finite.", nameof(desiredVelocity));

        _ignored.Clear();
        _pushed.Clear();
        _liftBudget = Height;
        var start = _position;
        if (_contactProxy is { } proxy)
            Slide(_world.TakeCharacterPush(proxy), horizontal: false, deltaSeconds, push: false);
        Slide(desiredVelocity * deltaSeconds, horizontal: false, deltaSeconds, push: false);
        _grounded = false;
        _groundNormal = Vector3.UnitY;
        _verticalSpeed = 0f;
        _velocity = (_position - start) / deltaSeconds;
        if (_position != start && _contactProxy is { } movedProxy)
            _world.MoveCharacterProxy(movedProxy, _position + _centerHeight * Vector3.UnitY);
        return State;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_contactProxy is { } proxy)
            _world.RemoveCharacterProxy(proxy);
    }

    private void Walk(Vector3 walk, bool grounded, float deltaSeconds)
    {
        var origin = _position;
        if (Slide(walk, horizontal: true, deltaSeconds) is not { } blocked || blocked.IsCharacter || IsRope(blocked) || !grounded || IsWalkable(blocked.Normal) ||
            blocked.Location.Y - origin.Y > _settings.MaxStepHeight || _settings.MaxStepHeight <= 0)
            return;

        // A low obstacle stopped the walk. Retry from the original position lifted by the step height and
        // keep the result only if the capsule lands on a walkable surface and travels farther.
        var slid = _position;
        _position = origin;
        Slide(_settings.MaxStepHeight * Vector3.UnitY, horizontal: false, deltaSeconds, push: false);
        var lifted = _position.Y - origin.Y;
        Slide(walk, horizontal: true, deltaSeconds, push: false);
        var drop = lifted + _settings.ContactSkin;
        if (Sweep(-drop * Vector3.UnitY, out var landing) && !landing.StartsOverlapping &&
            IsSupport(landing, out _))
        {
            _position.Y -= BackedOffDistance(landing.Fraction * drop, -Vector3.UnitY, landing.Normal);
            if (HorizontalDistanceSquared(_position, origin) > HorizontalDistanceSquared(slid, origin) + MinMoveDistance)
                return;
        }

        _position = slid;
    }

    private float Settle(float fall, bool snap, float vertical, float deltaSeconds)
    {
        var reach = fall + _settings.ContactSkin + (snap ? _settings.GroundSnapDistance : 0);
        if (!Sweep(-reach * Vector3.UnitY, out var hit))
        {
            _position.Y -= fall;
            _grounded = false;
            return vertical;
        }
        if (hit.StartsOverlapping)
        {
            _grounded = false;
            return vertical;
        }

        var drop = BackedOffDistance(hit.Fraction * reach, -Vector3.UnitY, hit.Normal);
        if (IsSupport(hit, out var groundNormal))
        {
            // Resting contact keeps the skin gap in both directions: a slide that grazed the surface can leave the
            // capsule closer than the skin, where Bepu's sweeps report spurious hits and zero-time overlaps.
            _position.Y += drop > 0 ? -drop : RestingGapDeficit(hit.Fraction * reach, hit.Normal);
            _grounded = true;
            _groundNormal = groundNormal;
            return 0;
        }

        // A steep surface: slide the rest of this step's fall along it.
        _grounded = false;
        if (drop >= fall)
        {
            _position.Y -= fall;
            return vertical;
        }

        _position.Y -= drop;
        var remaining = (fall - drop) * -Vector3.UnitY;
        Slide(remaining - hit.Normal * Vector3.Dot(remaining, hit.Normal), horizontal: false, deltaSeconds);
        return vertical;
    }

    /// <summary>Collides and slides along up to <see cref="MaxSlideIterations"/> planes and returns the first blocking hit.</summary>
    private CapsuleSweepHit? Slide(Vector3 move, bool horizontal, float deltaSeconds, bool push = true)
    {
        CapsuleSweepHit? first = null;
        Span<Vector3> planes = stackalloc Vector3[MaxSlideIterations];
        var planeCount = 0;
        var original = move;
        for (var iteration = 0; iteration < MaxSlideIterations; iteration++)
        {
            var length = move.Length();
            if (length < MinMoveDistance)
                break;
            if (!Sweep(move, out var hit))
            {
                _position += move;
                break;
            }
            if (hit.StartsOverlapping)
                break;

            var direction = move / length;
            var travel = BackedOffDistance(hit.Fraction * length, direction, hit.Normal);
            _position += direction * travel;
            move -= direction * travel;

            var plane = hit.Normal;
            if (horizontal && (hit.IsCharacter || IsRope(hit) || !IsWalkable(plane) && !IsStepEdge(hit, out _)))
            {
                // Walls and steep slopes block only horizontally, so walking never climbs them.
                var flat = new Vector3(plane.X, 0, plane.Z);
                if (flat.LengthSquared() > 1e-8f)
                    plane = Vector3.Normalize(flat);
                if (push && !IsRope(hit))
                    Push(hit, -plane, deltaSeconds);
            }

            first ??= hit;
            move -= plane * MathF.Min(0, Vector3.Dot(move, plane));
            for (var i = 0; i < planeCount; i++)
            {
                if (Vector3.Dot(move, planes[i]) >= 0)
                    continue;
                // Two opposing planes form a crease: continue along it or stop.
                var crease = Vector3.Cross(planes[i], plane);
                move = crease.LengthSquared() > 1e-8f
                    ? Vector3.Normalize(crease) * Vector3.Dot(move, Vector3.Normalize(crease))
                    : Vector3.Zero;
            }

            // Never turn the request around: sliding only removes motion into surfaces.
            if (Vector3.Dot(move, original) <= 0)
                break;
            planes[planeCount++] = plane;
        }

        return first;
    }

    /// <summary>
    /// Sweeps the query capsule. A convex or dynamic collider the capsule already overlaps is skipped so the overlap cannot trap it.
    /// Static meshes, such as terrain, are never skipped, because skipping the ground would let the character fall through it:
    /// the capsule is lifted out of them instead and an overlap it cannot leave is reported as a blocking hit.
    /// </summary>
    private bool Sweep(Vector3 move, out CapsuleSweepHit hit)
    {
        while (true)
        {
            var center = _position + _centerHeight * Vector3.UnitY;
            if (!_world.SweepCapsule(_queryShape, center, move, _ignored, _contactProxy, out hit))
                return false;
            if (!hit.StartsOverlapping)
                return true;
            if (_world.IsStaticMesh(hit.Collidable))
            {
                if (TryLiftOutOfStaticMesh(move))
                    continue;
                return true;
            }

            if (_ignored.Count == MaxIgnoredOverlaps)
                return true;
            _ignored.Add(hit.Collidable);
        }
    }

    /// <summary>
    /// Raises the capsule out of a static mesh it starts inside, within this step's lift budget. A zero-time overlap
    /// reports no contact normal, so the way out is found by search: double the lift until a sweep along
    /// <paramref name="move"/> no longer starts inside a static mesh, then bisect to the smallest such lift.
    /// </summary>
    private bool TryLiftOutOfStaticMesh(Vector3 move)
    {
        var clear = MathF.Min(_settings.ContactSkin, _liftBudget);
        var overlapping = 0f;
        while (clear > 0 && !IsClearOfStaticMesh(clear, move))
        {
            if (clear >= _liftBudget)
                return false;
            overlapping = clear;
            clear = MathF.Min(clear * 2, _liftBudget);
        }

        if (clear <= 0)
            return false;
        for (var i = 0; i < LiftRefinements; i++)
        {
            var middle = (overlapping + clear) * 0.5f;
            if (IsClearOfStaticMesh(middle, move))
                clear = middle;
            else
                overlapping = middle;
        }

        var lift = MathF.Min(clear + _settings.ContactSkin, _liftBudget);
        _position.Y += lift;
        _liftBudget -= lift;
        return true;
    }

    private bool IsClearOfStaticMesh(float lift, Vector3 move)
    {
        var center = _position + (_centerHeight + lift) * Vector3.UnitY;
        return !_world.SweepCapsule(_queryShape, center, move, _ignored, _contactProxy, out var probe) ||
            !probe.StartsOverlapping || !_world.IsStaticMesh(probe.Collidable);
    }

    /// <summary>The distance to travel toward a hit so that the capsule stops the contact skin away from it.</summary>
    private float BackedOffDistance(float hitDistance, Vector3 direction, Vector3 normal)
    {
        var approach = MathF.Max(-Vector3.Dot(direction, normal), MinBackOffCosine);
        return MathF.Max(0, hitDistance - _settings.ContactSkin / approach);
    }

    /// <summary>How far to lift the capsule so that a surface hit <paramref name="hitDistance"/> below it ends the contact skin away.</summary>
    private float RestingGapDeficit(float hitDistance, Vector3 normal) =>
        MathF.Max(0, _settings.ContactSkin / MathF.Max(normal.Y, MinBackOffCosine) - hitDistance);

    private bool IsRope(in CapsuleSweepHit hit) =>
        (_world.GetFilter(hit.Collidable).Layer & CollisionLayer.DeformableRope) != 0;

    private bool IsWalkable(Vector3 normal) => normal.Y >= _minGroundNormalY;

    /// <summary>Whether a contact can carry the character: a walkable face or the edge of a walkable ledge within step height.</summary>
    private bool IsSupport(in CapsuleSweepHit hit, out Vector3 groundNormal)
    {
        groundNormal = hit.Normal;
        if (hit.StartsOverlapping || hit.IsCharacter || IsRope(hit))
            return false;
        if (IsWalkable(hit.Normal))
            return true;
        return IsStepEdge(hit, out groundNormal);
    }

    private bool IsStepEdge(in CapsuleSweepHit hit, out Vector3 surface)
    {
        surface = default;
        return !hit.StartsOverlapping && hit.Normal.Y > 0 && hit.Location.Y - _position.Y <= _settings.MaxStepHeight &&
            TryProbeSurface(hit, out surface) && IsWalkable(surface);
    }

    /// <summary>
    /// A capsule touching an edge reports the edge direction as its normal. Cast a short ray down just past the
    /// contact, away from the capsule axis, to find the face the edge belongs to.
    /// </summary>
    private bool TryProbeSurface(in CapsuleSweepHit hit, out Vector3 normal)
    {
        var outward = new Vector3(hit.Location.X - _position.X, 0, hit.Location.Z - _position.Z);
        var length = outward.Length();
        var inset = length > 1e-4f ? outward * (SupportProbeInset / length) : Vector3.Zero;
        var origin = hit.Location + inset + SupportProbeLift * Vector3.UnitY;
        if (_world.Raycast(origin, -Vector3.UnitY, 2 * SupportProbeLift, SupportProbeLayers, out var surface))
        {
            normal = surface.Normal;
            return true;
        }

        normal = default;
        return false;
    }

    private void Push(in CapsuleSweepHit hit, Vector3 direction, float deltaSeconds)
    {
        if (_settings.PushForce <= 0 || hit.Collidable.Mobility != CollidableMobility.Dynamic)
            return;
        foreach (var pushed in _pushed)
            if (pushed.Packed == hit.Collidable.Packed)
                return;
        _pushed.Add(hit.Collidable);
        _world.ApplyLinearImpulse(hit.Collidable, direction * (_settings.PushForce * deltaSeconds));
    }

    private static float HorizontalDistanceSquared(Vector3 a, Vector3 b)
    {
        var x = a.X - b.X;
        var z = a.Z - b.Z;
        return x * x + z * z;
    }
}
