using BepuPhysics;
using BepuPhysics.Collidables;
using System.Numerics;

namespace Smoke.Physics;

/// <summary>A kinematic upright capsule that walks, steps, slides and falls through a <see cref="PhysicsWorld"/>.</summary>
/// <remarks>
/// Each <see cref="Step"/> sweeps the capsule against the world's colliders and resolves the move.
/// Opted-in controllers also have a kinematic contact proxy. Dispose the controller to remove that proxy.
/// Step the controllers in a stable order, then the world, from one thread with fixed time steps.
/// <para>
/// A grounded character follows the kinematic body it stands on. In each fixed step call
/// <see cref="PhysicsWorld.DriveKinematicBody"/> for the platforms, then <see cref="Step"/> for the characters, then
/// <see cref="PhysicsWorld.Step"/>. A character then resolves its own move against the current platform pose and
/// travels with the motion the platform is about to make, so both arrive together. Differences between the predicted
/// and the actual pose are corrected on the next step and never accumulate. If the world steps before the
/// characters, they lead a moving platform by one step of its motion. If the characters step before the platforms
/// are driven, they use the previous velocity and are off by its change over one step. Moving a platform with
/// <see cref="PhysicsWorld.SetBodyPose"/> also carries the character, unless it jumps farther than the character's
/// height, but such a move gives no velocity to inherit.
/// </para>
/// <para>
/// The carried motion is swept: geometry in the way stops the character while the platform moves on. A kinematic body
/// that clears the way during the same step, such as the next slab of a lift or the wall of a cabin, does not. Neither
/// does another character carried along, in whatever order they step. Between <see cref="Step"/> and
/// <see cref="PhysicsWorld.Step"/>, queries find a carried character's contact proxy where the platform still is. Dynamic bodies
/// support a character without carrying it. Facing is never changed, see <see cref="SupportYawDelta"/>. On a tilting
/// platform the feet follow the surface and the capsule stays upright, until the slope limit makes it slide.
/// </para>
/// <para>
/// A character that jumps or walks off keeps the full velocity of the contact point, including its rotation and both
/// vertical directions, so a jump has the same height relative to a lift going up or down. The horizontal part lasts
/// until landing or until a wall stops it, and the requested horizontal velocity adds to it. A platform that drops by
/// more than <see cref="CharacterControllerSettings.GroundSnapDistance"/> plus one step of gravity in one step leaves
/// the character airborne with the velocity it had before that step.
/// </para>
/// </remarks>
public sealed class CharacterController : IDisposable
{
    private const int MaxSlideIterations = 4;
    private const int DefaultIgnoredCapacity = 4;
    private const int CrowdIgnoredCapacity = 8;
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
    private readonly List<CollidableReference> _ignored;
    private readonly List<CollidableReference> _pushed = new(MaxSlideIterations);
    private Vector3 _position;
    private float _verticalSpeed;
    private bool _grounded;
    private Vector3 _groundNormal = Vector3.UnitY;
    private Vector3 _velocity;
    private float _liftBudget;
    private bool _disposed;

    // The kinematic body that carries the character, and the feet in its local space.
    private PhysicsBodyId _support;
    private Vector3 _supportAnchor;
    private Quaternion _supportOrientation = Quaternion.Identity;
    // The kinematic body found under the feet during the current step.
    private PhysicsBodyId _landedOn;
    // The kinematic body that rose into the feet and that the capsule has no room to leave, found during the current step.
    private PhysicsBodyId _embeddedIn;
    // The motion being swept while the support carries the character, and its duration. Zero seconds outside of it.
    private Vector3 _carryStart;
    private Vector3 _carryMove;
    private float _carrySeconds;
    // Set until the carried motion is final, which outlasts _carrySeconds. Ends questions that neighbours ask in a circle.
    private bool _carrying;
    // How far the last step carried the feet ahead of the contact proxy. The world step moves the proxy the rest of the way.
    private Vector3 _proxyLead;
    // The carried motion of the coming world step, once this step or the prediction for a neighbour found it.
    private Vector3 _expectedCarry;
    private bool _carryKnown;
    // The support's velocity when the character left it. Zero while grounded.
    private Vector3 _inheritedVelocity;

    private bool _jumpHeld;
    private bool _canCoyoteJump;
    private float _timeSinceGround;
    private int _airJumps;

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
        // A rider may need to pass all six neighbours in a tight ring as well as its support.
        _ignored = new(settings.EnableCharacterContacts ? CrowdIgnoredCapacity : DefaultIgnoredCapacity);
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
            _world.ResizeCharacterProxy(proxy, new Capsule(radius, length), _position - _proxyLead + height * .5f * Vector3.UnitY);
        _queryShape = new Capsule(radius - _settings.ContactSkin, length);
        _centerHeight = height * .5f;
        return true;
    }

    /// <summary>The feet position, velocity and ground contact after the last step or teleport.</summary>
    public CharacterState State => new(_position, _velocity, _grounded, _grounded ? _groundNormal : Vector3.UnitY);

    /// <summary>The kinematic body that carried the character in the last step, or null when none did.</summary>
    public PhysicsBodyId? SupportBody => _support.IsValid ? _support : null;

    /// <summary>The velocity of <see cref="SupportBody"/> at the character's feet during the last step, or zero.</summary>
    /// <remarks>Subtract it from <see cref="CharacterState.Velocity"/> to get the motion relative to the platform.</remarks>
    public Vector3 SupportVelocity { get; private set; }

    /// <summary>How far <see cref="SupportBody"/> turned around +Y in the last step, in radians.</summary>
    /// <remarks>Add it to the character's facing or the camera's yaw to turn them with the platform. The controller applies it to neither.</remarks>
    public float SupportYawDelta { get; private set; }

    /// <summary>Whether the last step found the character squeezed between <see cref="SupportBody"/> and other geometry.</summary>
    /// <remarks>
    /// The character is held in place, grounded, while the platform moves through it. It can walk out but not jump, and
    /// stands on the platform again once there is room. The game decides whether to hurt it or stop the platform.
    /// </remarks>
    public bool IsCrushed { get; private set; }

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
        ClearSupport();
        SupportYawDelta = 0;
        _inheritedVelocity = Vector3.Zero;
        ResetAirJumps();
        _proxyLead = Vector3.Zero;
        _carryKnown = false;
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
        var proxyWasBehind = _proxyLead != Vector3.Zero;
        _proxyLead = Vector3.Zero;
        _carryKnown = false;
        SupportYawDelta = 0;
        _landedOn = default;
        _embeddedIn = default;
        if (_support.IsValid)
            RealignWithSupport(deltaSeconds);
        var wasCrushed = IsCrushed;
        var aligned = _position;
        if (_contactProxy is { } proxy)
        {
            var displacement = _world.TakeCharacterPush(proxy);
            if (displacement != Vector3.Zero)
                Slide(displacement, horizontal: false, deltaSeconds, push: false);
        }
        var wasGrounded = _grounded;
        var jumped = wasGrounded && input.Jump && _settings.JumpSpeed > 0;
        var vertical = jumped ? _settings.JumpSpeed : wasGrounded ? 0 : _verticalSpeed;
        if (_settings.CoyoteTime > 0 || _settings.MaxAirJumps > 0)
            ApplyJumpForgiveness(input.Jump, wasGrounded, deltaSeconds, ref jumped, ref vertical);
        if (!wasGrounded || jumped)
            vertical += _world.Gravity.Y * deltaSeconds;
        var carriedVelocity = wasGrounded ? SupportVelocity : _inheritedVelocity with { Y = vertical };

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

        if (_embeddedIn.IsValid)
        {
            // The walk may have left the body, so look for it again.
            _embeddedIn = default;
            _ignored.Clear();
        }

        if (vertical > 0)
        {
            if (Slide(vertical * deltaSeconds * Vector3.UnitY, horizontal: false, deltaSeconds) is { } ceiling &&
                ceiling.Normal.Y < 0)
                vertical = 0;
            _grounded = false;
            if (_embeddedIn.IsValid)
                vertical = HoldInPlace();
        }
        else
        {
            vertical = Settle(-vertical * deltaSeconds, stayOnGround, vertical, deltaSeconds);
        }

        if (!_grounded && _inheritedVelocity != Vector3.Zero)
            MoveWithInheritedVelocity(deltaSeconds);
        if (_landedOn.IsValid || _support.IsValid)
            vertical = MoveWithSupport(_position - aligned, carriedVelocity, vertical, wasCrushed, deltaSeconds);
        if (_grounded)
            _inheritedVelocity = Vector3.Zero;
        else if (wasGrounded)
            _canCoyoteJump = !jumped;
        _verticalSpeed = _grounded ? 0 : vertical;
        _velocity = (_position - start) / deltaSeconds;
        FinishProxy(start, proxyWasBehind, deltaSeconds);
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
        var proxyWasBehind = _proxyLead != Vector3.Zero;
        _proxyLead = Vector3.Zero;
        if (_contactProxy is { } proxy)
            Slide(_world.TakeCharacterPush(proxy), horizontal: false, deltaSeconds, push: false);
        Slide(desiredVelocity * deltaSeconds, horizontal: false, deltaSeconds, push: false);
        _grounded = false;
        _groundNormal = Vector3.UnitY;
        _verticalSpeed = 0f;
        ClearSupport();
        SupportYawDelta = 0;
        _inheritedVelocity = Vector3.Zero;
        ResetAirJumps();
        _velocity = (_position - start) / deltaSeconds;
        FinishProxy(start, proxyWasBehind, deltaSeconds);
        return State;
    }

    /// <summary>
    /// Leaves the contact proxy where the character is before the carried motion, at the same instant as every other body,
    /// with the velocity that takes it along during the world step.
    /// </summary>
    private void FinishProxy(Vector3 start, bool proxyWasBehind, float deltaSeconds)
    {
        _expectedCarry = _proxyLead;
        _carryKnown = true;
        if (_contactProxy is { } proxy && (_position != start || proxyWasBehind || _proxyLead != Vector3.Zero))
            _world.MoveCharacterProxy(proxy, _position - _proxyLead + _centerHeight * Vector3.UnitY, _proxyLead / deltaSeconds);
    }

    /// <summary>Brings the proxy to the character after a world step, whatever its duration was, and stops it.</summary>
    internal void CompleteWorldStep()
    {
        _carryKnown = false;
        if (_proxyLead == Vector3.Zero || _contactProxy is not { } proxy)
            return;
        _proxyLead = Vector3.Zero;
        _world.MoveCharacterProxy(proxy, _position + _centerHeight * Vector3.UnitY);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_contactProxy is { } proxy)
            _world.RemoveCharacterProxy(proxy);
    }

    private void ResetAirJumps()
    {
        _canCoyoteJump = false;
        _timeSinceGround = 0;
        _airJumps = 0;
    }

    /// <summary>Limits jumps to new presses and adds the ones allowed after leaving the ground.</summary>
    private void ApplyJumpForgiveness(bool held, bool wasGrounded, float deltaSeconds, ref bool jumped, ref float vertical)
    {
        var pressed = held && !_jumpHeld;
        _jumpHeld = held;
        if (wasGrounded)
        {
            ResetAirJumps();
            if (jumped && !pressed)
            {
                jumped = false;
                vertical = 0;
            }

            return;
        }

        // Half a step of slack keeps rounding in the accumulated time from adding or losing a step.
        var inTime = _canCoyoteJump && _timeSinceGround + deltaSeconds * 0.5f < _settings.CoyoteTime;
        _timeSinceGround += deltaSeconds;
        if (!pressed || _settings.JumpSpeed <= 0)
            return;
        if (inTime)
        {
            // The same jump as from the ground, including the vertical speed of the platform the character left.
            vertical = _settings.JumpSpeed + _inheritedVelocity.Y;
            _canCoyoteJump = false;
        }
        else if (_airJumps < _settings.MaxAirJumps)
        {
            vertical = MathF.Max(vertical, _settings.JumpSpeed);
            _canCoyoteJump = false;
            _airJumps++;
        }
    }

    private void ClearSupport()
    {
        _support = default;
        SupportVelocity = Vector3.Zero;
        IsCrushed = false;
    }

    /// <summary>Drops a support that no longer exists and removes the difference between its predicted and actual pose.</summary>
    private void RealignWithSupport(float deltaSeconds)
    {
        if (!_world.TryGetKinematicMotion(_support, out var pose, out _))
        {
            ClearSupport();
            return;
        }

        // A crushed character was not carried, so there is no prediction to correct.
        if (IsCrushed)
            return;
        var target = pose.Position + Vector3.Transform(_supportAnchor, pose.Orientation);
        var error = Vector3.DistanceSquared(target, _position);
        if (error > Height * Height)
            ClearSupport();
        else if (error > SupportTolerance * SupportTolerance)
        {
            // Every body is at its current pose here, so all of them block.
            MoveIgnoring(_support, target - _position, deltaSeconds);
            KeepPlaceOnSupport(target, pose.Orientation);
        }
    }

    /// <summary>
    /// Finishes a step that started or ended on a kinematic body: carries the character along the motion the body makes
    /// in the coming world step, or hands over the body's velocity when the character left it. Returns the vertical speed.
    /// </summary>
    private float MoveWithSupport(Vector3 moved, Vector3 carriedVelocity, float vertical, bool wasCrushed, float deltaSeconds)
    {
        var support = _landedOn.IsValid ? _landedOn : _support;
        if (!_world.TryGetKinematicMotion(support, out var pose, out var velocity))
        {
            ClearSupport();
            return vertical;
        }

        var contactVelocity = velocity.Linear + Vector3.Cross(velocity.Angular, _position - pose.Position);
        if (!_landedOn.IsValid)
        {
            if (!_grounded && !wasCrushed)
            {
                _inheritedVelocity = contactVelocity;
                Carry(support, contactVelocity * deltaSeconds, horizontal: false, deltaSeconds);
                vertical += contactVelocity.Y;
            }

            ClearSupport();
            return vertical;
        }

        var toLocal = Quaternion.Conjugate(pose.Orientation);
        if (support != _support || wasCrushed)
        {
            _support = support;
            _supportAnchor = Vector3.Transform(_position - pose.Position, toLocal);
            _supportOrientation = pose.Orientation;
        }
        else
        {
            // Adding only the character's own motion keeps rounding from moving an idle character over time.
            _supportAnchor += Vector3.Transform(moved, toLocal);
        }

        IsCrushed = _embeddedIn.IsValid;
        if (IsCrushed)
        {
            SupportVelocity = Vector3.Zero;
            return 0;
        }

        var orientation = Integrate(pose.Orientation, velocity.Angular, deltaSeconds);
        var target = pose.Position + velocity.Linear * deltaSeconds + Vector3.Transform(_supportAnchor, orientation);
        if (IsOutOfReach(target, deltaSeconds))
        {
            // The platform drops away faster than the character can stay attached.
            ClearSupport();
            _grounded = false;
            _inheritedVelocity = carriedVelocity;
            return carriedVelocity.Y;
        }

        Carry(support, target - _position, horizontal: false, deltaSeconds);
        KeepPlaceOnSupport(target, orientation);
        var turn = orientation * Quaternion.Conjugate(_supportOrientation);
        SupportYawDelta = 2 * MathF.Atan2(turn.W < 0 ? -turn.Y : turn.Y, MathF.Abs(turn.W));
        SupportVelocity = contactVelocity;
        _supportOrientation = orientation;
        return 0;
    }

    private bool IsOutOfReach(Vector3 target, float deltaSeconds) =>
        target.Y - _position.Y < -(_settings.GroundSnapDistance + MathF.Max(0, -_world.Gravity.Y) * deltaSeconds * deltaSeconds);

    /// <summary>
    /// The motion that a support gives this character in the coming world step. Before the character's own step it is
    /// swept in advance, so that a neighbour does not follow it into an obstacle.
    /// </summary>
    private Vector3 ExpectCarry(float deltaSeconds)
    {
        if (_carryKnown)
            return _expectedCarry;
        // Neighbours can ask about each other. The one already being carried answers with the motion it attempts.
        if (_carrying)
            return _carryMove;
        // A character away from its place on the support was not stepped with it, and will not be carried now.
        if (!_world.TryGetKinematicMotion(_support, out var pose, out var velocity) ||
            Vector3.Distance(pose.Position + Vector3.Transform(_supportAnchor, pose.Orientation), _position) > _settings.ContactSkin)
            return Vector3.Zero;

        var target = pose.Position + velocity.Linear * deltaSeconds +
            Vector3.Transform(_supportAnchor, Integrate(pose.Orientation, velocity.Angular, deltaSeconds));
        if (IsOutOfReach(target, deltaSeconds))
            return Vector3.Zero;
        var start = _position;
        _liftBudget = Height;
        Carry(_support, target - start, horizontal: false, deltaSeconds);
        _expectedCarry = _position - start;
        _carryKnown = true;
        _position = start;
        _proxyLead = Vector3.Zero;
        return _expectedCarry;
    }

    private float SupportTolerance => _settings.ContactSkin * 0.1f;

    /// <summary>Moves the character's place on the support if an obstacle kept it from reaching <paramref name="target"/>.</summary>
    private void KeepPlaceOnSupport(Vector3 target, Quaternion orientation)
    {
        var shortfall = _position - target;
        if (shortfall.LengthSquared() > SupportTolerance * SupportTolerance)
            _supportAnchor += Vector3.Transform(shortfall, Quaternion.Conjugate(orientation));
    }

    /// <summary>
    /// Sweeps the character along motion that happens during the coming world step, given or left by a support. Sweeps
    /// see other kinematic bodies at their current pose, so the ones that will have cleared the way by then are passed.
    /// Returns the first blocking hit.
    /// </summary>
    private CapsuleSweepHit? Carry(PhysicsBodyId support, Vector3 move, bool horizontal, float deltaSeconds)
    {
        var liftBudget = _liftBudget;
        _carryStart = _position;
        _carryMove = move;
        _carrySeconds = deltaSeconds;
        _carrying = true;
        // Without a support, keep ignoring a platform below that dropped out of the way of the fall.
        if (support.IsValid)
        {
            _ignored.Clear();
            _ignored.Add(ToCollidable(support));
        }

        var firstPassed = _ignored.Count;
        var blocked = Slide(move, horizontal, deltaSeconds, push: false);
        _carrySeconds = 0;

        // Bodies were passed for the full motion. If something else turned the character aside, check them again.
        var moved = _position - _carryStart;
        if (_ignored.Count > firstPassed && Vector3.DistanceSquared(moved, move) > MinMoveDistance * MinMoveDistance &&
            MeetsPassedBody(firstPassed, moved, deltaSeconds))
        {
            _position = _carryStart;
            _liftBudget = liftBudget;
            _ignored.RemoveRange(firstPassed, _ignored.Count - firstPassed);
            blocked = Slide(move, horizontal, deltaSeconds, push: false);
        }

        _ignored.Clear();
        _carrying = false;
        _proxyLead = _position - _carryStart;
        return blocked;
    }

    private bool MeetsPassedBody(int firstPassed, Vector3 moved, float deltaSeconds)
    {
        for (var i = firstPassed; i < _ignored.Count; i++)
            if (_ignored[i].Mobility == CollidableMobility.Kinematic &&
                _world.SweepCapsuleAgainstMoving(_queryShape, _carryStart + _centerHeight * Vector3.UnitY, moved, _ignored[i],
                    ExpectedVelocity(_ignored[i], deltaSeconds), deltaSeconds, out var startsOverlapping) && !startsOverlapping)
                return true;
        return false;
    }

    /// <summary>Whether a kinematic body that blocks the carried motion at its current pose stays clear of it while both move.</summary>
    private bool ClearsTheWay(in CapsuleSweepHit hit)
    {
        if (hit.Collidable.Mobility != CollidableMobility.Kinematic || _ignored.Count == _ignored.Capacity)
            return false;
        // Keep half of the skin, because sweeps miss contacts of a capsule that almost touches.
        var padded = new Capsule(_queryShape.Radius + _settings.ContactSkin * 0.5f, _queryShape.Length);
        return !_world.SweepCapsuleAgainstMoving(padded, _carryStart + _centerHeight * Vector3.UnitY, _carryMove, hit.Collidable,
            ExpectedVelocity(hit.Collidable, _carrySeconds), _carrySeconds, out _);
    }

    /// <summary>The velocity of a kinematic body during the coming world step.</summary>
    private BodyVelocity ExpectedVelocity(CollidableReference body, float deltaSeconds) =>
        _world.GetCharacterProxy(body) is { } other
            ? new BodyVelocity(other.ExpectCarry(deltaSeconds) / deltaSeconds)
            : _world.GetBodyVelocity(body);

    private static CollidableReference ToCollidable(PhysicsBodyId kinematic) =>
        new(CollidableMobility.Kinematic, new BodyHandle(kinematic.Handle));

    private void MoveIgnoring(PhysicsBodyId body, Vector3 move, float deltaSeconds)
    {
        _ignored.Clear();
        _ignored.Add(ToCollidable(body));
        Slide(move, horizontal: false, deltaSeconds, push: false);
        _ignored.Clear();
    }

    private static Quaternion Integrate(Quaternion orientation, Vector3 angularVelocity, float deltaSeconds)
    {
        var speed = angularVelocity.Length();
        return speed * deltaSeconds > 0
            ? Quaternion.Normalize(Quaternion.CreateFromAxisAngle(angularVelocity / speed, speed * deltaSeconds) * orientation)
            : orientation;
    }

    /// <summary>Moves an airborne character with the velocity of the platform it left. A wall removes the part going into it.</summary>
    private void MoveWithInheritedVelocity(float deltaSeconds)
    {
        var inherited = _inheritedVelocity with { Y = 0 };
        if (Carry(default, inherited * deltaSeconds, horizontal: true, deltaSeconds) is not { } blocked)
            return;
        var flat = new Vector3(blocked.Normal.X, 0, blocked.Normal.Z);
        if (flat.LengthSquared() <= 1e-8f)
            return;
        flat = Vector3.Normalize(flat);
        _inheritedVelocity -= flat * MathF.Min(0, Vector3.Dot(inherited, flat));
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
        bool found;
        CapsuleSweepHit hit;
        while ((found = Sweep(-reach * Vector3.UnitY, out hit)) && !snap && IsLeftBehind(hit, hit.Fraction * reach, vertical, deltaSeconds) &&
               _ignored.Count < _ignored.Capacity)
            _ignored.Add(hit.Collidable);
        if (_embeddedIn.IsValid)
            return HoldInPlace();
        if (!found)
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
            if (hit.Collidable.Mobility == CollidableMobility.Kinematic && _world.GetBodyId(hit.Collidable) is { } body)
            {
                // A platform can lift the character against a ceiling, so restoring the skin gap must be swept.
                _landedOn = body;
                if (drop <= 0)
                    MoveIgnoring(body, RestingGapDeficit(hit.Fraction * reach, hit.Normal) * Vector3.UnitY, deltaSeconds);
                else
                    _position.Y -= drop;
                _grounded = true;
                _groundNormal = groundNormal;
                return 0;
            }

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

    /// <summary>Keeps a squeezed character where it is, supported by the body it is embedded in.</summary>
    private float HoldInPlace()
    {
        _landedOn = _embeddedIn;
        _grounded = true;
        _groundNormal = Vector3.UnitY;
        return 0;
    }

    /// <summary>
    /// Whether a kinematic body below, swept at its current pose, will have dropped out of the falling character's way
    /// by the end of the step.
    /// </summary>
    private bool IsLeftBehind(in CapsuleSweepHit hit, float distance, float vertical, float deltaSeconds) =>
        !hit.StartsOverlapping && hit.Collidable.Mobility == CollidableMobility.Kinematic &&
        _world.GetBodyId(hit.Collidable) is { } body && _world.TryGetKinematicMotion(body, out var pose, out var velocity) &&
        velocity.Linear.Y + Vector3.Cross(velocity.Angular, hit.Location - pose.Position).Y is < 0 and var speed &&
        BackedOffDistance(distance, -Vector3.UnitY, hit.Normal) > (speed - vertical) * deltaSeconds;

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
    /// A kinematic body that rose into the feet since the last step also lifts the capsule.
    /// </summary>
    private bool Sweep(Vector3 move, out CapsuleSweepHit hit)
    {
        while (true)
        {
            var center = _position + _centerHeight * Vector3.UnitY;
            if (!_world.SweepCapsule(_queryShape, center, move, _ignored, _contactProxy, out hit))
                return false;
            if (!hit.StartsOverlapping)
            {
                if (_carrySeconds <= 0 || !ClearsTheWay(hit))
                    return true;
                _ignored.Add(hit.Collidable);
                continue;
            }

            if (_world.IsStaticMesh(hit.Collidable))
            {
                if (TryLiftOutOfStaticMesh(move))
                    continue;
                return true;
            }

            if (_ignored.Count == _ignored.Capacity)
                return true;
            if (hit.Collidable.Mobility == CollidableMobility.Kinematic && !hit.IsCharacter && !IsRope(hit))
            {
                if (TryLiftOntoKinematic(hit.Collidable))
                    continue;
                if (_world.GetBodyId(hit.Collidable) is { } body && (body == _support || HasRisenIntoFeet(body)))
                    _embeddedIn = body;
            }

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

    /// <summary>
    /// Raises the capsule onto a kinematic body whose top is at most a radius above the feet, if nothing else is in the way.
    /// </summary>
    private bool TryLiftOntoKinematic(CollidableReference body)
    {
        var rise = MathF.Min(_settings.Radius, _liftBudget);
        var center = _position + _centerHeight * Vector3.UnitY;
        _ignored.Add(body);
        var blocked = _world.SweepCapsule(_queryShape, center, rise * Vector3.UnitY, _ignored, _contactProxy, out var above);
        _ignored.RemoveAt(_ignored.Count - 1);
        if (blocked)
            rise = above.StartsOverlapping ? 0 : BackedOffDistance(above.Fraction * rise, Vector3.UnitY, above.Normal);
        if (rise < MinMoveDistance ||
            !_world.SweepCapsule(_queryShape, center + rise * Vector3.UnitY, -rise * Vector3.UnitY, _ignored, _contactProxy, out var top) ||
            top.StartsOverlapping)
            return false;

        var lift = rise - BackedOffDistance(top.Fraction * rise, -Vector3.UnitY, top.Normal);
        _position.Y += lift;
        _liftBudget -= lift;
        return lift >= MinMoveDistance;
    }

    /// <summary>Whether the top of a body lies between the feet and a radius above them, unlike the side of a wall or door.</summary>
    private bool HasRisenIntoFeet(PhysicsBodyId body) =>
        _world.Raycast(_position + _settings.Radius * Vector3.UnitY, -Vector3.UnitY, _settings.Radius, SupportProbeLayers, out var top) &&
        top.Body == body && top.Distance > 0 && IsWalkable(top.Normal);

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
