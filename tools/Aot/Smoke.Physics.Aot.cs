#!/usr/bin/env dotnet
#:property PublishAot=true
#:property IsAotCompatible=true
#:project ../../src/Smoke.Core/Smoke.Core.csproj
#:project ../../src/Smoke.Mathematics/Smoke.Mathematics.csproj
#:project ../../src/Smoke.Physics/Smoke.Physics.csproj
#:include ../../tests/Integration/Smoke.Physics.Tests/PhysicsCases.cs
#:include ../../tests/Integration/Smoke.Physics.Tests/CharacterControllerCases.cs
#:include ../../tests/Integration/Smoke.Physics.Tests/ActiveRagdollCases.cs
#:include ../../tests/Integration/Smoke.Physics.Tests/VehicleControllerCases.cs
#:include ../../tests/Integration/Smoke.Mathematics.Tests/ViewFrustumCases.cs

using Smoke.Mathematics.Tests;
using Smoke.Physics.Tests;
using Smoke.Physics;
using System.Diagnostics;
using System.Numerics;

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


/// <summary>Times character controller steps on the shared test course for 1, 64 and 256 characters.</summary>
internal static class CharacterProfile
{
    private const float StepSeconds = 1f / 60;
    private const int WarmupSteps = 120;

    public static void Run(int measuredSteps, int? population = null)
    {
        if (measuredSteps <= 0)
            throw new ArgumentOutOfRangeException(nameof(measuredSteps), "The measured step count must be positive.");
        Console.WriteLine($"Character profile: {measuredSteps} measured steps after {WarmupSteps} warmup steps at 60 Hz, " +
                          $"one thread, course with a floor, step, ledge, ramp, two walls and two 5 kg crates.");
        if (population is { } selected)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(selected);
            Measure(selected, measuredSteps);
            return;
        }

        foreach (var count in (ReadOnlySpan<int>)[1, 64, 256])
            Measure(count, measuredSteps);
    }

    private static void Measure(int count, int measuredSteps)
    {
        using var world = CharacterControllerCases.CreateCourse();
        var tracker = world.EnableAllocationTracking();
        var characters = new CharacterController[count];
        var columns = (int)MathF.Ceiling(MathF.Sqrt(count));
        for (var i = 0; i < count; i++)
        {
            // Spawn above the course on a grid so every character falls, lands and then walks.
            var spawn = new Vector3(-8 + 16f * (i % columns) / columns, 4, -8 + 16f * (i / columns) / columns);
            characters[i] = new CharacterController(world, CharacterControllerCases.CourseSettings, spawn);
        }

        var controllerTicks = new long[measuredSteps];
        var worldTicks = new long[measuredSteps];
        var grounded = 0L;
        var controllerBytes = 0L;
        var worldBytes = 0L;
        var collisionBytes = 0L;
        var solveBytes = 0L;
        var peakWorldBytes = 0L;
        var peakStep = -1;
        for (var step = 0; step < WarmupSteps + measuredSteps; step++)
        {
            var startBytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < count; i++)
                if (characters[i].Step(CharacterControllerCases.CourseInput(i, step), StepSeconds).IsGrounded && step >= WarmupSteps)
                    grounded++;
            var controllersDone = Stopwatch.GetTimestamp();
            var controllersBytes = GC.GetAllocatedBytesForCurrentThread();
            world.Step(StepSeconds);
            var worldDone = Stopwatch.GetTimestamp();
            if (step < WarmupSteps)
                continue;
            controllerBytes += controllersBytes - startBytes;
            var stepBytes = GC.GetAllocatedBytesForCurrentThread() - controllersBytes;
            worldBytes += stepBytes;
            collisionBytes += tracker.CollisionBytes;
            solveBytes += tracker.SolveBytes;
            if (stepBytes > peakWorldBytes)
            {
                peakWorldBytes = stepBytes;
                peakStep = step;
            }
            controllerTicks[step - WarmupSteps] = controllersDone - start;
            worldTicks[step - WarmupSteps] = worldDone - controllersDone;
        }

        var mean = Milliseconds(Mean(controllerTicks));
        var p95 = Milliseconds(Percentile(controllerTicks, 0.95));
        var perCharacter = mean * 1000 / count;
        var worldMean = Milliseconds(Mean(worldTicks));
        var groundedPercent = 100.0 * grounded / ((long)count * measuredSteps);
        Console.WriteLine(FormattableString.Invariant(
            $"Character profile: {count} controllers: controller step mean {mean:F4} ms, p95 {p95:F4} ms, {perCharacter:F2} us per controller; world step mean {worldMean:F4} ms; grounded {groundedPercent:F1}% of steps; allocated {controllerBytes} bytes in controllers, {worldBytes} bytes in world steps"));
        Console.WriteLine(FormattableString.Invariant(
            $"Character world: count={count} collision_bytes={collisionBytes} solve_bytes={solveBytes} other_bytes={worldBytes - collisionBytes - solveBytes} peak_bytes={peakWorldBytes} peak_step_index={peakStep}."));
    }

    private static double Mean(long[] ticks)
    {
        var total = 0.0;
        foreach (var tick in ticks)
            total += tick;
        return total / ticks.Length;
    }

    private static double Percentile(long[] ticks, double percentile)
    {
        var sorted = (long[])ticks.Clone();
        Array.Sort(sorted);
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(percentile * sorted.Length) - 1)];
    }

    private static double Milliseconds(double ticks) => ticks * 1000 / Stopwatch.Frequency;
}
