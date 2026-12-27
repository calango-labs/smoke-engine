using Smoke.Animation;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class HumanoidLocomotionInputTests
{
    [Fact]
    public void LegacyConstructorsAndDeconstructRemainBinaryAndSourceCompatible()
    {
        var nineArg = new HumanoidLocomotionInput(true, 0f, 0f, true, false, false, Vector2.UnitY, 0.25f, 1f / 60f);
        Assert.Equal(-1f, nineArg.GroundSpeed);
        Assert.False(nineArg.LandedFromTraversal);
        Assert.Equal(0.6f, nineArg.StrafeWalkInputThreshold);
        Assert.Equal(-1f, nineArg.BlendedStrideMeters);
        Assert.Equal(-1f, nineArg.FreeWalkToRunSpeed);
        Assert.Equal(-1f, nineArg.FreeRunToWalkSpeed);

        var tenArgNamed = new HumanoidLocomotionInput(true, 1f, 0f, true, false, false, Vector2.UnitY, 0f, 0.016f, GroundSpeed: 2.2f);
        Assert.Equal(2.2f, tenArgNamed.GroundSpeed);
        Assert.Equal(-1f, tenArgNamed.BlendedStrideMeters);

        var twelveArg = new HumanoidLocomotionInput(true, 1.5f, -0.5f, true, false, true, new Vector2(0.5f, 0.5f), 0.7f, 0.02f, 3.1f, true, 0.45f);
        var (isGrounded, feetY, verticalSpeed, isMoving, isSprinting, isStrafing, moveInput, cameraYaw, deltaSeconds, groundSpeed, landed, threshold) = twelveArg;
        Assert.True(isGrounded);
        Assert.Equal(1.5f, feetY);
        Assert.Equal(-0.5f, verticalSpeed);
        Assert.True(isMoving);
        Assert.False(isSprinting);
        Assert.True(isStrafing);
        Assert.Equal(new Vector2(0.5f, 0.5f), moveInput);
        Assert.Equal(0.7f, cameraYaw);
        Assert.Equal(0.02f, deltaSeconds);
        Assert.Equal(3.1f, groundSpeed);
        Assert.True(landed);
        Assert.Equal(0.45f, threshold);
    }

    [Fact]
    public void ExtendedConstructorAndInitPropertiesSupportOptionalCalibrationFields()
    {
        var fifteenArgNamed = new HumanoidLocomotionInput(
            IsGrounded: true,
            FeetY: 0f,
            VerticalSpeed: 0f,
            IsMoving: true,
            IsSprinting: false,
            IsStrafing: false,
            MoveInput: Vector2.UnitY,
            CameraYaw: 0f,
            DeltaSeconds: 1f / 60f,
            GroundSpeed: 2.0f,
            LandedFromTraversal: false,
            StrafeWalkInputThreshold: 0.6f,
            BlendedStrideMeters: 1.8f,
            FreeWalkToRunSpeed: 2.4f,
            FreeRunToWalkSpeed: 1.9f);
        Assert.Equal(1.8f, fifteenArgNamed.BlendedStrideMeters);
        Assert.Equal(2.4f, fifteenArgNamed.FreeWalkToRunSpeed);
        Assert.Equal(1.9f, fifteenArgNamed.FreeRunToWalkSpeed);

        var viaInit = new HumanoidLocomotionInput(true, 0f, 0f, true, false, false, Vector2.UnitY, 0f, 1f / 60f, 2.0f)
        {
            BlendedStrideMeters = 1.6f,
            FreeWalkToRunSpeed = 2.3f,
            FreeRunToWalkSpeed = 1.8f
        };
        Assert.Equal(1.6f, viaInit.BlendedStrideMeters);
        Assert.Equal(2.3f, viaInit.FreeWalkToRunSpeed);
        Assert.Equal(1.8f, viaInit.FreeRunToWalkSpeed);

        var copied = viaInit with { BlendedStrideMeters = 2.1f };
        Assert.Equal(2.1f, copied.BlendedStrideMeters);
        Assert.Equal(2.3f, copied.FreeWalkToRunSpeed);
        Assert.Equal(1.8f, copied.FreeRunToWalkSpeed);
    }

    [Fact]
    public void StateMachineUsesFreeLocomotionHysteresisAndBlendedStrideWithoutAllocating()
    {
        var idle = CreateClip("Idle", 1.0f);
        var walk = CreateClip("Walk", 1.0f);
        var run = CreateClip("Run", 1.0f);
        var clips = new HumanoidLocomotionClipSet(
            Idle: idle,
            Walk: [walk],
            Run: [run],
            Sprint: [],
            TurnLeft: null,
            TurnRight: null,
            JumpBegin: null,
            Fall: null);

        var sm = new HumanoidLocomotionStateMachine();
        var walkInput = new HumanoidLocomotionInput(
            true, 0f, 0f, true, false, false, Vector2.UnitY, 0f, 0.05f,
            GroundSpeed: 1.5f,
            LandedFromTraversal: false,
            StrafeWalkInputThreshold: 0.6f,
            BlendedStrideMeters: 3.0f,
            FreeWalkToRunSpeed: 2.5f,
            FreeRunToWalkSpeed: 1.8f);

        // Start in Walk; speed 2.1 stays in Walk due to hysteresis (walk->run is 2.5).
        var s0 = sm.Step(in clips, in walkInput);
        Assert.Same(walk, s0.Clip);
        // Expected gait phase delta = dt * (groundSpeed * duration / blendedStride) / duration = 0.05 * 1.5 / 3.0 = 0.025.
        Assert.Equal(0.025f, s0.GaitPhase, 4);

        var holdWalk = walkInput with { GroundSpeed = 2.1f };
        var s1 = sm.Step(in clips, in holdWalk);
        Assert.Same(walk, s1.Clip);

        // Exceed walk->run threshold (2.5) -> transitions to Run.
        var toRun = walkInput with { GroundSpeed = 2.7f };
        var s2 = sm.Step(in clips, in toRun);
        Assert.Same(run, s2.Clip);

        // Drop back to 2.1 -> stays in Run due to hysteresis (run->walk is 1.8).
        var holdRun = walkInput with { GroundSpeed = 2.1f };
        var s3 = sm.Step(in clips, in holdRun);
        Assert.Same(run, s3.Clip);

        // Drop below run->walk threshold (1.8) -> returns to Walk.
        var backToWalk = walkInput with { GroundSpeed = 1.6f };
        var s4 = sm.Step(in clips, in backToWalk);
        Assert.Same(walk, s4.Clip);

        // Steady-state allocation check.
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 120; i++)
            _ = sm.Step(in clips, in backToWalk);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static AnimationClip CreateClip(string name, float duration)
    {
        var track = new AnimationTrack(
            joint: 0,
            path: AnimationPath.Translation,
            interpolation: AnimationInterpolation.Linear,
            times: [0f, duration],
            values: [Vector4.Zero, new Vector4(0f, 0f, 1f, 0f)]);
        return new AnimationClip(name, 1, [track]);
    }
}
