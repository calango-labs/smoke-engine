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

## Show a menu

Build the menu as a `UIScreen` and draw it from an `IHudWidget`. `AddHudWidget` makes the game draw it every frame.

```csharp
using System.Numerics;
using Smoke;
using Smoke.Hosting;
using Smoke.Platform;
using Smoke.UI;

await Game.RunAsync<MenuGame>();

sealed class MenuGame : Game
{
    private readonly MainMenu _menu = new();
    private Entity _player;

    protected override void Configure(GameHostBuilder host)
    {
        _menu.Quit = () => Window.Close();
        host.AddHudWidget(_menu);
    }

    protected override void Load()
    {
        _player = Scene.Add(Primitives.Cube(), color: new(0, .85f, 1));
        Camera.Follow(_player);
    }

    protected override void Update(float deltaTime)
    {
        if (!_menu.IsOpen)
            _player.Position += Movement * (8 * deltaTime);
    }

    protected override bool HandleInput(in InputEvent input)
    {
        if (!_menu.IsOpen)
            return false;

        // Pointer positions are framebuffer pixels. The menu uses a virtual height of 1080.
        var scale = UIVirtualSpace.GetVirtualScale((uint)Window.FramebufferHeight);
        var point = new Vector2(input.X, input.Y) / scale;
        switch (input.Kind)
        {
            case InputEventKind.MousePosition:
                _menu.PointerMove(point);
                return true;
            case InputEventKind.MouseButton when input.Code == (int)MouseButton.Left:
                if (input.IsDown) _menu.PointerDown(point);
                else _menu.PointerUp(point);
                return true;
            case InputEventKind.Key when input.IsDown && input.Key == KeyCode.Up:
                _menu.MoveFocus(-1);
                return true;
            case InputEventKind.Key when input.IsDown && input.Key == KeyCode.Down:
                _menu.MoveFocus(1);
                return true;
            case InputEventKind.Key when input.IsDown && !input.IsRepeat && input.Key == KeyCode.Enter:
                _menu.Activate();
                return true;
            default:
                return false;
        }
    }
}

sealed class MainMenu : UIScreen, IHudWidget
{
    public bool IsOpen { get; private set; } = true;
    public Action? Quit { get; set; }

    protected override UIElement Build() =>
        Panel(Column(
            Heading("My game"),
            Button("Play").OnActivate(() => IsOpen = false),
            Button("Quit").OnActivate(() => Quit?.Invoke())).Spacing(12))
        .Width(400).Padding(24).Anchor(UIAnchor.Center);

    public void Draw(ref UICanvas canvas, GameContext context, float width, float height)
    {
        if (!IsOpen)
            return;
        Layout(new UIRect(0, 0, width, height), canvas.Fonts);
        Draw(canvas);
    }
}
```

Widgets own the UI draw list of the renderer. Draw the rest of the UI through widgets too, and do not call `SetUIDrawList` in `Draw`. To use your own fonts, register an `MsdfFontAtlasSet` with `host.UseService` in `Configure`.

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
