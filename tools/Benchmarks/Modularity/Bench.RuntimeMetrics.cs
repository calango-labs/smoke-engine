#!/usr/bin/env dotnet
#:property PublishAot=false
#:property IsAotCompatible=true
#:project ../../../src/Smoke.Core/Smoke.Core.csproj
#:project ../../../src/Smoke.Mathematics/Smoke.Mathematics.csproj
#:project ../../../src/Smoke.Physics/Smoke.Physics.csproj

using System.Diagnostics;
using System.Numerics;
using Smoke.Physics;

const float Dt = 1f / 60f;
const int WarmupSteps = 30;
const int MeasuredSteps = 300;
const int ConstructIterations = 5;

var proc = Process.GetCurrentProcess();
Console.WriteLine($"ENV os={Environment.OSVersion} arch={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} cpus={Environment.ProcessorCount} runtime={System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");

MeasureEmptyWorldConstruction(workerCount: 1);
MeasureEmptyWorldConstruction(workerCount: 4);
MeasureRigidBodiesOnly(workerCount: 1);
MeasureRigidBodiesOnly(workerCount: 4);
MeasureVehicle(trackContacts: false, workerCount: 1);
MeasureVehicle(trackContacts: true, workerCount: 1);
MeasureFullScenario(workerCount: 1);
MeasureFullScenario(workerCount: 4);

static void MeasureEmptyWorldConstruction(int workerCount)
{
    using (var warmup = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: workerCount))
    {
        warmup.Step(Dt);
    }

    var times = new double[ConstructIterations];
    long allocSum = 0;
    long retainedSum = 0;
    var threadsBefore = Process.GetCurrentProcess().Threads.Count;
    var threadsDuring = threadsBefore;

    for (var i = 0; i < ConstructIterations; i++)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var memBefore = GC.GetTotalMemory(true);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var t0 = Stopwatch.GetTimestamp();
        using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: workerCount);
        var t1 = Stopwatch.GetTimestamp();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        var memAfter = GC.GetTotalMemory(false);
        threadsDuring = Math.Max(threadsDuring, Process.GetCurrentProcess().Threads.Count);
        times[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
        allocSum += allocAfter - allocBefore;
        retainedSum += Math.Max(0, memAfter - memBefore);
    }

    Array.Sort(times);
    Console.WriteLine($"CONSTRUCT_EMPTY workers={workerCount} medianMs={Percentile(times, 0.50):F4} avgAllocBytes={allocSum / ConstructIterations} avgManagedDeltaBytes={retainedSum / ConstructIterations} threadsBefore={threadsBefore} threadsDuring={threadsDuring}");
}

static void MeasureRigidBodiesOnly(int workerCount)
{
    using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: workerCount);
    world.AddStaticBox(new Vector3(200f, 1f, 200f), new Vector3(0f, -0.5f, 0f));

    for (var i = 0; i < 100; i++)
    {
        var x = (i % 10 - 4.5f) * 1.15f;
        var z = (i / 10 - 4.5f) * 1.15f;
        var y = 0.6f + (i % 4) * 1.05f;
        world.AddDynamicBox(new Vector3(1f, 1f, 1f), new Vector3(x, y, z), Quaternion.Identity, 10f);
    }

    RunStepBenchmark($"RIGID_100_w{workerCount}", world, static (w, _) => w.Step(Dt));
}

static void MeasureVehicle(bool trackContacts, int workerCount)
{
    using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: workerCount);
    world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f));
    for (var i = 0; i < 20; i++)
        world.AddDynamicBox(new Vector3(0.8f, 0.8f, 0.8f), new Vector3((i % 5 - 2) * 2f, 0.4f, -10f - i * 1.5f), Quaternion.Identity, 15f);

    using var vehicle = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
    if (trackContacts)
        vehicle.EnableContactTracking();
    var contactBuf = new VehicleContact[16];
    RunStepBenchmark($"VEHICLE_{(trackContacts ? "TRACKED" : "UNTRACKED")}_w{workerCount}", world, (w, _) =>
    {
        vehicle.ApplyForces(new VehicleInput(0.6f, 0.05f, 0f), Dt);
        w.Step(Dt);
        vehicle.RefreshState();
        if (trackContacts)
            vehicle.DrainContacts(contactBuf);
    });
}

static void MeasureFullScenario(int workerCount)
{
    using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: workerCount);
    world.AddStaticBox(new Vector3(400f, 1f, 400f), new Vector3(0f, -0.5f, 0f));
    var settings = new CharacterControllerSettings
    {
        Radius = 0.4f,
        Height = 1.8f,
        MaxStepHeight = 0.35f,
        MaxSlopeDegrees = 45f,
        GroundSnapDistance = 0.3f,
        JumpSpeed = 5f
    };
    var character = new CharacterController(world, settings, new Vector3(2f, 0f, -5f));
    using var rig = new RagdollRig(world, new Vector3(-2f, 0.25f, -5f), Quaternion.Identity, collisionGroupId: 1);
    using var vehicle = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
    vehicle.EnableContactTracking();
    var contactBuf = new VehicleContact[16];

    for (var i = 0; i < 64; i++)
    {
        var x = (i % 8 - 3.5f) * 1.8f;
        var z = (i / 8) * 1.8f + 6f;
        world.AddDynamicBox(new Vector3(0.8f, 0.8f, 0.8f), new Vector3(x, 0.5f, z), Quaternion.Identity, 10f);
    }

    RunStepBenchmark($"FULL_w{workerCount}", world, (w, step) =>
    {
        var dir = MathF.Sin(step * 0.05f) > 0 ? 1f : -1f;
        character.Step(new CharacterInput(new Vector2(dir, 0f)), Dt);
        vehicle.ApplyForces(new VehicleInput(0.5f, 0.1f * dir, 0f), Dt);
        w.Step(Dt);
        rig.StepReflexes(Dt);
        vehicle.RefreshState();
        vehicle.DrainContacts(contactBuf);
    });
}

static void RunStepBenchmark(string label, PhysicsWorld world, Action<PhysicsWorld, int> stepAction)
{
    for (var i = 0; i < WarmupSteps; i++)
        stepAction(world, i);

    var gc0Before = GC.CollectionCount(0);
    var gc1Before = GC.CollectionCount(1);
    var gc2Before = GC.CollectionCount(2);
    var times = new double[MeasuredSteps];
    var allocBefore = GC.GetAllocatedBytesForCurrentThread();
    var totalStart = Stopwatch.GetTimestamp();

    for (var i = 0; i < MeasuredSteps; i++)
    {
        var t0 = Stopwatch.GetTimestamp();
        stepAction(world, i + WarmupSteps);
        var t1 = Stopwatch.GetTimestamp();
        times[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
    }

    var totalMs = Stopwatch.GetElapsedTime(totalStart).TotalMilliseconds;
    var allocAfter = GC.GetAllocatedBytesForCurrentThread();
    var gc0 = GC.CollectionCount(0) - gc0Before;
    var gc1 = GC.CollectionCount(1) - gc1Before;
    var gc2 = GC.CollectionCount(2) - gc2Before;
    var workingSet = Process.GetCurrentProcess().WorkingSet64;

    Array.Sort(times);
    var mean = totalMs / MeasuredSteps;
    Console.WriteLine($"STEP {label} steps={MeasuredSteps} meanMs={mean:F4} medianMs={Percentile(times, 0.50):F4} p95Ms={Percentile(times, 0.95):F4} p99Ms={Percentile(times, 0.99):F4} allocBytes={allocAfter - allocBefore} gc={gc0}/{gc1}/{gc2} wsBytes={workingSet}");
}

static double Percentile(double[] sorted, double p)
{
    var index = (int)Math.Clamp(Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
    return sorted[index];
}
