<p align="center">
  <img src="docs/smoke-logo.png" width="160" alt="Smoke, the gray cat the engine is named after">
</p>

<h1 align="center">Smoke Engine</h1>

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
