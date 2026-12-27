using Smoke.Hosting;
using Smoke.Graphics.Abstractions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.World;

/// <summary>
/// Measures the rain occlusion map around the camera with downward rays against the static world: the same collision that
/// stops the rain drops, so floors under a roof stay dry. Cells keep their world coordinates wrapped into the map, so a camera
/// that moves only measures the cells it uncovers. Rays per frame are capped; unmeasured cells count as covered.
/// </summary>
public sealed class RainOcclusionGrid
{
    private const float RayStartAbove = 150f;
    private const float RayLength = 400f;

    private readonly float[] _heights = new float[RainOcclusionLayout.CellCount];
    private readonly int[] _cellX = new int[RainOcclusionLayout.CellCount];
    private readonly int[] _cellZ = new int[RainOcclusionLayout.CellCount];
    private readonly bool[] _measured = new bool[RainOcclusionLayout.CellCount];
    private int _refreshCursor;
    private (int X, int Z)? _completeOrigin;

    public RainOcclusionGrid() => Array.Fill(_heights, RainOcclusionLayout.Unknown);

    /// <summary>The map, laid out as <see cref="RainOcclusionLayout"/> describes.</summary>
    public ReadOnlySpan<float> Heights => _heights;

    /// <summary>The centre of the window the last update measured.</summary>
    public Vector3 Center { get; private set; }

    /// <summary>Cells of the current window not measured yet.</summary>
    public int PendingCells { get; private set; }

    /// <summary>
    /// Measures up to <paramref name="rayBudget"/> cells of the window around <paramref name="center"/> that do not hold their
    /// world cell yet, then spends up to <paramref name="refreshBudget"/> rays measuring cells again, in turn, so the map
    /// follows doors and wreckage. Returns the number of rays cast; the map changed when it is above zero.
    /// </summary>
    public int Update(IRaycastSource physics, Vector3 center, int rayBudget, int refreshBudget = 0)
    {
        ArgumentNullException.ThrowIfNull(physics);
        Center = center;
        var (originX, originZ) = RainOcclusionLayout.WindowOrigin(center);
        var rays = 0;
        var pending = 0;
        const int resolution = RainOcclusionLayout.Resolution;
        // Nearest first: rings of cells outward from the middle of the window, so the ground around the camera fills first.
        var complete = _completeOrigin == (originX, originZ);
        for (var ring = 0; ring < resolution / 2 && !complete; ring++)
        {
            var low = resolution / 2 - 1 - ring;
            var high = resolution / 2 + ring;
            for (var z = low; z <= high; z++)
            {
                var edgeRow = z == low || z == high;
                for (var x = low; x <= high; x += edgeRow ? 1 : high - low)
                {
                    var cellX = originX + x;
                    var cellZ = originZ + z;
                    var index = RainOcclusionLayout.IndexOf(cellX, cellZ);
                    if (_measured[index] && _cellX[index] == cellX && _cellZ[index] == cellZ)
                        continue;
                    if (rays >= rayBudget)
                    {
                        pending++;
                        continue;
                    }
                    Measure(physics, index, cellX, cellZ, center.Y);
                    rays++;
                }
            }
        }
        PendingCells = pending;
        _completeOrigin = pending == 0 ? (originX, originZ) : null;

        for (var i = 0; i < refreshBudget && pending == 0; i++)
        {
            var index = _refreshCursor;
            _refreshCursor = (_refreshCursor + 1) % RainOcclusionLayout.CellCount;
            Measure(physics, index, _cellX[index], _cellZ[index], center.Y);
            rays++;
        }
        return rays;
    }

    private void Measure(IRaycastSource physics, int index, int cellX, int cellZ, float centerY)
    {
        var origin = new Vector3((cellX + 0.5f) * RainOcclusionLayout.CellSize, centerY + RayStartAbove,
            (cellZ + 0.5f) * RainOcclusionLayout.CellSize);
        _heights[index] = physics.Raycast(origin, -Vector3.UnitY, RayLength, CollisionLayer.WorldStatic, out var hit)
            ? hit.Position.Y
            : RainOcclusionLayout.Open;
        _cellX[index] = cellX;
        _cellZ[index] = cellZ;
        _measured[index] = true;
    }
}


/// <summary>
/// Wets the world's surfaces with the soil saturation of <see cref="IWeatherState"/>, the moisture that already sets the
/// traction of mud, so what looks wet drives wet. Keeps them dry under cover, and dims the sky light there, with a
/// <see cref="RainOcclusionGrid"/> measured against the physics of <see cref="IRainEnvironmentSource"/>.
/// </summary>
public sealed partial class SurfaceWetnessSubsystem : GameSubsystem, IRenderSubsystem
{
    private IRainEnvironmentSource environmentSource = null!;
    private IWeatherState _weather = null!;
    private IRaycastSource? _queries;

    protected override void OnInitialize()
    {
        environmentSource = Services.GetRequired<IRainEnvironmentSource>();
        _weather = Services.GetRequired<IWeatherState>();
        Services.TryGet(out _queries);
    }

    private const int RayBudget = 512;
    private const int RefreshBudget = 16;

    private readonly RainOcclusionGrid _grid = new();
    private (int X, int Z) _sentOrigin = (int.MinValue, int.MinValue);
    private IViewportRenderer? _sentRenderer;

    public override int ExecutionOrder => 206;

    public RainOcclusionGrid Occlusion => _grid;

    /// <summary>
    /// Surface wetness for a soil saturation and the rain at the camera, both 0 to 1: surfaces wet with the soil, and puddles
    /// stand once it passes 60% and spread until it is full.
    /// </summary>
    public static ViewportSurfaceWetness FromSoil(float soilSaturation, float rainIntensity)
    {
        var soil = float.IsFinite(soilSaturation) ? Math.Clamp(soilSaturation, 0f, 1f) : 0f;
        var puddles = Math.Clamp((soil - 0.6f) / 0.4f, 0f, 1f);
        var rain = float.IsFinite(rainIntensity) ? Math.Clamp(rainIntensity, 0f, 1f) : 0f;
        return new ViewportSurfaceWetness(soil, puddles * puddles * (3f - 2f * puddles), rain);
    }

    public void OnRender(in RenderStepContext context)
    {
        var weather = _weather;
        var rain = context.CameraSubmersionMeters > 0f ? 0f : weather.RainIntensityAt(context.CameraEye);
        var wetness = FromSoil(weather.SoilSaturation01, rain);
        context.Renderer.SurfaceWetness = wetness;
        // The map also dims the sky light under roofs, so it is kept in dry weather too.
        if ((environmentSource.Physics ?? _queries) is not { } physics)
            return;
        // The renderer reads the window from the centre, so a window that moved onto cells measured before is sent too.
        var origin = RainOcclusionLayout.WindowOrigin(context.CameraEye);
        if (_grid.Update(physics, context.CameraEye, RayBudget, RefreshBudget) > 0 || origin != _sentOrigin ||
            !ReferenceEquals(context.Renderer, _sentRenderer))
        {
            context.Renderer.SetRainOcclusion(_grid.Heights, _grid.Center);
            _sentOrigin = origin;
            _sentRenderer = context.Renderer;
        }
    }
}

/// <summary>Builder extensions for adding <see cref="SurfaceWetnessSubsystem"/>.</summary>
public static class SurfaceWetnessHostBuilderExtensions
{
    public static GameHostBuilder AddSurfaceWetness(this GameHostBuilder builder, IRainEnvironmentSource environmentSource)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(environmentSource);
        return builder.TryUseDefaultService(environmentSource).TryAddSubsystem(new SurfaceWetnessSubsystem());
    }
}
