#!/usr/bin/env dotnet
#:package Calango.Smoke@$(SmokeVersion)

using System.Numerics;
using Smoke;
using Smoke.Hosting;
using Smoke.UI;

await Game.RunAsync<PatrolGame>();

public sealed class PatrolGame : Game
{
    private const float PlayerSpeed = 6;
    private const float GuardSpeed = 3;
    private const float PatrolHalfWidth = 4;
    private static readonly Vector3 GuardStart = new(-PatrolHalfWidth, 0, -3);
    private Entity _player;
    private Entity _guard;
    private float _guardDirection = 1;

    public GameScene World => Scene;
    public Vector3 PlayerPosition => _player.Position;
    public Vector3 GuardPosition => _guard.Position;
    public float PlayTime { get; private set; }

    // Pause menu, not implemented yet.
    public bool Paused => false;
    public UIButton ResumeButton => default;
    public UIButton RestartButton => default;
    public UIButton QuitButton => default;

    protected override void Load()
    {
        _player = Scene.Add(Primitives.Cube(), color: new(0, .85f, 1));
        _guard = Scene.Add(Primitives.Sphere(0.5f), GuardStart, new(1, .3f, .2f));
        Camera.Follow(_player);
    }

    protected override void Update(float deltaTime)
    {
        PlayTime += deltaTime;
        _player.Position += Movement * (PlayerSpeed * deltaTime);

        var x = _guard.Position.X + _guardDirection * GuardSpeed * deltaTime;
        if (MathF.Abs(x) >= PatrolHalfWidth)
        {
            x = Math.Clamp(x, -PatrolHalfWidth, PatrolHalfWidth);
            _guardDirection = -_guardDirection;
        }
        _guard.Position = GuardStart with { X = x };
    }

    protected override void Restart()
    {
        _player.Position = Vector3.Zero;
        _guard.Position = GuardStart;
        _guardDirection = 1;
        PlayTime = 0;
    }
}
