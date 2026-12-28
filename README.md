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

## Declarative menus

Use `Smoke.UI.UIScreen` for a retained menu. Each screen builds its tree and registers callbacks on the first call to `Layout`. Keep the same instance across frames.

```csharp
using Smoke.UI;

sealed class PauseMenu(Action resume, Action quit) : UIScreen
{
    protected override UIElement Build() =>
        Panel(
            Column(
                Heading("Paused"),
                Row(
                    Button("Resume").DefaultFocus().OnActivate(resume),
                    Button("Quit").OnActivate(quit)
                ).Spacing(8)
            ).Spacing(12)
        ).Width(420).Padding(24).Anchor(UIAnchor.Center);
}
```

During frame updates, call `menu.Layout(viewport)` with a `UIRect` in canvas coordinates. Forward keyboard or gamepad navigation to `MoveFocus(-1)` or `MoveFocus(1)` and confirmation presses to `Activate()`. Focus wraps in declaration order. Pass pointer positions in the same coordinates to `PointerDown` and `PointerUp`. Call `CancelPointer()` on focus loss. Callbacks run synchronously during input handling.

In the draw phase, call `menu.Draw(canvas)` to append to the existing `UICanvas` draw list. Rows divide available width equally. Columns use fixed heights for headings, labels and buttons. Allow enough vertical space for all rows. For a drawing-only HUD, use `UICanvas` directly.

[Beacon Run](samples/BeaconRun/PauseMenu.cs) uses this API for its pause menu. Press **Esc** or **Start** to toggle it. Use the arrow keys or D-pad to navigate, **Enter** or **A** to confirm, and **B** to resume. You can also click a button. Override `Game.HandleInput` to consume events before the built-in R and Esc shortcuts. Pause gameplay updates separately because movement is polled from held keys.

## Build and test

```sh
dotnet build smoke.slnx -c Release
dotnet test smoke.slnx -c Release --no-build
```

## Optional features and verification

A default `GameHost` runs without gameplay subsystems. Create state only for the mechanics your game uses. The [modularity check](tools/Smoke.Modularity.Bench/verify-optional.ps1) exercises an empty host in Native AOT. See [Build and verification](docs/verification.md) for the checks, performance budget and limitations.

[Volumetric clouds](docs/clouds.md) can generate their weather and density textures from a seed during loading.

## License

Smoke Engine is available under the [MIT License](LICENSE).
