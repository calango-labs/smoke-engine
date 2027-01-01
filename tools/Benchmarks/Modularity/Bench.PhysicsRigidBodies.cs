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

var bodies = new PhysicsBodyId[64];
for (var i = 0; i < bodies.Length; i++)
{
    var x = (i % 8 - 3.5f) * 1.4f;
    var z = (i / 8 - 3.5f) * 1.4f;
    var y = 1.0f + (i % 3) * 1.2f;
    bodies[i] = world.AddDynamicBox(new Vector3(1f, 1f, 1f), new Vector3(x, y, z), Quaternion.Identity, 10f);
}

for (var step = 0; step < 120; step++)
    world.Step(1f / 60f);

var last = world.GetBodyState(bodies[0]);
Console.WriteLine($"physics-rigid-ok y={last.Position.Y:F3}");
