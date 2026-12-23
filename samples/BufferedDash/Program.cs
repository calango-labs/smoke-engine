using System.Numerics;
using Smoke.Core;
using Smoke.GameFramework.Input;
using Smoke.Mathematics;

var clock = new FixedStepClock(stepSeconds: 1.0 / 60);
var dash = new BufferedPress();
var position = Vector2.Zero;
var forward = Camera3D.ProjectGroundMovement(Vector2.UnitY, cameraYaw: 0);

// Input arrives between simulation ticks.
dash.Capture(pressed: true);

// A slow frame needs two ticks. Only the first consumes the dash.
int ticks = clock.TakeSteps(1.0 / 30);
for (int i = 0; i < ticks; i++)
{
    if (dash.Consume())
        position += forward * 3;
}

Console.WriteLine($"{ticks} ticks, {position.Length()} meters");
