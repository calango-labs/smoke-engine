using Smoke.Testing;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Platform.Tests.VisualTesting;

/// <summary>Shared flight scenario for simulation, spatial queries and Vulkan readback.</summary>
public sealed class VisualBeaconFlightScene : Game
{
    public const string ScenarioId = "beacon-flight";
    public const string CheckpointApproach = "approach";
    public const string CheckpointApproachLateral = "approach-lateral";
    public const string CheckpointApproachMutated = "approach-mutated";
    public const string ViewGameplay = "gameplay";
    public const string ViewLateral = "lateral";
    public const int DefaultWidth = 640;
    public const int DefaultHeight = 360;
    public const int DefaultSeed = 42;
    public const int DefaultWarmupFrames = 4;
    public const int ApproachSteps = 60;
    public const float ShipSpeedUnitsPerSecond = 8f;

    public static readonly Vector3 ShipStartPosition = new(0f, 2f, 0f);
    public static readonly Vector3 BeaconWorldPosition = new(0f, 2f, -12f);

    public static readonly Camera3D GameplayCamera = new(
        Eye: new Vector3(0f, 5.2f, -0.5f),
        Target: new Vector3(0f, 1.8f, -11.5f),
        Up: Vector3.UnitY,
        VerticalFovRadians: 58f * MathF.PI / 180f,
        NearPlane: 0.1f,
        FarPlane: 200f);

    public static readonly Camera3D LateralCamera = new(
        Eye: new Vector3(13.5f, 4.0f, -9.5f),
        Target: new Vector3(0f, 1.8f, -9.5f),
        Up: Vector3.UnitY,
        VerticalFovRadians: 55f * MathF.PI / 180f,
        NearPlane: 0.1f,
        FarPlane: 200f);

    private Entity _ship;
    private Entity _beacon;
    private Entity _mutationSlab;

    public Entity Ship => _ship;
    public Entity Beacon => _beacon;
    public GameScene World => Scene;
    public Vector3 CurrentMovement => Movement;
    public int UpdateCalls { get; private set; }
    public int RestartCalls { get; private set; }
    public int LoadCalls { get; private set; }
    public int DrawCallCount { get; private set; }
    public int UnloadCalls { get; private set; }
    public ApplicationWindow HostWindow => Window;
    public float Speed { get; init; } = ShipSpeedUnitsPerSecond;
    public Vector3 ShipPosition => _ship.Position;
    public Vector3 BeaconPosition => _beacon.Position;

    protected override void Load()
    {
        LoadCalls++;
        // High-contrast dark slate floor providing depth separation for all asymmetric markers.
        Scene.Add(Primitives.Box(new Vector3(40f, 0.4f, 40f)), new Vector3(0f, -0.2f, -8f), new Vector3(0.06f, 0.09f, 0.14f));

        // Player entity "ship" with port (-X, red) and starboard (+X, green) wings to detect horizontal flips & channel swaps.
        _ship = Scene.Add(Primitives.Box(new Vector3(0.9f, 0.5f, 2.2f)), ShipStartPosition, new Vector3(0.05f, 0.80f, 0.96f));
        Scene.Attach(_ship, Primitives.Box(new Vector3(0.55f, 0.30f, 0.85f)), new Vector3(0f, 0.32f, -0.15f), new Vector3(0.08f, 0.14f, 0.30f));
        Scene.Attach(_ship, Primitives.Box(new Vector3(1.4f, 0.18f, 0.7f)), new Vector3(-1.05f, 0f, 0.2f), new Vector3(0.95f, 0.12f, 0.10f));
        Scene.Attach(_ship, Primitives.Box(new Vector3(1.4f, 0.18f, 0.7f)), new Vector3(1.05f, 0f, 0.2f), new Vector3(0.12f, 0.90f, 0.25f));

        // Target entity "beacon" at (0, 2, -12) with orange base pad.
        _beacon = Scene.Add(Primitives.Box(new Vector3(1.2f, 3.0f, 1.2f)), BeaconWorldPosition, new Vector3(1.0f, 0.68f, 0.08f));
        Scene.Attach(_beacon, Primitives.Box(new Vector3(2.2f, 0.16f, 2.2f)), new Vector3(0f, -1.92f, 0f), new Vector3(1.0f, 0.42f, 0.04f));

        // Distinct asymmetric colored markers at known world positions to reveal flips, swaps, and drift.
        Scene.Add(Primitives.Box(new Vector3(1.4f, 3.6f, 1.4f)), new Vector3(-4.5f, 1.8f, -6.5f), new Vector3(0.92f, 0.10f, 0.14f));
        Scene.Add(Primitives.Box(new Vector3(2.6f, 2.0f, 1.5f)), new Vector3(3.8f, 1.0f, -9.5f), new Vector3(0.10f, 0.85f, 0.22f));
        Scene.Add(Primitives.Box(new Vector3(1.0f, 2.2f, 1.0f)), new Vector3(-2.4f, 1.1f, -15.0f), new Vector3(0.12f, 0.30f, 0.96f));
        Scene.Add(Primitives.Sphere(0.9f), new Vector3(-2.4f, 2.9f, -15.0f), new Vector3(0.16f, 0.40f, 0.98f));
        Scene.Add(Primitives.Box(new Vector3(1.3f, 6.0f, 1.3f)), new Vector3(5.2f, 3.0f, -13.5f), new Vector3(0.90f, 0.16f, 0.82f));
        Scene.Add(Primitives.Box(new Vector3(2.8f, 0.30f, 0.6f)), new Vector3(1.2f, 0.15f, -10.0f), new Vector3(0.95f, 0.95f, 0.95f));

        // Unambiguous mutation slab toggled on between captures to catch stale/delayed readback.
        _mutationSlab = Scene.Add(Primitives.Box(new Vector3(3.6f, 2.4f, 0.8f)), new Vector3(0.4f, 2.1f, -5.5f), new Vector3(0.98f, 0.18f, 0.82f));
        _mutationSlab.Visible = false;

        Camera.Follow(_ship);
    }

    protected override void Update(float deltaTime)
    {
        UpdateCalls++;
        _ship.Position += Movement * (Speed * deltaTime);
    }

    protected override void Restart()
    {
        RestartCalls++;
        _ship.Position = ShipStartPosition;
        _beacon.Visible = true;
        _mutationSlab.Visible = false;
    }

    protected override void Unload() => UnloadCalls++;
    protected override void Draw(IViewportRenderer renderer) => DrawCallCount++;

    /// <summary>Applies an unmistakable visual mutation to prove readback does not reuse a stale frame.</summary>
    public void ApplyUnambiguousMutation()
    {
        _mutationSlab.Visible = true;
        _beacon.Visible = false;
        _ship.Position = new Vector3(-2.5f, 3.2f, -10.5f);
    }

    public static async ValueTask<GameTestSession<VisualBeaconFlightScene>> ApproachAsync(CancellationToken token)
    {
        var session = await GameTestSession<VisualBeaconFlightScene>.CreateAsync(
            () => new VisualBeaconFlightScene(), options =>
            {
                options.Window.Width = DefaultWidth;
                options.Window.Height = DefaultHeight;
            }, token);
        try
        {
            session.SetMovement(-Vector3.UnitZ);
            session.AdvanceBy(1, cancellationToken: token);
            if (session.SimulationStep != ApproachSteps ||
                Vector3.Distance(session.Game.ShipPosition, new(0, 2, -8)) > .0001f ||
                session.Game.BeaconPosition != BeaconWorldPosition)
                throw new InvalidOperationException($"Unexpected approach at tick {session.SimulationStep}, ship {session.Game.ShipPosition}.");
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>Applies a graphics quality preset with temporal effects explicitly stabilized for repeatable captures.</summary>
    public static VisualTemporalStabilizationInfo ConfigureDeterministicRenderer(
        IViewportRenderer renderer,
        GraphicsQualityLevel preset)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        var profile = new GraphicsQualityProfile();
        var settings = profile.GetPreset(preset) with { RenderScale = 1.0f };
        profile.Apply(renderer, settings);

        renderer.TemporalAntiAliasingEnabled = false;
        renderer.AutoExposure = AutoExposureSettings.Disabled;
        renderer.DynamicRenderScale = default;
        renderer.AsyncPipelineCompilationEnabled = false;
        renderer.MotionBlurSeconds = 0f;
        renderer.WindStrength = 0f;
        renderer.VSyncEnabled = false;
        renderer.RenderScale = 1.0f;
        renderer.Light = DirectionalLight.Default;
        renderer.Atmosphere = new ViewportAtmosphere(
            horizonColor: new Vector3(0.45f, 0.62f, 0.80f),
            zenithColor: new Vector3(0.14f, 0.34f, 0.68f),
            fogStart: 30f,
            fogEnd: 140f,
            skyAmbientColor: new Vector3(0.42f, 0.52f, 0.68f),
            groundAmbientColor: new Vector3(0.20f, 0.22f, 0.26f),
            sunGlowIntensity: 0f,
            exposure: 1.0f,
            toneMappingEnabled: true,
            cloudCoverage: 0f,
            bloomIntensity: 0f,
            ambientOcclusionStrength: 0f);

        return new VisualTemporalStabilizationInfo(
            TemporalAntiAliasingEnabled: renderer.TemporalAntiAliasingEnabled,
            AutoExposureEnabled: renderer.AutoExposure.Enabled,
            DynamicRenderScaleEnabled: renderer.DynamicRenderScale.Enabled,
            AsyncPipelineCompilationEnabled: renderer.AsyncPipelineCompilationEnabled,
            CloudCoverage: renderer.Atmosphere.Value.CloudCoverage,
            MotionBlurSeconds: renderer.MotionBlurSeconds);
    }
}
