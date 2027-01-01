#!/usr/bin/env dotnet
#:property PublishAot=true
#:property IsAotCompatible=true
#:project ../../../src/Smoke.Core/Smoke.Core.csproj
#:project ../../../src/Smoke.Mathematics/Smoke.Mathematics.csproj
#:project ../../../src/Smoke.Physics/Smoke.Physics.csproj

using System.Numerics;
using Smoke.Physics;

using var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
world.AddStaticBox(new Vector3(200f, 1f, 200f), new Vector3(0f, -0.5f, 0f));

using var vehicle = new VehicleController(world, new Vector3(0f, 1.2f, 0f), Quaternion.Identity);
for (var step = 0; step < 120; step++)
{
    vehicle.ApplyForces(new VehicleInput(0.5f, 0.1f, 0f), 1f / 60f);
    world.Step(1f / 60f);
    vehicle.RefreshState();
}
Console.WriteLine($"physics-vehicles-nocontacts-ok z={vehicle.State.Position.Z:F3}");
