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

    private readonly float[] _heights;
    private readonly int[] _cellX;
    private readonly int[] _cellZ;
    private readonly bool[] _measured;
    private int _refreshCursor;
    private (int X, int Z)? _completeOrigin;
    private float _completeCenterY;

    public RainOcclusionGrid() : this(RainOcclusionLayout.Resolution) { }

    public RainOcclusionGrid(int resolution)
    {
        if (!RainOcclusionLayout.IsValidResolution(resolution))
            throw new ArgumentOutOfRangeException(nameof(resolution), resolution,
                $"Rain occlusion resolution must be a power of two between {RainOcclusionLayout.MinResolution} and {RainOcclusionLayout.MaxResolution}.");
        Resolution = resolution;
        var cellCount = resolution * resolution;
        _heights = new float[cellCount];
        _cellX = new int[cellCount];
        _cellZ = new int[cellCount];
        _measured = new bool[cellCount];
        Array.Fill(_heights, RainOcclusionLayout.Unknown);
        PendingCells = cellCount;
    }

    /// <summary>Cells per side of this occlusion window.</summary>
    public int Resolution { get; }

    /// <summary>The map, laid out as <see cref="RainOcclusionLayout"/> describes.</summary>
    public ReadOnlySpan<float> Heights => _heights;

    /// <summary>The centre of the window the last update measured.</summary>
    public Vector3 Center { get; private set; }

    /// <summary>Cells of the current window not measured yet.</summary>
    public int PendingCells { get; private set; }

    /// <summary>Marks every cell unmeasured and clears cached heights so the window fills again from scratch.</summary>
    public void InvalidateAll()
    {
        Array.Clear(_measured);
        Array.Fill(_heights, RainOcclusionLayout.Unknown);
        _completeOrigin = null;
        _refreshCursor = 0;
        PendingCells = _heights.Length;
    }

    /// <summary>
    /// Marks currently measured cells overlapping the horizontal bounds [<paramref name="min"/>, <paramref name="max"/>]
    /// for re-measurement while keeping their previous heights until replaced (preventing one-frame wet/dry flashes).
    /// </summary>
    public void InvalidateBounds(Vector3 min, Vector3 max)
    {
        var (minCellX, minCellZ) = RainOcclusionLayout.CellOf(MathF.Min(min.X, max.X), MathF.Min(min.Z, max.Z));
        var (maxCellX, maxCellZ) = RainOcclusionLayout.CellOf(MathF.Max(min.X, max.X), MathF.Max(min.Z, max.Z));
        var spanX = Math.Min((long)maxCellX - minCellX + 1, Resolution);
        var spanZ = Math.Min((long)maxCellZ - minCellZ + 1, Resolution);
        var invalidated = false;
        for (var dz = 0L; dz < spanZ; dz++)
        {
            var cz = minCellZ + (int)dz;
            for (var dx = 0L; dx < spanX; dx++)
            {
                var cx = minCellX + (int)dx;
                var index = RainOcclusionLayout.IndexOf(cx, cz, Resolution);
                if (_measured[index] && _cellX[index] == cx && _cellZ[index] == cz)
                {
                    _measured[index] = false;
                    invalidated = true;
                }
            }
        }
        if (invalidated)
            _completeOrigin = null;
    }

    /// <summary>
    /// Measures up to <paramref name="rayBudget"/> cells of the window around <paramref name="center"/> that do not hold their
    /// world cell yet, then spends up to <paramref name="refreshBudget"/> rays measuring cells again, in turn, so the map
    /// follows doors and wreckage. Returns the number of rays cast; the map changed when it is above zero.
    /// </summary>
    public int Update(IRaycastSource physics, Vector3 center, int rayBudget, int refreshBudget = 0)
    {
        ArgumentNullException.ThrowIfNull(physics);
        Center = center;
        var resolution = Resolution;
        var (originX, originZ) = RainOcclusionLayout.WindowOrigin(center, resolution);
        var rays = 0;
        var pending = 0;
        if (_completeOrigin.HasValue && MathF.Abs(center.Y - _completeCenterY) > 64f)
        {
            // Keep existing heights to avoid a one-frame flash, but re-measure from the new ray origin altitude.
            Array.Clear(_measured);
            _completeOrigin = null;
        }
        // Skip the concentric ring walk when the same window was already completed at a compatible elevation.
        var complete = _completeOrigin == (originX, originZ);
        // Nearest first: rings of cells outward from the middle of the window, so the ground around the camera fills first.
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
                    var index = RainOcclusionLayout.IndexOf(cellX, cellZ, resolution);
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
        if (pending == 0)
        {
            if (_completeOrigin != (originX, originZ))
                _completeCenterY = center.Y;
            _completeOrigin = (originX, originZ);
        }
        else
        {
            _completeOrigin = null;
        }

        var cellCount = _heights.Length;
        for (var i = 0; i < refreshBudget && pending == 0; i++)
        {
            var index = _refreshCursor;
            _refreshCursor = (_refreshCursor + 1) % cellCount;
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

    private readonly RainOcclusionGrid _grid;
    private (int X, int Z) _sentOrigin = (int.MinValue, int.MinValue);
    private IViewportRenderer? _sentRenderer;

    public SurfaceWetnessSubsystem() : this(RainOcclusionLayout.HighResolution) { }

    public SurfaceWetnessSubsystem(int resolution) => _grid = new RainOcclusionGrid(resolution);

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
        var origin = RainOcclusionLayout.WindowOrigin(context.CameraEye, _grid.Resolution);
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
    public static GameHostBuilder AddSurfaceWetness(this GameHostBuilder builder, IRainEnvironmentSource environmentSource) =>
        AddSurfaceWetness(builder, environmentSource, RainOcclusionLayout.HighResolution);

    public static GameHostBuilder AddSurfaceWetness(this GameHostBuilder builder, IRainEnvironmentSource environmentSource, int resolution)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(environmentSource);
        return builder.TryUseDefaultService(environmentSource).TryAddSubsystem(new SurfaceWetnessSubsystem(resolution));
    }
}
