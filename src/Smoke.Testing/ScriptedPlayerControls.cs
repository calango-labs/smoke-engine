using Smoke.Navigation;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Testing;

/// <summary>Where the player is, as a person looking at the screen would know it.</summary>
/// <param name="Position">Centre of the body on the ground.</param>
/// <param name="Forward">Direction the body or vehicle faces. Its length and height do not matter.</param>
/// <param name="Speed">Speed along <paramref name="Forward"/> in metres per second, negative in reverse. Only driving reads it.</param>
public readonly record struct PlayerPose(Vector3 Position, Vector3 Forward, float Speed = 0f);

/// <summary>What the scripted player wants while walking. The default value means to release every control.</summary>
/// <param name="Direction">Horizontal unit direction to move in, or zero to stand still.</param>
public readonly record struct WalkIntent(Vector3 Direction)
{
    /// <summary>Whether the player wants to move.</summary>
    public bool IsMoving => Direction != Vector3.Zero;
}

/// <summary>What the scripted player wants while driving. The default value means to release every control.</summary>
/// <param name="Steer">Share of the tightest turn, from -1 (left) to 1 (right), also in reverse.</param>
/// <param name="Throttle">From -1 to 1 along the vehicle's forward axis. Negative brakes, then reverses.</param>
/// <param name="TargetSpeed">Wanted speed in metres per second, negative in reverse. Keys without analogue travel can compare it with the speed.</param>
public readonly record struct DriveIntent(float Steer, float Throttle, float TargetSpeed);

/// <summary>Something to go around that the collision world does not contain, or that deserves a name in the error.</summary>
/// <param name="Name">Shown when the player cannot pass.</param>
/// <param name="Center">Centre of the box.</param>
/// <param name="HalfExtents">Half of the size on each axis.</param>
/// <param name="Yaw">Rotation around +Y in radians.</param>
/// <param name="Velocity">Movement in metres per second.</param>
public readonly record struct PlayerObstacle(string Name, Vector3 Center, Vector3 HalfExtents, float Yaw = 0f, Vector3 Velocity = default);

/// <summary>What a <see cref="ScriptedPlayer{TGame}"/> needs from the game: where the player is, what is around, and the size of the body.</summary>
public abstract record PlayerControls<TGame> where TGame : Game
{
    /// <summary>Reads the pose of the walker or the vehicle.</summary>
    public required Func<TGame, PlayerPose> Pose { get; init; }

    /// <summary>The collision world to look for obstacles in. The player's own moving body is recognised by its place and ignored.</summary>
    public Func<TGame, PhysicsWorld>? Physics { get; init; }

    /// <summary>Adds obstacles that <see cref="Physics"/> does not contain.</summary>
    public Action<TGame, List<PlayerObstacle>>? Obstacles { get; init; }

    /// <summary>Obstacles that end below this height above the ground are stepped or driven over.</summary>
    public float StepHeight { get; init; } = 0.4f;

    /// <summary>Obstacles that start above this height are passed under.</summary>
    public float Height { get; init; } = 1.8f;

    /// <summary>How long the player waits for something that moves to clear the way.</summary>
    public float MaxWaitSeconds { get; init; } = 10f;
}

/// <summary>Turns the intention to walk into the input of one game.</summary>
public sealed record WalkControls<TGame> : PlayerControls<TGame> where TGame : Game
{
    /// <summary>Presses, releases and points whatever the game uses to walk. Called once per step.</summary>
    public required Action<GameTestSession<TGame>, WalkIntent> Apply { get; init; }

    /// <summary>The navigation mesh to plan on. Without it the player goes straight and around obstacles on level ground.</summary>
    public Func<TGame, NavMeshQuery>? Navigation { get; init; }

    /// <summary>Radius of the body.</summary>
    public float Radius { get; init; } = 0.4f;
}

/// <summary>Turns the intention to drive into the input of one game.</summary>
public sealed record DriveControls<TGame> : PlayerControls<TGame> where TGame : Game
{
    /// <summary>Presses, releases and points whatever the game uses to drive. Called once per step.</summary>
    public required Action<GameTestSession<TGame>, DriveIntent> Apply { get; init; }

    /// <summary>Length of the vehicle.</summary>
    public required float Length { get; init; }

    /// <summary>Width of the vehicle.</summary>
    public required float Width { get; init; }

    /// <summary>Radius of the tightest turn at low speed.</summary>
    public required float MinTurningRadius { get; init; }

    /// <summary>Space kept to obstacles on each side. Where it does not fit, the player accepts a third of it.</summary>
    public float Clearance { get; init; } = 0.35f;

    /// <summary>Highest speed in metres per second.</summary>
    public float MaxSpeed { get; init; } = 11f;

    /// <summary>Highest speed in reverse. Zero forbids reversing.</summary>
    public float MaxReverseSpeed { get; init; } = 2.5f;

    /// <summary>Braking the player counts on, in metres per second squared.</summary>
    public float Deceleration { get; init; } = 3f;

    /// <summary>Sideways acceleration accepted in turns, in metres per second squared.</summary>
    public float LateralAcceleration { get; init; } = 2.5f;
}
