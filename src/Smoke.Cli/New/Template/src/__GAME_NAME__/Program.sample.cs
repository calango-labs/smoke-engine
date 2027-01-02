using System.Numerics;
using Smoke;
using Smoke.Hosting;

await Game.RunAsync<MainGame>();

/// <summary>A cube that moves over the ground with WASD, and down and up with Q and E.</summary>
internal sealed class MainGame : Game
{
    private const float Speed = 8f;
    private Entity _player;

    internal Vector3 PlayerPosition => _player.Position;

    protected override void Load()
    {
        Scene.Add(Primitives.Box(new(40f, 1f, 40f)), new(0f, -1f, 0f), new(.3f, .35f, .4f));
        _player = Scene.Add(Primitives.Cube(), color: new(0f, .85f, 1f));
        Camera.Follow(_player);
    }

    protected override void Update(float deltaTime) => _player.Position += Movement * (Speed * deltaTime);
}
