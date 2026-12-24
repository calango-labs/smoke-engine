# Smoke Engine

Smoke is a modular 3D game engine for C# and .NET 11. It combines a Vulkan renderer, physics, navigation, skeletal animation and spatial audio with a game framework for simulation, input and UI. You can run gameplay headlessly or publish a native executable with Native AOT.

## Play Beacon Run

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0). On Windows with a Vulkan 1.3 or newer driver, run this command from the repository root.

```sh
dotnet run --project samples/BeaconRun -c Release
```

Fly the blue ship through three gold beacons. Each pickup lights one bar in the upper left. The second beacon is higher and to the right. The third is lower and to the left.

| Keys | Action |
| --- | --- |
| W / S | Fly forward / backward |
| A / D | Move left / right |
| Q / E | Descend / climb |
| R / Esc | Restart / quit |

[Open the sample](samples/BeaconRun/Program.cs) to change the course or flight speed.

## Create a game

Reference [Smoke.GameFramework.Runtime](src/Smoke.GameFramework.Runtime) from a .NET 11 console project. Put this in `Program.cs` to open a window with default settings and fly a cyan cube toward a gold one.

```csharp
using Smoke;
using Smoke.Hosting;

await Game.RunAsync<Flight>();

sealed class Flight : Game
{
    private Entity _ship;
    private Entity _beacon;
    private bool _reached;

    protected override void Load()
    {
        _ship = Scene.Add(Primitives.Cube(), color: new(0, .85f, 1));
        _beacon = Scene.Add(Primitives.Sphere(0.5f), new(0, 0, -10), new(1, .65f, 0));
        Camera.Follow(_ship);
    }

    protected override void Update(float deltaTime)
    {
        _ship.Position += Movement * (8 * deltaTime);
        if (!_reached && (_beacon.Position - _ship.Position).LengthSquared() <= 1.5f)
        {
            _reached = true;
            _beacon.Visible = false;
            Window.Title = "Flight — Beacon reached";
        }
    }
}
```

### Configure the window

Pass an `Action<GameOptions>` delegate to `Game.RunAsync<T>` to configure the window before native resources are initialized.

```csharp
await Game.RunAsync<Flight>(options =>
{
    options.Window.Title = "Flight";
    options.Window.Width = 1280;
    options.Window.Height = 720;
    options.Window.Resizable = true;
    options.Window.VSync = true;
});
```

Inside `Game`, use `Window` to read cached dimensions or update the window title, request a resize, or close the window:

```csharp
Window.Title = "Flight — 1/3";
var width = Window.Width;
var height = Window.Height;
Window.Resize(1920, 1080);
Window.Close();
```

Mutating `Window` operations enforce affinity to the thread that created the platform window, and setting the same title skips redundant native calls.

### Asynchronous loading and cleanup

Override `LoadAsync` and `UnloadAsync` when initialization or shutdown performs asynchronous I/O. `Game.RunAsync` runs loading on a worker thread and cancels the provided `CancellationToken` when the window closes. Keep renderer calls in `ConfigureRenderer` and `Draw`.

For simulations, use `await using var window = await GameWindow.CreateAsync(game)` to run the asynchronous hooks. The synchronous constructor and `Dispose()` call only `Load` and `Unload`, respectively.

```csharp
using Smoke;
using Smoke.Hosting;
using System.Numerics;

await Game.RunAsync<LevelGame>(options =>
{
    options.Window.Title = "Level";
    options.Window.Width = 1280;
    options.Window.Height = 720;
});

sealed class LevelGame : Game
{
    private Entity _player;

    protected override async ValueTask LoadAsync(CancellationToken cancellationToken)
    {
        var lines = await File.ReadAllLinesAsync("beacons.txt", cancellationToken);
        _player = Scene.Add(Primitives.Cube(), color: new(0, .85f, 1));
        for (int i = 0; i < lines.Length; i++)
        {
            Scene.Add(Primitives.Box(new(1, 2, 1)), new(i * 4, 0, -10), new(1, .65f, 0));
        }
        Camera.Follow(_player);
        Window.Title = $"Level — {lines.Length} beacons";
    }

    protected override void Update(float deltaTime)
    {
        _player.Position += Movement * (8 * deltaTime);
    }

    protected override ValueTask UnloadAsync(CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }
}
```

Override either `Load` or `LoadAsync` (and either `Unload` or `UnloadAsync`). `Update`, input handling, physics and rendering stay synchronous with zero managed allocations in steady-state frames. Override `Restart` to handle R. Escape closes the window.

The optional adapter uses `GameHost` and `Smoke.Runtime`. Games can still use `IRuntimeApplication` directly for custom rendering and input. The portable framework remains independent of the window and graphics backend.

### Map humanoid joints

Supply a `HumanoidRigProfile` when a skeleton uses different joint names. Each skeleton resolves its own landmarks on first use. Canonical names take priority, followed by the aliases in the order given.

```csharp
using Smoke.Animation;
using Smoke.Assets.Gltf;

var profile = new HumanoidRigProfile(new Dictionary<HumanoidBone, string[]>
{
    [HumanoidBone.Hips] = ["RootPelvis"],
    [HumanoidBone.LeftHand] = ["Wrist_L", "Palm_L"]
});
var scene = GlbMeshImporter.LoadScene("actor.glb");
var skeleton = scene.CreateSkeleton(0, profile);
int leftHand = skeleton.Humanoid[HumanoidBone.LeftHand];
```

Missing landmarks return `-1`. Use `skeleton.IndexOf` for exact authored names. Pass the profile to `AnimationPack.Load`, `Read` or `FromScene` when loading motion sources. Cooked packs store the authored names, so source and target can use different profiles without rebaking.

## Developing with AI

Smoke is designed for developers and AI coding agents to work directly in C#. The workflow is editor-free. Try giving an agent this task in Beacon Run.

> Change the flight speed from 8 to 10 meters per second, add a fourth gold beacon, and run `dotnet build smoke.slnx -c Release` to verify.

## Build from source

```sh
dotnet build smoke.slnx -c Release
dotnet test smoke.slnx -c Release --no-build
```

Explore the [simulation clock](src/Smoke.Core/FixedStepClock.cs), [camera math](src/Smoke.Mathematics/Camera3D.cs) and [Game Framework](src/Smoke.GameFramework).
