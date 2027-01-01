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

var settings = new CharacterControllerSettings
{
    Radius = 0.4f,
    Height = 1.8f,
    MaxStepHeight = 0.35f,
    MaxSlopeDegrees = 45f,
    GroundSnapDistance = 0.3f,
    JumpSpeed = 5f
};

var character = new CharacterController(world, settings, Vector3.Zero);
for (var step = 0; step < 120; step++)
{
    character.Step(new CharacterInput(new Vector2(3f, 0f)), 1f / 60f);
    world.Step(1f / 60f);
}
Console.WriteLine($"physics-characters-ok x={character.State.Position.X:F3}");
