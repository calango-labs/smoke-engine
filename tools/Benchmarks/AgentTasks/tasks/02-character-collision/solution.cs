#!/usr/bin/env dotnet
#:package Calango.Smoke@$(SmokeVersion)

using System.Numerics;
using Smoke;
using Smoke.Hosting;
using Smoke.Physics;
using Smoke.Platform;

await Game.RunAsync<ClimberGame>();

public sealed class ClimberGame : Game
{
    private readonly PhysicsWorld _physics = new(new(0, -9.81f, 0), workerThreadCount: 1);
    private CharacterController _character = null!;
    private Entity _player;
    private bool _jump;

    public GameScene World => Scene;
    public Vector3 PlayerPosition => _character.State.Position;
    public bool Grounded => _character.State.IsGrounded;

    protected override void Load()
    {
        AddBox(new(20, 1, 20), new(0, -0.5f, 0), new(.3f, .35f, .3f));
        AddBox(new(6, 3, 0.5f), new(0, 1.5f, -4), new(.6f, .3f, .2f));
        AddBox(new(2, 0.25f, 4), new(4, 0.125f, 0), new(.5f, .5f, .6f));
        AddBox(new(3, 1, 3), new(-4.5f, 0.5f, 0), new(.2f, .4f, .7f));
        _character = new(_physics, new CharacterControllerSettings { Radius = 0.35f, Height = 1.8f }, Vector3.Zero);
        _player = Scene.Add(Primitives.Box(new(0.7f, 1.8f, 0.7f)), new(0, 0.9f, 0), new(0, .85f, 1));
        Camera.Follow(_player);
    }

    private void AddBox(Vector3 size, Vector3 center, Vector3 color)
    {
        _physics.AddStaticBox(size, center);
        Scene.Add(Primitives.Box(size), center, color);
    }

    protected override bool HandleInput(in InputEvent input)
    {
        if (input.Kind != InputEventKind.Key || input.Key != KeyCode.Space)
            return false;
        _jump |= input.IsDown && !input.IsRepeat;
        return true;
    }

    protected override void Update(float deltaTime)
    {
        _character.Step(new CharacterInput(new Vector2(Movement.X, Movement.Z) * 5, _jump), deltaTime);
        _jump = false;
        _physics.Step(deltaTime);
        if (PlayerPosition.Y < -10)
            _character.Teleport(Vector3.Zero);
        _player.Position = PlayerPosition + new Vector3(0, 0.9f, 0);
    }

    protected override void Restart()
    {
        _jump = false;
        _character.Teleport(Vector3.Zero);
        _player.Position = new(0, 0.9f, 0);
        _player.ResetMotion();
    }

    protected override void Unload()
    {
        _character?.Dispose();
        _physics.Dispose();
    }
}
