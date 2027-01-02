# Smoke Testing

Run a game built with [Smoke](https://www.nuget.org/packages/Calango.Smoke) in tests, without a window or a GPU. Reference this package from the test project only. It requires `Calango.Smoke` of the same version.

```csharp
using Smoke.Testing;

await using var session = await GameTestSession<Flight>.CreateAsync(() => new Flight());
session.SetMovement(-Vector3.UnitZ);
session.AdvanceBy(1);
session.Expect("player Z", game => game.PlayerPosition.Z, z => Assert.InRange(z, -8.001f, -7.999f));
```

The session loads the game, simulates input and advances fixed steps. It never calls `Draw`. Recordings can be replayed to find the first step that differs.

`ScriptedPlayer` walks and drives to a destination with player input only. The game says where the player is and turns an intention into its own keys, mouse or gamepad. The player plans on the navigation mesh, goes around what the collision world contains, and fails with the position, the obstacle and the reason when it cannot arrive.

```csharp
var player = new ScriptedPlayer<Town>(session)
{
    Walk = new()
    {
        Pose = game => new(game.Player.Position, game.Player.Forward),
        Apply = (s, intent) => s.SetMovement(intent.Direction),
        Navigation = game => game.NavMesh,
        Physics = game => game.Physics
    }
};
player.WalkTo(new(12, 0, -40));
```

`KeyboardControls` has the `Apply` for games that use WASD, with or without the mouse. For a vehicle, set `Drive` and call `DriveTo`. `DriveControls<Town>.FromVehicle(session, game => game.Truck)` reads the size and the tightest turn from a `VehicleController`. `SimulationSeeds.RunAsync` runs one script with several seeds and saves the recording of each seed that fails.

`GameCapture` saves rendered frames of the same session as PNG files. It opens a hidden window and needs a GPU with Vulkan. Projects that do not use it never load the graphics backend.

```csharp
var result = await GameCapture.CaptureAsync(session, game => game.World,
    [new("harbour", "player", session.Game.Camera, "captures/harbour.png")], width: 1280, height: 720);
```

The package also contains `Smoke.Inspection`. Pass a game's `Scene` to `SceneInspector.Capture` to check or save its entities, physics and navigation as data.
