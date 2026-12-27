using System.Numerics;

namespace Smoke.Animation;

/// <summary>Eight movement directions relative to the character's facing.</summary>
public enum HumanoidMoveDirection
{
    Forward = 0,
    ForwardLeft = 1,
    ForwardRight = 2,
    Left = 3,
    Right = 4,
    Backward = 5,
    BackwardLeft = 6,
    BackwardRight = 7
}

/// <summary>Clip bindings consumed by <see cref="HumanoidLocomotionStateMachine"/>.</summary>
public readonly record struct HumanoidLocomotionClipSet(
    AnimationClip? Idle,
    AnimationClip?[] Walk,
    AnimationClip?[] Run,
    AnimationClip?[] Sprint,
    AnimationClip? TurnLeft,
    AnimationClip? TurnRight,
    AnimationClip? JumpBegin,
    AnimationClip? Fall,
    IReadOnlyDictionary<AnimationClip, float>? GroundStrides = null,
    AnimationClip? Land = null,
    float LandDurationSeconds = 0.32f)
{
    public bool HasLocomotion =>
        (Walk.Length > 0 && Walk[0] is not null) ||
        (Run.Length > 0 && Run[0] is not null);
}

/// <summary>Per-frame physics and input snapshot for <see cref="HumanoidLocomotionStateMachine"/>.</summary>
public readonly record struct HumanoidLocomotionInput(
    bool IsGrounded,
    float FeetY,
    float VerticalSpeed,
    bool IsMoving,
    bool IsSprinting,
    bool IsStrafing,
    Vector2 MoveInput,
    float CameraYaw,
    float DeltaSeconds,
    float GroundSpeed = -1f,
    bool LandedFromTraversal = false,
    float StrafeWalkInputThreshold = 0.6f)
{
    public float BlendedStrideMeters { get; init; } = -1f;
    public float FreeWalkToRunSpeed { get; init; } = -1f;
    public float FreeRunToWalkSpeed { get; init; } = -1f;

    public HumanoidLocomotionInput(
        bool IsGrounded,
        float FeetY,
        float VerticalSpeed,
        bool IsMoving,
        bool IsSprinting,
        bool IsStrafing,
        Vector2 MoveInput,
        float CameraYaw,
        float DeltaSeconds,
        float GroundSpeed,
        bool LandedFromTraversal,
        float StrafeWalkInputThreshold,
        float BlendedStrideMeters,
        float FreeWalkToRunSpeed = -1f,
        float FreeRunToWalkSpeed = -1f)
        : this(IsGrounded, FeetY, VerticalSpeed, IsMoving, IsSprinting, IsStrafing, MoveInput, CameraYaw, DeltaSeconds, GroundSpeed, LandedFromTraversal, StrafeWalkInputThreshold)
    {
        this.BlendedStrideMeters = BlendedStrideMeters;
        this.FreeWalkToRunSpeed = FreeWalkToRunSpeed;
        this.FreeRunToWalkSpeed = FreeRunToWalkSpeed;
    }
}

/// <summary>Zero-allocation output of one <see cref="HumanoidLocomotionStateMachine.Step"/> call.</summary>
public readonly record struct HumanoidLocomotionSample(
    AnimationClip? Clip,
    float ClipTime,
    AnimationClip? PreviousClip,
    float PreviousClipTime,
    float CrossfadeWeight,
    AnimationClip? DescentGroundClip,
    float DescentGroundTime,
    float DescentWeight,
    bool IsAirborne,
    bool Jumped,
    float AirTime,
    float UngroundedFor,
    float GaitPhase,
    float LeftFootContactWeight = 0f,
    float RightFootContactWeight = 0f,
    FootContactRegion LeftFootContactRegion = FootContactRegion.None,
    FootContactRegion RightFootContactRegion = FootContactRegion.None);

/// <summary>
/// Allocation-free humanoid locomotion, turn-in-place, jump/descent-blend, fall, and crossfade state machine.
/// </summary>
public sealed class HumanoidLocomotionStateMachine
{

    public const float ClipCrossfadeSeconds = 0.26f;
    public const float LandCrossfadeSeconds = 0.18f;
    public const float DescentBlendSeconds = 0.30f;
    public const float LongDropSeconds = 1.0f;
    public const float JumpHoldSeconds = 0.38f;
    public const float Gravity = 9.81f;
    public const float AirborneGraceSeconds = 0.14f;
    public const float StopGraceSeconds = 0.12f;
    public const float JumpTakeoffSkipSeconds = 0.30f;
    public const float AirClipCrossfadeSeconds = 0.08f;
    public const float TurnInPlaceRadiansPerSecond = 1.2f;
    public const float FreeWalkToRunSpeed = 2.05f;
    public const float FreeRunToWalkSpeed = 1.75f;
    private const float MaxGroundPlaybackRate = 1.75f;

    private AnimationClip? _clipNow;
    private AnimationClip? _clipPrev;
    private float _clipPrevTime;
    private float _lastClipTime;
    private float _lastPlaybackRate;
    private float _previousPlaybackRate;
    private bool _previousClipLoops;
    private Crossfade _fade;
    private float _lastGroundY;
    private float _descentWeight;
    private float _prevDescentWeight;
    private AnimationClip? _descentGroundClip;
    private float _descentGroundTime;
    private float _airTime;
    private float _expectedJumpSeconds;
    private float _landingTime;
    private float _landingDuration;
    private bool _jumped;
    private float _lastCameraYaw;
    private float _yawRate;
    private float _idleClock;
    private float _gaitPhase;
    private float _ungroundedFor;
    private float _stoppedFor;

    public HumanoidLocomotionStateMachine() => Reset();

    /// <summary>Restarts locomotion, crossfade and airborne clocks without replacing the machine.</summary>
    public void Reset()
    {
        _clipNow = default;
        _clipPrev = default;
        _clipPrevTime = default;
        _lastClipTime = default;
        _lastPlaybackRate = 1f;
        _previousPlaybackRate = 1f;
        _previousClipLoops = true;
        _fade = new(0f, 0f);
        _lastGroundY = default;
        _descentWeight = default;
        _prevDescentWeight = default;
        _descentGroundClip = default;
        _descentGroundTime = default;
        _airTime = default;
        _expectedJumpSeconds = default;
        _landingTime = default;
        _landingDuration = default;
        _jumped = default;
        _lastCameraYaw = default;
        _yawRate = default;
        _idleClock = default;
        _gaitPhase = default;
        _ungroundedFor = default;
        _stoppedFor = StopGraceSeconds;
    }

    public AnimationClip? CurrentClip => _clipNow;
    public AnimationClip? PreviousClip => _clipPrev;
    public float CrossfadeWeight => _clipPrev is null ? 1f : _fade.Weight;
    public float DescentWeight => _descentWeight;
    public float GaitPhase => _gaitPhase;

    public HumanoidLocomotionSample Step(in HumanoidLocomotionClipSet clips, in HumanoidLocomotionInput input)
    {
        var dt = Math.Clamp(input.DeltaSeconds, 0f, 0.1f);
        var yawDelta = MathF.Atan2(MathF.Sin(input.CameraYaw - _lastCameraYaw), MathF.Cos(input.CameraYaw - _lastCameraYaw));
        _lastCameraYaw = input.CameraYaw;
        _yawRate = dt > 1e-5f ? _yawRate + (yawDelta / dt - _yawRate) * Math.Min(1f, dt * 10f) : _yawRate;
        _idleClock += dt;

        var verticalSpeed = input.VerticalSpeed;
        _ungroundedFor = !input.IsGrounded ? _ungroundedFor + dt : 0f;
        _stoppedFor = input.IsMoving ? 0f : _stoppedFor + dt;
        _prevDescentWeight = _descentWeight;
        _descentWeight = 0f;
        _descentGroundClip = null;
        if (input.IsGrounded)
            _lastGroundY = input.FeetY;

        var airborne = !input.IsGrounded &&
            (_airTime > 0f || _ungroundedFor > AirborneGraceSeconds || verticalSpeed > 1.5f);
        var moving = input.IsMoving || _stoppedFor < StopGraceSeconds;

        AnimationClip? chosen;
        float clipTime;
        var playbackRate = 1f;

        if (airborne)
        {
            if (_airTime == 0f)
            {
                _jumped = verticalSpeed > 1.5f;
                _expectedJumpSeconds = 2f * MathF.Max(0f, verticalSpeed) / Gravity + dt;
            }
            _airTime += dt;
            _landingTime = 0f;
            var begin = clips.JumpBegin;
            var takeoffLength = begin is null ? 0f : MathF.Max(0f, begin.Duration - JumpTakeoffSkipSeconds);
            if (_jumped && begin is not null && clips.Land is not null &&
                _airTime < _expectedJumpSeconds + AirborneGraceSeconds)
            {
                chosen = begin;
                clipTime = begin.Duration * Math.Clamp((_airTime - dt) / _expectedJumpSeconds, 0f, 1f);
            }
            else if (_jumped && begin is not null && clips.Land is null && _airTime < LongDropSeconds)
            {
                clipTime = MathF.Min(JumpTakeoffSkipSeconds + _airTime, JumpHoldSeconds);
                if (verticalSpeed < 0f)
                    ComputeDescentBlend(in clips, input.FeetY, verticalSpeed, moving, input.IsSprinting);
                chosen = begin;
            }
            else
            {
                var fall = clips.Fall ?? begin;
                var inAir = _airTime - (_jumped && begin is not null
                    ? (clips.Land is not null ? _expectedJumpSeconds + AirborneGraceSeconds : takeoffLength)
                    : 0f);
                clipTime = fall is { Duration: > 1e-4f } ? MathF.Max(0f, inAir) % fall.Duration : 0f;
                chosen = fall;
            }
        }
        else
        {
            if (input.IsGrounded && (input.LandedFromTraversal || _jumped || _airTime >= DescentBlendSeconds) &&
                clips.Land is { Duration: > 1e-4f })
            {
                _landingDuration = clips.LandDurationSeconds * (moving ? 0.65f : 1f);
                _landingTime = _landingDuration;
            }

            _airTime = 0f;
            _jumped = false;

            if (_landingTime > 0f && clips.Land is { Duration: > 1e-4f } land)
            {
                chosen = land;
                playbackRate = land.Duration / _landingDuration;
                clipTime = land.Duration - _landingTime * playbackRate;
                _landingTime = MathF.Max(0f, _landingTime - dt);
            }
            else if (moving)
            {
                const int forward = (int)HumanoidMoveDirection.Forward;
                var direction = input.IsStrafing
                    ? (int)ClassifyMoveDirection(input.MoveInput)
                    : forward;
                var strafeGait = input.MoveInput.LengthSquared() < input.StrafeWalkInputThreshold * input.StrafeWalkInputThreshold ? clips.Walk : clips.Run;
                var alternateGait = ReferenceEquals(strafeGait, clips.Walk) ? clips.Run : clips.Walk;
                var freeWalk = false;
                if (!input.IsStrafing && !input.IsSprinting && clips.Walk.Length > forward && clips.Walk[forward] is not null)
                {
                    var wasWalking = ReferenceEquals(_clipNow, clips.Walk[forward]);
                    if (!input.IsMoving)
                    {
                        freeWalk = wasWalking;
                    }
                    else
                    {
                        var lightStick = input.MoveInput.LengthSquared() < input.StrafeWalkInputThreshold * input.StrafeWalkInputThreshold;
                        if (input.GroundSpeed >= 0f)
                        {
                            var walkToRun = input.FreeWalkToRunSpeed > 0f ? input.FreeWalkToRunSpeed : FreeWalkToRunSpeed;
                            var runToWalk = input.FreeRunToWalkSpeed > 0f ? MathF.Min(input.FreeRunToWalkSpeed, walkToRun) : MathF.Min(FreeRunToWalkSpeed, walkToRun);
                            var threshold = wasWalking ? walkToRun : runToWalk;
                            freeWalk = lightStick || input.GroundSpeed < threshold;
                        }
                        else
                        {
                            freeWalk = lightStick;
                        }
                    }
                }
                chosen = input.IsSprinting
                    ? (GetClip(clips.Sprint, direction) ?? GetClip(clips.Sprint, forward) ?? GetClip(clips.Run, direction) ?? GetClip(clips.Run, forward) ?? GetClip(clips.Walk, direction) ?? GetClip(clips.Walk, forward))
                    : input.IsStrafing
                        ? (GetClip(strafeGait, direction) ?? GetClip(alternateGait, direction) ?? GetClip(strafeGait, forward) ?? GetClip(alternateGait, forward))
                        : freeWalk
                            ? (GetClip(clips.Walk, forward) ?? GetClip(clips.Run, forward))
                            : (GetClip(clips.Run, direction) ?? GetClip(clips.Run, forward) ?? GetClip(clips.Walk, direction) ?? GetClip(clips.Walk, forward));
                if (chosen is { Duration: > 1e-4f })
                {
                    if (input.GroundSpeed >= 0f)
                    {
                        var stride = input.BlendedStrideMeters > 1e-4f ? input.BlendedStrideMeters : 0f;
                        if (stride <= 1e-4f)
                        {
                            if (chosen.Metadata is { IsValidated: true, StrideDistanceMeters: > 1e-4f } metadata)
                                stride = metadata.StrideDistanceMeters;
                            else if (clips.GroundStrides?.TryGetValue(chosen, out var measuredStride) == true)
                                stride = measuredStride;
                        }

                        if (stride > 1e-4f)
                            playbackRate = MathF.Min(input.GroundSpeed * chosen.Duration / stride, MaxGroundPlaybackRate);
                    }
                    _gaitPhase = (_gaitPhase + dt * playbackRate / chosen.Duration) % 1f;
                    clipTime = MapGaitPhaseToClipTime(chosen, _gaitPhase);
                }
                else
                {
                    clipTime = 0f;
                }
            }
            else
            {
                var turning = MathF.Abs(_yawRate) > TurnInPlaceRadiansPerSecond;
                var turn = turning ? (_yawRate > 0f ? clips.TurnLeft : clips.TurnRight) : null;
                chosen = turn ?? clips.Idle;
                clipTime = chosen is { Duration: > 1e-4f } ? _idleClock % chosen.Duration : 0f;
            }
        }

        AdvanceCrossfade(chosen, clipTime, clips.JumpBegin, clips.Fall, dt, playbackRate, clips.Land);
        return CaptureSample(chosen, clipTime, airborne);
    }

    /// <summary>Crossfades preselected clips when the caller has a basic locomotion set and an external playback clock.</summary>
    public HumanoidLocomotionSample StepSelectedClip(AnimationClip? clip, float clipTime, float deltaSeconds)
    {
        AdvanceCrossfade(clip, clipTime, null, null, Math.Clamp(deltaSeconds, 0f, 0.1f), 1f);
        return CaptureSample(clip, clipTime, airborne: false);
    }

    private void AdvanceCrossfade(AnimationClip? chosen, float clipTime, AnimationClip? jump, AnimationClip? fall, float dt,
        float playbackRate, AnimationClip? land = null)
    {
        if (chosen is not { Duration: > 1e-4f })
            return;

        if (!ReferenceEquals(chosen, _clipNow))
        {
            _clipPrev = _clipNow;
            _clipPrevTime = _lastClipTime;
            _previousPlaybackRate = _lastPlaybackRate;
            _clipNow = chosen;
            var airClip = ReferenceEquals(chosen, jump) || ReferenceEquals(chosen, fall);
            var fromAir = _clipPrev is not null && (ReferenceEquals(_clipPrev, jump) || ReferenceEquals(_clipPrev, fall));
            _previousClipLoops = !fromAir && !ReferenceEquals(_clipPrev, land);
            _fade = _clipPrev is null
                ? new Crossfade(0f, 0f)
                : Crossfade.Start(airClip || ReferenceEquals(chosen, land) ? AirClipCrossfadeSeconds
                    : fromAir ? (_prevDescentWeight > 0.85f ? 0.04f : LandCrossfadeSeconds)
                    : ReferenceEquals(_clipPrev, land) ? LandCrossfadeSeconds : ClipCrossfadeSeconds);
        }
        _lastClipTime = clipTime;
        _lastPlaybackRate = playbackRate;

        if (_clipPrev is not null && !_fade.IsComplete)
        {
            _fade.Advance(dt);
            _clipPrevTime += dt * _previousPlaybackRate;
        }
        else
        {
            _clipPrev = null;
        }
    }

    private HumanoidLocomotionSample CaptureSample(AnimationClip? chosen, float clipTime, bool airborne)
    {
        var prevTime = _clipPrev is { Duration: > 1e-4f } prev
            ? (_previousClipLoops ? _clipPrevTime % prev.Duration : MathF.Min(_clipPrevTime, prev.Duration))
            : 0f;
        var fadeWeight = _clipPrev is null ? 1f : _fade.Weight;

        EvaluateFootContacts(chosen, clipTime, _clipPrev, prevTime, fadeWeight, airborne,
            out var leftWeight, out var rightWeight, out var leftRegion, out var rightRegion);

        return new HumanoidLocomotionSample(
            chosen,
            clipTime,
            _clipPrev,
            prevTime,
            fadeWeight,
            _descentGroundClip,
            _descentGroundTime,
            _descentWeight,
            airborne,
            _jumped,
            _airTime,
            _ungroundedFor,
            _gaitPhase,
            leftWeight,
            rightWeight,
            leftRegion,
            rightRegion);
    }

    private static float MapGaitPhaseToClipTime(AnimationClip clip, float gaitPhase) =>
        SyncGroupClock.MapPhaseToClipTime(clip, gaitPhase);

    private static void EvaluateFootContacts(
        AnimationClip? current,
        float currentTime,
        AnimationClip? previous,
        float previousTime,
        float fadeWeight,
        bool airborne,
        out float leftWeight,
        out float rightWeight,
        out FootContactRegion leftRegion,
        out FootContactRegion rightRegion)
    {
        if (airborne)
        {
            leftWeight = 0f;
            rightWeight = 0f;
            leftRegion = FootContactRegion.None;
            rightRegion = FootContactRegion.None;
            return;
        }

        EvaluateSingleFoot(FootSide.Left, current, currentTime, previous, previousTime, fadeWeight, out leftWeight, out leftRegion);
        EvaluateSingleFoot(FootSide.Right, current, currentTime, previous, previousTime, fadeWeight, out rightWeight, out rightRegion);
    }

    private static void EvaluateSingleFoot(
        FootSide side,
        AnimationClip? current,
        float currentTime,
        AnimationClip? previous,
        float previousTime,
        float fadeWeight,
        out float weight,
        out FootContactRegion region)
    {
        var curWeight = 0f;
        var curRegion = FootContactRegion.None;
        if (current is { Duration: > 1e-4f, Metadata: { IsValidated: true } curMeta })
            curRegion = curMeta.GetContactRegion(side, currentTime / current.Duration, out curWeight);

        if (previous is null || fadeWeight >= 1f)
        {
            weight = curWeight;
            region = curRegion;
            return;
        }

        var prevWeight = 0f;
        var prevRegion = FootContactRegion.None;
        if (previous is { Duration: > 1e-4f, Metadata: { IsValidated: true } prevMeta })
            prevRegion = prevMeta.GetContactRegion(side, previousTime / previous.Duration, out prevWeight);

        var t = Math.Clamp(fadeWeight, 0f, 1f);
        weight = prevWeight + (curWeight - prevWeight) * t;
        region = curWeight * t >= prevWeight * (1f - t) ? curRegion : prevRegion;
    }

    public static HumanoidMoveDirection ClassifyMoveDirection(Vector2 input)
    {
        var angle = MathF.Atan2(input.X, input.Y);
        var sector = (int)MathF.Round(angle / (MathF.PI / 4f));
        sector = ((sector % 8) + 8) % 8;
        return sector switch
        {
            0 => HumanoidMoveDirection.Forward,
            1 => HumanoidMoveDirection.ForwardRight,
            2 => HumanoidMoveDirection.Right,
            3 => HumanoidMoveDirection.BackwardRight,
            4 => HumanoidMoveDirection.Backward,
            5 => HumanoidMoveDirection.BackwardLeft,
            6 => HumanoidMoveDirection.Left,
            _ => HumanoidMoveDirection.ForwardLeft
        };
    }

    private void ComputeDescentBlend(in HumanoidLocomotionClipSet clips, float y, float verticalSpeed, bool moving, bool isSprinting)
    {
        var remaining = (verticalSpeed + MathF.Sqrt(verticalSpeed * verticalSpeed +
            2f * Gravity * MathF.Max(0f, y - _lastGroundY))) / Gravity;
        var t = Math.Clamp(1f - remaining / DescentBlendSeconds, 0f, 1f);
        _descentWeight = t * t * (3f - 2f * t);
        if (moving)
        {
            var groundClip = isSprinting
                ? (GetClip(clips.Sprint, 0) ?? GetClip(clips.Run, 0) ?? GetClip(clips.Walk, 0))
                : GetClip(clips.Walk, 0);
            _descentGroundClip = groundClip;
            _descentGroundTime = groundClip is { Duration: > 1e-4f } ? MapGaitPhaseToClipTime(groundClip, _gaitPhase) : 0f;
        }
        else
        {
            _descentGroundClip = clips.Idle;
            _descentGroundTime = _idleClock;
        }
    }

    private static AnimationClip? GetClip(AnimationClip?[] clips, int index) =>
        (uint)index < (uint)clips.Length ? clips[index] : null;
}
