# Smoke Engine

Smoke is a modular 3D engine designed for building games with AI coding agents. You and your agent define scenes, controls and gameplay directly in C#, without a game editor. You can run and test game logic without opening a window.

## Create a game

In a .NET 11 console project, reference [Smoke.GameFramework.Runtime](src/Smoke.GameFramework.Runtime) and replace `Program.cs` with the code below. Use **WASD** to move the cube and collect the gold sphere.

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

Use the [game testing guide](docs/verification.md#game-tests) to drive a game without a window, inspect its scene, check spatial constraints and compare Vulkan captures. The [third-person sample](samples/ThirdPerson) demonstrates camera collision, crouching and landing effects.

## Optional features and verification

A default `GameHost` runs without gameplay subsystems. Create state only for the mechanics your game uses. The [modularity check](tools/Smoke.Modularity.Bench/verify-optional.ps1) exercises an empty host in Native AOT. See [Build and verification](docs/verification.md) for the checks, performance budget and limitations.

[Volumetric clouds](docs/clouds.md) can generate their weather and density textures from a seed during loading.

## License

Smoke Engine is available under the [MIT License](LICENSE).
