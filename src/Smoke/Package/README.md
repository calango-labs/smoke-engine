# Smoke Engine

Smoke is a modular 3D engine for building games in C# without an editor. It requires .NET 11 and Vulkan 1.3.

```csharp
using Smoke;
using Smoke.Hosting;

await Game.RunAsync<Flight>();

sealed class Flight : Game
{
    private Entity _player;

    protected override void Load()
    {
        _player = Scene.Add(Primitives.Cube(), color: new(0, .85f, 1));
        Camera.Follow(_player);
    }

    protected override void Update(float deltaTime) =>
        _player.Position += Movement * (8 * deltaTime);
}
```

To pass launch options to the constructor, give a function that creates the game: `await Game.RunAsync(() => new Flight(args));`. Load resources in `Load`, which runs on a worker thread.

## Publish only what the game uses

Set `PublishAot` to `true` and run `dotnet publish -c Release -r win-x64`. Native AOT removes engine code the game cannot reach.

The renderer can reach some optional effects even when a game never enables them. Remove those effects and their shaders in the game project.

```xml
<PropertyGroup>
  <PublishAot>true</PublishAot>
  <SmokeVolumetricFog>false</SmokeVolumetricFog>
  <SmokeVolumetricClouds>false</SmokeVolumetricClouds>
  <SmokeLakeWater>false</SmokeLakeWater>
  <SmokeGrass>false</SmokeGrass>
  <SmokeGpuParticles>false</SmokeGpuParticles>
</PropertyGroup>
```

These properties affect only trimmed and Native AOT builds.
