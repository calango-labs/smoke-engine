#!/usr/bin/env dotnet
#:package Calango.Smoke@$(SmokeVersion)

using System.Numerics;
using Smoke;
using Smoke.Hosting;

await Game.RunAsync<CollectorGame>();

public sealed class CollectorGame : Game
{
    private static readonly Vector3[] Spawns = [new(5, 0, 0), new(5, 0, -5), new(-5, 0, 0)];
    private readonly Entity[] _spheres = new Entity[Spawns.Length];
    private Entity _player;

    public GameScene World => Scene;
    public Vector3 PlayerPosition => _player.Position;
    public int Collected { get; private set; }
    public bool Won => Collected == Spawns.Length;

    protected override void Load()
    {
        _player = Scene.Add(Primitives.Cube(), color: new(0, .85f, 1));
        for (var i = 0; i < Spawns.Length; i++)
            _spheres[i] = Scene.Add(Primitives.Sphere(0.5f), Spawns[i], new(1, .65f, 0));
        Camera.Follow(_player);
    }

    protected override void Update(float deltaTime)
    {
        if (Won)
            return;
        _player.Position += Movement * (6 * deltaTime);
        foreach (var sphere in _spheres)
        {
            if (!sphere.Visible || Vector3.Distance(sphere.Position, _player.Position) >= 1)
                continue;
            sphere.Visible = false;
            Collected++;
        }
    }

    protected override void Restart()
    {
        _player.Position = Vector3.Zero;
        Collected = 0;
        foreach (var sphere in _spheres)
            sphere.Visible = true;
    }
}
