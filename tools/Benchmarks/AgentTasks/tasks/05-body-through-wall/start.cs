#!/usr/bin/env dotnet
#:package Calango.Smoke@$(SmokeVersion)

using System.Numerics;
using Smoke;
using Smoke.Hosting;
using Smoke.Physics;
using Smoke.Platform;

await Game.RunAsync<CannonGame>();

public sealed class CannonGame : Game
{
    private const float CartSpeed = 6;
    private const float ShellLifetime = 2;
    private const float ShellSize = 0.3f;
    private const float ProbeDistance = 0.5f;
    private static readonly float[] ShotSpeeds = [8, 15, 120];
    private static readonly Vector3 CannonStart = new(0, 1.5f, 0);
    private static readonly Vector3 CartStart = new(0, 0.25f, -5);

    private readonly PhysicsWorld _physics = new(Vector3.Zero, workerThreadCount: 1);
    private readonly Vector3[] _shells = new Vector3[6];
    private readonly float[] _shellSpeeds = new float[6];
    private readonly Entity[] _shellViews = new Entity[6];
    private readonly float[] _shellTimes = new float[6];
    private PhysicsBodyId _cart;
    private Entity _cartView;
    private Entity _cannonView;
    private int _shot;
    private int _nextShell;
    private int _lastShell = -1;
    private bool _fire;

    public GameScene World => Scene;
    public Vector3 CannonPosition { get; private set; } = CannonStart;
    public Vector3 CartPosition => _physics.GetBodyState(_cart).Position;
    public Vector3 ShellPosition => _lastShell < 0 ? CannonPosition : _shells[_lastShell];

    protected override void Load()
    {
        var wallSize = new Vector3(8, 3, 0.1f);
        var wallCenter = new Vector3(0, 1.5f, -9);
        _physics.AddStaticBox(wallSize, wallCenter);
        Scene.Add(Primitives.Box(wallSize), wallCenter, new(.6f, .3f, .2f));
        Scene.Add(Primitives.Box(new(30, 0.1f, 40)), new(0, -0.05f, -9), new(.3f, .35f, .3f));
        _cannonView = Scene.Add(Primitives.Cube(0.6f), CannonStart, new(.2f, .2f, .25f));

        _cart = _physics.AddDynamicBox(new(1, 0.5f, 1), CartStart, mass: 20);
        _cartView = Scene.Add(Primitives.Box(new(1, 0.5f, 1)), CartStart, new(0, .85f, 1));

        for (var i = 0; i < _shells.Length; i++)
        {
            _shellViews[i] = Scene.Add(Primitives.Cube(ShellSize), CannonStart, new(1, .65f, 0));
            _shellViews[i].Visible = false;
        }

        Camera.Follow(_cartView);
    }

    protected override bool HandleInput(in InputEvent input)
    {
        if (input.Kind != InputEventKind.Key || !input.IsDown || input.IsRepeat)
            return false;
        switch (input.Key)
        {
            case KeyCode.D1: _shot = 0; return true;
            case KeyCode.D2: _shot = 1; return true;
            case KeyCode.D3: _shot = 2; return true;
            case KeyCode.Left: MoveCannon(-2); return true;
            case KeyCode.Right: MoveCannon(2); return true;
            case KeyCode.Space: _fire = true; return true;
            default: return false;
        }
    }

    private void MoveCannon(float meters)
    {
        CannonPosition = CannonPosition with { X = Math.Clamp(CannonPosition.X + meters, -6, 6) };
        _cannonView.Position = CannonPosition;
    }

    private void Fire()
    {
        _lastShell = _nextShell;
        _nextShell = (_nextShell + 1) % _shells.Length;
        _shells[_lastShell] = CannonPosition;
        _shellSpeeds[_lastShell] = ShotSpeeds[_shot];
        _shellTimes[_lastShell] = ShellLifetime;
        _shellViews[_lastShell].Visible = true;
        _shellViews[_lastShell].Position = CannonPosition;
        _shellViews[_lastShell].ResetMotion();
    }

    private void Remove(int shell)
    {
        _shellTimes[shell] = 0;
        _shellViews[shell].Visible = false;
    }

    private void MoveShell(int shell, float deltaTime)
    {
        if (_physics.Raycast(_shells[shell], -Vector3.UnitZ, ProbeDistance, out var hit))
        {
            _shells[shell].Z -= hit.Distance - ShellSize / 2;
            _shellSpeeds[shell] = 0;
        }
        _shells[shell].Z -= _shellSpeeds[shell] * deltaTime;
    }

    private void DriveCart(float deltaTime)
    {
        var move = new Vector3(Movement.X, 0, Movement.Z) * (CartSpeed * deltaTime);
        _physics.SetBodyPose(_cart, CartPosition + move, Quaternion.Identity, resetVelocity: true);
    }

    protected override void Update(float deltaTime)
    {
        if (_fire)
            Fire();
        _fire = false;
        DriveCart(deltaTime);
        _physics.Step(deltaTime);

        _cartView.Position = CartPosition;
        for (var i = 0; i < _shells.Length; i++)
        {
            if (_shellTimes[i] <= 0)
                continue;
            MoveShell(i, deltaTime);
            _shellViews[i].Position = _shells[i];
            _shellTimes[i] -= deltaTime;
            if (_shellTimes[i] <= 0)
                Remove(i);
        }
    }

    protected override void Restart()
    {
        for (var i = 0; i < _shells.Length; i++)
            Remove(i);
        _shot = 0;
        _nextShell = 0;
        _lastShell = -1;
        _fire = false;
        CannonPosition = CannonStart;
        _cannonView.Position = CannonStart;
        _physics.SetBodyPose(_cart, CartStart, Quaternion.Identity, resetVelocity: true);
        _cartView.Position = CartStart;
        _cartView.ResetMotion();
    }

    protected override void Unload() => _physics.Dispose();
}
