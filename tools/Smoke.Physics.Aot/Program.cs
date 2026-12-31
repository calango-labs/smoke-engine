using Smoke.Mathematics.Tests;
using Smoke.Physics.Aot;
using Smoke.Physics.Tests;

if (args is ["--profile-characters", ..])
{
    if (args.Length > 3)
        throw new ArgumentException("Usage: --profile-characters [steps [count]]");
    CharacterProfile.Run(args.Length > 1 ? int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 600,
        args.Length > 2 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : null);
    return;
}

ViewFrustumCases.ValidateClipBoundaries();
ViewFrustumCases.ValidateTransformedBounds();
ViewFrustumCases.ValidateLinearColorAndOklab();
PhysicsCases.ValidateBounds();
PhysicsCases.ValidateBoxSweeps();
PhysicsCases.ValidatePhysicsSimulation();
PhysicsCases.ValidateSceneTransformOrder();
PhysicsCases.ValidatePhysicsBodyLifetime();
PhysicsCases.ValidatePhysicsRaycasts();
PhysicsCases.ValidatePhysicsArguments();
PhysicsCases.ValidateSubsteppingAndThreadDispatcher();
PhysicsCases.ValidateSharedShapesAndRemoval();
PhysicsCases.ValidateVolumetricTriggersWithoutPhysicalResponse();
PhysicsCases.ValidateSleepingBodiesKeepTriggerOverlaps();
PhysicsCases.ValidateSettlingPopulationAllocations();

Console.WriteLine("Native AOT bounds, view frustum, swept collision, rigid bodies, shared shapes, triggers, scene transforms, and raycasts: PASS");

CharacterControllerCases.ValidateFlatGround();
CharacterControllerCases.ValidateSteps();
CharacterControllerCases.ValidateSlopes();
CharacterControllerCases.ValidateWallSlide();
CharacterControllerCases.ValidateFallAndLanding();
CharacterControllerCases.ValidatePushingDynamicBodies();
CharacterControllerCases.ValidateCharacterContacts();
CharacterControllerCases.ValidateDynamicBodiesPushCharacters();
CharacterControllerCases.ValidateMovingPlatform();
CharacterControllerCases.ValidateDeterministicReplay();
CharacterControllerCases.ValidateCharacterArguments();

Console.WriteLine("Native AOT character controller walking, steps, slopes, wall sliding, landing, contacts, pushing, moving platforms, and replay: PASS");

ActiveRagdollCases.ValidateConstraintStabilityUnderGravity();
PhysicsCases.ValidateSweptContinuousCollision();
PhysicsCases.ValidateDeformableContactAndRemoval();
Console.WriteLine("Native AOT swept continuous collision, canvas contact, and rope anchors: PASS");
ActiveRagdollCases.ValidateActiveMusclesHoldTargetPostureBetterThanLimp();
ActiveRagdollCases.ValidateHitImpulseDeflectsLimbAndRecovers();
ActiveRagdollCases.ValidateStumbleToDeathFadesToSettledOrientation();
ActiveRagdollCases.ValidateLimpRagdollDampsHeadTwist();
ActiveRagdollCases.ValidateBraceForImpactWhenFalling();
ActiveRagdollCases.ValidateNonCollidingGroupPreventsSelfCollisionOnly();
ActiveRagdollCases.ValidateZeroAllocationHotLoop();

Console.WriteLine("Native AOT active ragdoll constraints, angular servos, hit recovery, stumble-to-death, brace reflex, and zero-allocation hot loop: PASS");

VehicleControllerCases.ValidateSuspensionSettlesOnFlatGround();
VehicleControllerCases.ValidateAccelerationSteeringAndBraking();
VehicleControllerCases.ValidateZeroAllocationHotLoop();

Console.WriteLine("Native AOT 4-wheel raycast suspension vehicle controller, steering/braking, and zero-allocation hot loop: PASS");
