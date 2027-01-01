<p align="center">
  <img src="docs/smoke-logo.png" width="160" alt="Smoke, the gray cat the engine is named after">
</p>

# Smoke Engine

Smoke is a modular 3D engine designed for building games with AI coding agents. You and your agent define scenes, controls and gameplay directly in C#, without a game editor. You can run and test game logic without opening a window.

## Create a game

In a .NET 11 console project, reference [Smoke](src/Smoke) and replace `Program.cs` with the code below. Use **WASD** to move the cube and collect the gold sphere.

```csharp
using Smoke;
using Smoke.Hosting;

await Game.RunAsync<Flight>();

sealed class Flight : Game
{
    private Entity _player;
    private Entity _goal;

    protected override void Load()
    {
        _player = Scene.Add(Primitives.Cube(), color: new(0, .85f, 1));
        _goal = Scene.Add(Primitives.Sphere(0.5f), new(0, 0, -10), new(1, .65f, 0));
        Camera.Follow(_player);
    }

    protected override void Update(float deltaTime)
    {
        _player.Position += Movement * (8 * deltaTime);
        if ((_goal.Position - _player.Position).Length() < 1)
            _goal.Visible = false;
    }
}
```

`Update` runs in fixed steps of 1/60 s. Smoke draws the scene and the camera between the last two steps, so motion stays smooth at higher refresh rates. Call `ResetMotion` on an entity that teleports and `CutView` when the camera jumps.

### Add input actions and engine features

Map keys and gamepad buttons to actions with `InputActionMap`, and register subsystems, modules and services in `Configure`. The host loads, updates, draws and releases them with the game.

```csharp
using Smoke.Hosting;
using Smoke.Platform;

enum Act { Jump }

sealed class Hopper : Game
{
    private readonly InputActionMap<Act> _input = new();
    private Entity _player;

    protected override void Configure(GameHostBuilder host) => host.AddSubsystem(new StepCounter());

    protected override void Load()
    {
        _input.BindDefaults(Act.Jump, InputBinding.FromKey(KeyCode.Space), InputBinding.FromGamepadButton(GamepadButton.A));
        _player = Scene.Add(Primitives.Cube());
        Window.CursorMode = CursorMode.Locked;
    }

    protected override bool HandleInput(in InputEvent input)
    {
        _input.Process(in input);
        return false;
    }

    protected override void Update(float deltaTime)
    {
        if (_input.WasPressed(Act.Jump))
            _player.Position += new System.Numerics.Vector3(0, 1, 0);
        _input.EndStep(); // Each press reaches one step.
    }
}

sealed class StepCounter : GameSubsystem
{
    public int Steps { get; private set; }
    protected override void OnFixedUpdate(in FixedStepContext step) => Steps++;
}
```

## Build and test

```sh
dotnet build smoke.slnx -c Release
dotnet test smoke.slnx -c Release --no-build
```

Use the [game testing guide](docs/verification.md#game-tests) to drive a game without a window, inspect its scene, check spatial constraints and compare Vulkan captures.

## Official samples

[smoke-samples](https://github.com/calango-labs/smoke-samples) contains Beacon Run (flight, a follow camera and HUD) and Third Person (camera collision, crouching and landing effects). Each runs independently. The engine builds and tests without either example.

## License

Smoke Engine is available under the [MIT License](LICENSE).
