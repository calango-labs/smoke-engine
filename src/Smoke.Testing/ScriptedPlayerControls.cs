using Smoke.Navigation;
using Smoke.Physics;
using Smoke.Platform;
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

    /// <summary>Reads the pose, the size and the tightest turn from a <see cref="VehicleController"/>, and drives with WASD.</summary>
    /// <remarks>Set <see cref="PlayerControls{TGame}.Physics"/> with a <c>with</c> expression, and <see cref="Apply"/> for other keys or a gamepad.</remarks>
    /// <param name="session">The size comes from the vehicle that the game has now.</param>
    /// <param name="vehicle">Finds the vehicle that the player drives.</param>
    public static DriveControls<TGame> FromVehicle(GameTestSession<TGame> session, Func<TGame, VehicleController> vehicle)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(vehicle);
        var settings = vehicle(session.Game).Settings;
        return new()
        {
            Pose = game => PoseOf(vehicle(game)),
            Apply = KeyboardControls.Drive<TGame>(game => vehicle(game).State.ForwardSpeedMetersPerSecond),
            Length = settings.ChassisSize.Z,
            Width = settings.ChassisSize.X,
            MinTurningRadius = TurningRadius(settings),
            MaxSpeed = MathF.Min(11f, settings.MaxForwardSpeedMetersPerSecond),
            MaxReverseSpeed = MathF.Min(2.5f, settings.MaxReverseSpeedMetersPerSecond),
        };
    }

    private static PlayerPose PoseOf(VehicleController vehicle)
    {
        var state = vehicle.State;
        var settings = vehicle.Settings;
        // The ground is where the wheels touch it, or below them in the air and before the first step.
        var ground = state.Position.Y + settings.WheelAttachHeightOffset - settings.SuspensionRestLength - settings.WheelRadius;
        if (state.GroundedWheelCount > 0)
        {
            ground = 0f;
            foreach (var wheel in state.Wheels)
                if (wheel.IsGrounded)
                    ground += wheel.ContactPoint.Y / state.GroundedWheelCount;
        }
        return new(state.Position with { Y = ground }, state.Forward, state.ForwardSpeedMetersPerSecond);
    }

    /// <summary>The steering angle falls with speed, so this is the circle that the vehicle still holds while it takes a tight turn.</summary>
    private static float TurningRadius(in VehicleSettings settings)
    {
        const float TurnSpeed = 4f;
        var share = Math.Clamp(1f - TurnSpeed / (settings.MaxForwardSpeedMetersPerSecond * (settings.SpeedSteerFadeRange ?? 1.6f)),
            settings.MinSpeedSteerFactor ?? 0.38f, 1f);
        return 2f * settings.WheelbaseHalfLength / MathF.Tan(settings.MaxSteerAngleRadians * share);
    }
}

/// <summary>Turns intentions into the WASD keys and the mouse, for the <c>Apply</c> of <see cref="WalkControls{TGame}"/> and <see cref="DriveControls{TGame}"/>.</summary>
public static class KeyboardControls
{
    /// <summary>Turns the view towards the way with the mouse, like a person, and holds W. For games that walk where the camera looks.</summary>
    /// <param name="view">Direction that W walks in. Its length and height do not matter.</param>
    /// <param name="radiansPerPixel">How far the view turns right for each pixel that the mouse moves right.</param>
    public static Action<GameTestSession<TGame>, WalkIntent> WalkWithMouse<TGame>(Func<TGame, Vector3> view, float radiansPerPixel) where TGame : Game
    {
        ArgumentNullException.ThrowIfNull(view);
        if (!float.IsFinite(radiansPerPixel) || radiansPerPixel == 0f)
            throw new ArgumentOutOfRangeException(nameof(radiansPerPixel), "The mouse must turn the view.");
        return (session, intent) =>
        {
            if (!intent.IsMoving)
            {
                session.HoldKeys();
                return;
            }
            var turn = Math.Clamp(TurnRight(view(session.Game), intent.Direction), -0.35f, 0.35f);
            if (MathF.Abs(turn) > 1e-4f)
                session.MoveMouseBy(turn / radiansPerPixel, 0f);
            session.HoldKeys(KeyCode.W);
        };
    }

    /// <summary>Holds the one or two of WASD that come closest to the way. For games whose camera does not follow the mouse.</summary>
    /// <param name="view">Direction that W walks in. Its length and height do not matter.</param>
    public static Action<GameTestSession<TGame>, WalkIntent> Walk<TGame>(Func<TGame, Vector3> view) where TGame : Game
    {
        ArgumentNullException.ThrowIfNull(view);
        return (session, intent) =>
        {
            if (!intent.IsMoving)
            {
                session.HoldKeys();
                return;
            }
            var (right, ahead) = MathF.SinCos(TurnRight(view(session.Game), intent.Direction));
            // Half of the 45 degrees between two neighbouring directions.
            const float Threshold = 0.3827f;
            Hold(session, ahead > Threshold, right < -Threshold, ahead < -Threshold, right > Threshold);
        };
    }

    /// <summary>Steers with A and D, drives with W, and brakes and reverses with S.</summary>
    /// <param name="speed">Speed along the front of the vehicle in metres per second, negative in reverse.</param>
    public static Action<GameTestSession<TGame>, DriveIntent> Drive<TGame>(Func<TGame, float> speed) where TGame : Game
    {
        ArgumentNullException.ThrowIfNull(speed);
        var owed = 0f;
        return (session, intent) =>
        {
            // A key turns fully or not at all, so taps make up a gentle turn. What a step gives too much, the next ones take back.
            owed = MathF.Abs(intent.Steer) < 0.02f ? 0f : Math.Clamp(owed + intent.Steer, -1f, 1f);
            var steer = owed > 0.5f ? 1f : owed < -0.5f ? -1f : 0f;
            owed -= steer;
            var ahead = intent.Throttle > 0.05f;
            var back = !ahead && (intent.Throttle < -0.3f || (intent.TargetSpeed < 0f && speed(session.Game) > intent.TargetSpeed));
            Hold(session, ahead, steer < 0f, back, steer > 0f);
        };
    }

    private static void Hold<TGame>(GameTestSession<TGame> session, bool w, bool a, bool s, bool d) where TGame : Game
    {
        Span<KeyCode> keys = stackalloc KeyCode[4];
        var count = 0;
        if (w)
            keys[count++] = KeyCode.W;
        if (a)
            keys[count++] = KeyCode.A;
        if (s)
            keys[count++] = KeyCode.S;
        if (d)
            keys[count++] = KeyCode.D;
        session.HoldKeys(keys[..count]);
    }

    /// <summary>The angle from one horizontal direction to another, positive clockwise seen from above.</summary>
    private static float TurnRight(Vector3 from, Vector3 to) => MathF.Atan2(from.X * to.Z - from.Z * to.X, from.X * to.X + from.Z * to.Z);
}
