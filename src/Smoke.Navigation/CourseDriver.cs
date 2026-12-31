using System.Numerics;

namespace Smoke.Navigation;

/// <summary>The driven car at the start of a step, with its place on the course (see <see cref="CourseProgress"/>).</summary>
/// <param name="Position">World position.</param>
/// <param name="Orientation">World orientation; -Z is forward and +Y up.</param>
/// <param name="ForwardSpeed">Speed along the car's forward axis in m/s.</param>
/// <param name="Distance">Distance along the course.</param>
/// <param name="LateralOffset">Offset from the centreline; positive is right.</param>
public readonly record struct CourseCarState(
    Vector3 Position, Quaternion Orientation, float ForwardSpeed, float Distance, float LateralOffset);

/// <summary>Another car near the driven one, in course coordinates.</summary>
/// <param name="Distance">Distance along the course; wrapping on closed paths is handled by the driver.</param>
/// <param name="LateralOffset">Offset from the centreline; positive is right.</param>
/// <param name="Speed">Speed along the course in m/s.</param>
/// <param name="HalfWidth">Half its width in meters.</param>
/// <param name="LateralSpeed">How fast it moves sideways in m/s; positive is to the right.</param>
/// <remarks>A still hazard such as debris or an oil patch is an opponent with zero speed.</remarks>
public readonly record struct CourseOpponent(
    float Distance, float LateralOffset, float Speed, float HalfWidth, float LateralSpeed = 0f);

/// <summary>Controls for one step, for the game to map onto its vehicle.</summary>
/// <param name="Steer">In [-1, 1]; positive steers right.</param>
/// <param name="Throttle">In [0, 1].</param>
/// <param name="Brake">In [0, 1].</param>
/// <param name="TargetSpeed">The speed in m/s the controls aim for.</param>
/// <param name="LateralOffset">The course offset the steering aims for.</param>
public readonly record struct CourseDriveCommand(
    float Steer, float Throttle, float Brake, float TargetSpeed, float LateralOffset);

/// <summary>
/// Drives one car along a <see cref="CourseDriveProfile"/> with pure-pursuit steering and feed-forward speed control,
/// passing or following the opponents it is given. Updates do not allocate.
/// </summary>
/// <remarks>Getting unstuck (walls, spins at rest) is left to the game.</remarks>
public sealed class CourseDriver
{
    private const float SpeedGain = 1.5f;
    private const float SpeedPreviewSeconds = 0.25f;
    private const float EasingRate = 1.5f;
    private const float SlipAllowanceRadians = 0.08f;
    private const float YawDampingSeconds = 0.2f;
    private const float PassingEasingRate = 4f;
    private const float CreepSpeed = 2.5f;
    private const float CreepClearance = 1f;
    private const float RecoverySpeed = 5f;
    private const float MinimumCornerBrake = 0.3f;
    private const float ReleaseSeconds = 0.3f;
    private const float OffLineDistance = 0.5f;
    private const float EngageSeconds = 3f;
    private const float AssumedLateralSpeed = 1.5f;
    private const float HoldSpeedMargin = 1.5f;
    private const float TightTurn = 0.5f;
    private const float SqueezeCost = 10f;
    private const float OutOfReachCost = 20f;
    private const float YieldSpeed = 2f;

    private readonly CourseDriveProfile _profile;
    private readonly CourseDriverSettings _settings;
    private float _adjustment;
    private int _passSide;
    private float _passed;
    private bool _holding;
    private float _anchor;
    private float _reference;
    private float _clearSeconds;
    private bool _driving;
    private Vector3 _previousForward;

    /// <summary>Creates a driver.</summary>
    public CourseDriver(CourseDriveProfile profile, in CourseDriverSettings settings)
    {
        ArgumentNullException.ThrowIfNull(profile);
        settings.Validate();
        _profile = profile;
        _settings = settings;
    }

    /// <summary>Forgets the current traffic maneuver, for example after a respawn.</summary>
    public void Reset()
    {
        _adjustment = 0f;
        _passSide = 0;
        _holding = false;
        _driving = false;
        _previousForward = default;
    }

    /// <summary>Computes this step's controls.</summary>
    /// <param name="car">The driven car.</param>
    /// <param name="deltaSeconds">Step length.</param>
    /// <param name="opponents">Cars nearby; do not include the driven one.</param>
    public CourseDriveCommand Update(
        in CourseCarState car, float deltaSeconds, ReadOnlySpan<CourseOpponent> opponents = default)
    {
        if (!(deltaSeconds > 0f && float.IsFinite(deltaSeconds)))
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));
        if (!float.IsFinite(car.ForwardSpeed) || !float.IsFinite(car.LateralOffset))
            throw new ArgumentException("The car state must be finite.", nameof(car));

        var path = _profile.Path;
        var speed = MathF.Max(car.ForwardSpeed, 0f);
        var gripSpeed = MathF.Sqrt(_settings.GripScale);
        var preview = car.Distance + speed * SpeedPreviewSeconds;
        var pace = MathF.Min(_profile.GetSpeed(preview) * gripSpeed, _settings.TopSpeed);

        // Look further ahead when far from the reference, to rejoin it at a shallow angle instead of weaving across.
        var expected = _holding ? _reference : _profile.GetOffset(car.Distance) + _adjustment;
        var astray = _driving ? MathF.Abs(car.LateralOffset - expected) : 0f;
        var lookahead = _settings.LookaheadDistance + speed * _settings.LookaheadSeconds + Math.Clamp(astray - 1f, 0f, 2f);
        var aimDistance = car.Distance + lookahead;
        var aim = path.Sample(aimDistance);
        _profile.GetBounds(aim, out var low, out var high);
        _profile.GetBounds(path.Sample(car.Distance), out var hereLow, out var hereHigh);
        var line = Math.Clamp(_profile.GetOffset(aimDistance) + _settings.LateralBias, low, high);
        if (!_driving)
        {
            // Merge onto the line from wherever the car starts instead of darting across.
            _adjustment = car.LateralOffset - line;
            _driving = true;
        }

        var traffic = AvoidTraffic(car, speed, pace, line,
            MathF.Max(low, hereLow), MathF.Min(high, hereHigh), opponents);

        // In traffic the car keeps its distance from the centreline: the racing line sweeps across the course and would
        // take it through the cars around it. It rejoins the line once clear.
        _clearSeconds = traffic.Busy ? 0f : _clearSeconds + deltaSeconds;
        if (traffic.Busy && !_holding)
        {
            _holding = true;
            _anchor = _reference = Math.Clamp(car.LateralOffset, hereLow, hereHigh);
        }
        else if (_holding && _clearSeconds > ReleaseSeconds)
        {
            _holding = false;
            _adjustment = _reference - line;
        }

        var step = _settings.LateralRate * deltaSeconds;
        float offset;
        if (_holding)
        {
            var wanted = _passSide > 0 ? MathF.Max(_anchor, traffic.Right)
                : _passSide < 0 ? MathF.Min(_anchor, traffic.Left)
                : _anchor;
            // Ease into the wanted offset so the car does not overshoot it.
            _reference += Math.Clamp((wanted - _reference) * MathF.Min(PassingEasingRate * deltaSeconds, 1f), -step, step);
            _adjustment = _reference - line;
            offset = _reference;
        }
        else
        {
            _adjustment += Math.Clamp(-_adjustment * MathF.Min(EasingRate * deltaSeconds, 1f), -step, step);
            offset = line + _adjustment;
        }

        // Cars beside us bound the offset at once, without easing.
        offset = Math.Clamp(offset, traffic.Minimum, traffic.Maximum);
        // Pursuit cuts corners; aim past the bound while the car is still inside it.
        offset += MathF.Max(0f, traffic.Minimum - car.LateralOffset) + MathF.Min(0f, traffic.Maximum - car.LateralOffset);
        offset = Math.Clamp(offset, low, high);
        // Holding an offset on the inside of a bend, the same corner cutting would take the car past the course bound.
        if (_holding)
            offset += MathF.Max(0f, hereLow - car.LateralOffset) + MathF.Min(0f, hereHigh - car.LateralOffset);

        // The profile's speed holds on its line only; away from it, use what the course allows at this offset.
        var parallel = _holding ? 1 : MathF.Abs(_adjustment) > OffLineDistance ? 2 : 0;
        var heldOffset = _holding ? offset : car.LateralOffset;
        var target = MathF.Min(SpeedAt(preview, heldOffset, parallel) * gripSpeed, _settings.TopSpeed);
        target = MathF.Min(target, traffic.SpeedCap);

        // Pure pursuit toward the aim point, in the car's own plane.
        var toAim = aim.Position + aim.Right * offset - car.Position;
        var right = Vector3.Transform(Vector3.UnitX, car.Orientation);
        var forward = Vector3.Transform(-Vector3.UnitZ, car.Orientation);
        var x = Vector3.Dot(toAim, right);
        var z = Vector3.Dot(toAim, forward);
        var factor = Math.Clamp(1f - speed / _settings.SteerFadeSpeed, _settings.MinSteerFactor, 1f);
        var angle = MathF.Atan(_settings.Wheelbase * 2f * x / MathF.Max(x * x + z * z, 1f));
        // Damp the yaw toward the rate the pursuit arc needs, or the car weaves and spins at speed.
        var yawRate = _previousForward == default ? 0f : Vector3.Dot(forward - _previousForward, right) / deltaSeconds;
        _previousForward = forward;
        var wantedYawRate = speed * MathF.Tan(angle) / _settings.Wheelbase;
        angle += YawDampingSeconds * (wantedYawRate - yawRate);
        // Asking for more than the tires can turn at this speed only slides or spins the car.
        var useful = MathF.Atan(_settings.Wheelbase * _profile.Limits.LateralAcceleration * _settings.GripScale
            / MathF.Max(speed * speed, 1f)) + SlipAllowanceRadians;
        angle = Math.Clamp(angle, -useful, useful);
        var steer = Math.Clamp(angle / (_settings.MaxSteerAngle * factor), -1f, 1f);
        if (z < 0f)
        {
            // Facing away: turn around at low speed.
            steer = x >= 0f ? 1f : -1f;
            target = MathF.Min(target, 5f);
        }

        // Come back gently from off the course or from a slide across it.
        var here = path.Sample(car.Distance);
        if (car.LateralOffset > here.RightHalfWidth || car.LateralOffset < -here.LeftHalfWidth
            || Vector3.Dot(forward, here.Forward) < 0.85f)
            target = MathF.Min(target, RecoverySpeed);

        // Acceleration the profile asks for here, plus a correction of the speed error.
        var ahead = preview + MathF.Max(speed * 0.1f, 1f);
        var now = SpeedAt(preview, heldOffset, parallel);
        var next = SpeedAt(ahead, heldOffset, parallel);
        var feedForward = target < now * gripSpeed - 0.01f
            ? 0f
            : (next * next - now * now) * _settings.GripScale / (2f * path.WrapDistance(MathF.Max(speed * 0.1f, 1f)));
        var acceleration = feedForward + SpeedGain * (target - car.ForwardSpeed);
        var throttle = Math.Clamp(acceleration / _profile.Limits.Acceleration, 0f, 1f);
        var brake = acceleration < -0.3f ? Math.Clamp(-acceleration / _profile.Limits.BrakingDeceleration, 0f, 1f) : 0f;
        // Braking hard while turning locks the front wheels and the car runs wide, so share the grip.
        var cornering = Math.Clamp(speed * speed * MathF.Abs(MathF.Tan(angle)) / _settings.Wheelbase
            / (_profile.Limits.LateralAcceleration * _settings.GripScale), 0f, 1f);
        brake = MathF.Min(brake, MathF.Max(MinimumCornerBrake, MathF.Sqrt(1f - cornering * cornering)));
        if (target < 0.5f && speed < 1f)
        {
            throttle = 0f;
            brake = 1f;
        }

        return new CourseDriveCommand(steer, throttle, brake, target, offset);
    }

    // mode 0: on the line; 1: parallel to the course; 2: between them, the slower of both.
    private float SpeedAt(float distance, float offset, int mode) => mode switch
    {
        0 => _profile.GetSpeed(distance),
        1 => _profile.GetParallelSpeed(distance, offset),
        _ => MathF.Min(_profile.GetSpeed(distance), _profile.GetParallelSpeed(distance, offset)),
    };

    private (bool Busy, float Left, float Right, float SpeedCap, float Minimum, float Maximum) AvoidTraffic(
        in CourseCarState car, float speed, float pace, float line, float low, float high,
        ReadOnlySpan<CourseOpponent> opponents)
    {
        var halfWidth = _profile.Limits.HalfWidth;
        var horizon = MathF.Max(20f, speed * 3f);
        var alongside = _settings.Length + 1.5f;
        var blockerGap = float.PositiveInfinity;
        CourseOpponent blocker = default;

        foreach (var other in opponents)
        {
            var gap = Gap(other.Distance, car.Distance);
            if (gap <= 0f || gap > horizon) continue;

            var closing = MathF.Max(pace, speed) - other.Speed;
            // Leave the line only for a car that will be reached soon.
            if (closing <= (_passSide != 0 ? -1f : 1f)
                || gap > _settings.Length + _settings.FollowGap + MathF.Max(closing, 3f) * EngageSeconds)
                continue;

            Predict(other, gap, speed, out var leftmost, out var rightmost);
            var room = halfWidth + other.HalfWidth + _settings.SideClearance;
            // Also in the way when rejoining the line would mean crossing over it.
            var inTheWay = line > leftmost - room && line < rightmost + room
                || car.LateralOffset > leftmost - room && car.LateralOffset < rightmost + room
                || (line - other.LateralOffset) * (car.LateralOffset - other.LateralOffset) < 0f;
            if (inTheWay && gap < blockerGap)
            {
                blocker = other;
                blockerGap = gap;
            }
        }

        float passLeft = 0f, passRight = 0f;
        if (float.IsFinite(blockerGap))
        {
            Predict(blocker, blockerGap, speed, out var leftmost, out var rightmost);
            var clear = halfWidth + blocker.HalfWidth + _settings.SideClearance;
            passRight = rightmost + clear;
            passLeft = leftmost - clear;
            // Past a still obstacle there is no drift to allow for: squeeze by at the course bound if need be.
            if (blocker.Speed < 1f)
            {
                var least = halfWidth + blocker.HalfWidth + Margin(blocker);
                passRight = MathF.Max(MathF.Min(passRight, high), rightmost + least);
                passLeft = MathF.Min(MathF.Max(passLeft, low), leftmost - least);
            }

            var rightFits = passRight <= high && !Occupied(passRight, blockerGap, car.Distance, opponents)
                && CanHold(car, speed, MathF.Max(car.LateralOffset, passRight), blocker);
            var leftFits = passLeft >= low && !Occupied(passLeft, blockerGap, car.Distance, opponents)
                && CanHold(car, speed, MathF.Min(car.LateralOffset, passLeft), blocker);
            // A side with full room beats squeezing by; then the one that needs the least movement.
            var rightCost = passRight - rightmost >= clear - 0.01f ? 0f : SqueezeCost;
            var leftCost = leftmost - passLeft >= clear - 0.01f ? 0f : SqueezeCost;
            var reach = _settings.LateralRate * MathF.Max(blockerGap - _settings.Length, 0f) / MathF.Max(speed, 1f);
            var rightMove = MathF.Max(passRight - car.LateralOffset, 0f);
            var leftMove = MathF.Max(car.LateralOffset - passLeft, 0f);
            rightCost += rightMove > reach ? rightMove + OutOfReachCost : rightMove;
            leftCost += leftMove > reach ? leftMove + OutOfReachCost : leftMove;
            // Keep the chosen side while it still fits, but look again at the next still obstacle.
            var same = blocker.Speed >= 1f || blocker.Distance == _passed;
            _passed = blocker.Distance;
            if (!(same && (_passSide > 0 && rightFits || _passSide < 0 && leftFits)))
            {
                _passSide = rightFits && leftFits ? rightCost <= leftCost ? 1 : -1
                    : rightFits ? 1 : leftFits ? -1 : 0;
            }
        }
        else
        {
            _passSide = 0;
        }

        var cap = float.PositiveInfinity;
        var minimum = float.NegativeInfinity;
        var maximum = float.PositiveInfinity;
        var beside = false;
        foreach (var other in opponents)
        {
            var gap = Gap(other.Distance, car.Distance);
            if (gap < -alongside || gap > horizon) continue;

            Predict(other, MathF.Abs(gap), speed, out var leftmost, out var rightmost);
            var contact = halfWidth + other.HalfWidth;
            // Signed room between the cars; negative when their paths overlap.
            var separation = MathF.Max(car.LateralOffset - rightmost, leftmost - car.LateralOffset);
            // A still obstacle needs less room than a moving car, which may drift.
            var still = other.Speed < 1f;
            var drift = still ? 0.1f : _settings.SideClearance * 0.5f;
            if (gap > 0f && separation < contact + drift)
            {
                var free = gap - _settings.Length - _settings.FollowGap;
                var passing = _passSide != 0 && other.Distance == blocker.Distance;
                var sideways = contact + Margin(other) - separation;
                float follow;
                if (passing && still)
                {
                    // Going round: slow only as much as moving aside in time needs, and never stop short of it.
                    follow = MathF.Max(MathF.Max(gap - _settings.Length, 0f) / (0.3f + sideways / AssumedLateralSpeed),
                        CreepSpeed);
                }
                else if (passing && free > (speed - other.Speed) * (0.5f + sideways / AssumedLateralSpeed))
                {
                    follow = float.PositiveInfinity;
                }
                else
                {
                    // In its lane: never close faster than braking can undo before the follow gap.
                    var braking = _profile.Limits.BrakingDeceleration * 0.5f;
                    follow = free > 0f
                        ? MathF.Sqrt(other.Speed * MathF.Abs(other.Speed) + 2f * braking * free)
                        : other.Speed + free;
                    follow = float.IsFinite(follow) ? MathF.Max(follow, 0f) : 0f;
                }

                cap = MathF.Min(cap, follow);
            }

            // Do not turn into a car that is beside us.
            if (MathF.Abs(gap) > alongside) continue;

            // Very tight bends have no room for two abreast, whatever their offsets say: the car behind drops back.
            if (gap > 0f && other.Speed >= 1f && IsTight(car.Distance, gap))
                cap = MathF.Min(cap, MathF.Max(other.Speed - YieldSpeed, 0f));

            var clear = contact + Margin(other);
            // A car well to the side bounds nothing the course does not.
            if (car.LateralOffset >= other.LateralOffset) minimum = MathF.Max(minimum, rightmost + clear);
            else maximum = MathF.Min(maximum, leftmost - clear);
            beside |= other.Speed >= 1f || separation < clear;
        }

        // Boxed in from both sides: hold the middle of what is left.
        if (minimum > maximum) minimum = maximum = (minimum + maximum) * 0.5f;
        return (_passSide != 0 || beside, passLeft, passRight, cap, minimum, maximum);
    }

    // Room to leave beside an opponent, on top of the two half widths.
    private float Margin(in CourseOpponent other) =>
        other.Speed < 1f ? _settings.SideClearance * 0.5f : _settings.SideClearance;

    // Whether the course turns within about two car lengths' radius from here to past a car ahead.
    private bool IsTight(float distance, float gap)
    {
        var reach = gap + _settings.Length;
        for (var ahead = 0f; ahead <= reach; ahead += 2f)
        {
            if (MathF.Abs(_profile.Path.Sample(distance + ahead).Curvature) * _settings.Length > TightTurn)
                return true;
        }

        return false;
    }

    // The range of offsets an opponent may cover until the cars meet.
    private void Predict(in CourseOpponent other, float gap, float speed, out float leftmost, out float rightmost)
    {
        var seconds = MathF.Min(MathF.Max(gap - _settings.Length, 0f) / MathF.Max(speed - other.Speed, 1f), 1f) + 0.3f;
        var later = other.LateralOffset + other.LateralSpeed * seconds;
        var sample = _profile.Path.Sample(other.Distance);
        _profile.GetBounds(sample, out var low, out var high);
        later = Math.Clamp(later, MathF.Min(low, other.LateralOffset), MathF.Max(high, other.LateralOffset));
        leftmost = MathF.Min(other.LateralOffset, later);
        rightmost = MathF.Max(other.LateralOffset, later);
    }

    // Do not start a pass the car is too fast to make; a still obstacle has to be avoided regardless.
    private bool CanHold(in CourseCarState car, float speed, float offset, in CourseOpponent blocker) =>
        _holding || blocker.Speed < 1f
        || speed <= _profile.GetParallelSpeed(car.Distance + speed * SpeedPreviewSeconds, offset)
            * MathF.Sqrt(_settings.GripScale) + HoldSpeedMargin;

    // Signed distance from one car to another, the short way round on closed paths.
    private float Gap(float to, float from)
    {
        var path = _profile.Path;
        var gap = to - from;
        return path.IsClosed ? gap - path.Length * MathF.Floor(gap / path.Length + 0.5f) : gap;
    }

    // Whether a car next to the blocker takes the passing lane.
    private bool Occupied(float offset, float blockerGap, float distance, ReadOnlySpan<CourseOpponent> opponents)
    {
        foreach (var other in opponents)
        {
            if (MathF.Abs(Gap(other.Distance, distance) - blockerGap) < _settings.Length * 2f
                && MathF.Abs(offset - other.LateralOffset) < _profile.Limits.HalfWidth + other.HalfWidth + 0.2f)
                return true;
        }

        return false;
    }
}
