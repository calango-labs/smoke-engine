using Xunit;

namespace Smoke.Physics.Tests;

public sealed class ActiveRagdollTests
{
    [Fact]
    public void ArticulatedConstraintsRemainStableUnderGravity() =>
        ActiveRagdollCases.ValidateConstraintStabilityUnderGravity();

    [Fact]
    public void ActiveServoMusclesHoldTargetPostureBetterThanLimp() =>
        ActiveRagdollCases.ValidateActiveMusclesHoldTargetPostureBetterThanLimp();

    [Fact]
    public void HitImpulseDeflectsStruckLimbAndRecoversStiffness() =>
        ActiveRagdollCases.ValidateHitImpulseDeflectsLimbAndRecovers();

    [Fact]
    public void StumbleToDeathFadesSmoothlyAndDetectsLyingOrientation() =>
        ActiveRagdollCases.ValidateStumbleToDeathFadesToSettledOrientation();

    [Fact]
    public void LimpRagdollDampsHeadTwist() =>
        ActiveRagdollCases.ValidateLimpRagdollDampsHeadTwist();

    [Fact]
    public void ResetToPoseRestoresBaseNeckDampingAfterDeath() =>
        ActiveRagdollCases.ValidateResetToPoseRestoresBaseNeckDampingAfterDeath();

    [Fact]
    public void FallingRagdollTriggersBraceForImpactReflex() =>
        ActiveRagdollCases.ValidateBraceForImpactWhenFalling();

    [Fact]
    public void NonCollidingGroupPreventsSelfCollisionWhilePreservingWorldAndPeerContacts() =>
        ActiveRagdollCases.ValidateNonCollidingGroupPreventsSelfCollisionOnly();

    [Fact]
    public void ActiveRagdollHotLoopIsZeroAllocation() =>
        ActiveRagdollCases.ValidateZeroAllocationHotLoop();
}
