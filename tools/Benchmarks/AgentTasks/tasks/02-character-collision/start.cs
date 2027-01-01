#!/usr/bin/env dotnet
#:package Calango.Smoke@$(SmokeVersion)

using System.Numerics;
using Smoke;
using Smoke.Hosting;

await Game.RunAsync<ClimberGame>();

public sealed class ClimberGame : Game
{
    public GameScene World => Scene;
    public Vector3 PlayerPosition => Vector3.Zero;
    public bool Grounded => false;

    protected override void Load()
    {
        AddBox(new(20, 1, 20), new(0, -0.5f, 0), new(.3f, .35f, .3f));
        AddBox(new(6, 3, 0.5f), new(0, 1.5f, -4), new(.6f, .3f, .2f));
        AddBox(new(2, 0.25f, 4), new(4, 0.125f, 0), new(.5f, .5f, .6f));
        AddBox(new(3, 1, 3), new(-4.5f, 0.5f, 0), new(.2f, .4f, .7f));
    }

    private void AddBox(Vector3 size, Vector3 center, Vector3 color) =>
        Scene.Add(Primitives.Box(size), center, color);

    protected override void Update(float deltaTime)
    {
    }
}
