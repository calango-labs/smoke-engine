# Smoke Engine

Smoke is a modular 3D game engine written in C# for .NET 11. This repository currently includes fixed-step simulation, 3D math, diagnostics, camera controls and input handling.

## Getting started

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0). From the repository root, run the [Buffered Dash sample](samples/BufferedDash/Program.cs).

```sh
dotnet run --project samples/BufferedDash -c Release
```

The sample prints `2 ticks, 3 meters`. It runs without a window, GPU or game assets.

## Basic usage

Reference `Smoke.GameFramework` and import the namespaces you use, such as `Smoke.Input` or `Smoke.Camera`.

A button press can arrive between simulation ticks. On a slow frame, the next update might run twice. Use [BufferedPress](src/Smoke.GameFramework/Input/BufferedPress.cs) to remember the press and consume it exactly once.

```csharp
using System.Numerics;
using Smoke.Core;
using Smoke.Input;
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
```

Try changing the frame duration to `1.0 / 20`. The clock runs three ticks and the dash still covers three meters.

## Developing with AI

Smoke is designed for developers and AI coding agents to work directly in C#. The workflow is editor-free. An agent can read a small project, change a rule, run it from the command line and check the result.

For example, ask your agent to extend the sample.

> Add a second frame with no new input. Verify that the total distance stays at three meters. Then capture a new press and verify that the distance reaches six meters.

## Build from source

```sh
dotnet build smoke.slnx -c Release
```

Explore the [simulation clock](src/Smoke.Core/FixedStepClock.cs), [camera math](src/Smoke.Mathematics/Camera3D.cs) and [Game Framework](src/Smoke.GameFramework).
