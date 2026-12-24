namespace Smoke.Navigation;

/// <summary>
/// Configuration parameters controlling 3D NavMesh voxelization, polygonization, and agent clearance.
/// </summary>
public readonly record struct NavMeshBuildSettings
{
    public NavMeshBuildSettings() { }

    /// <summary>Horizontal voxel resolution in meters (smaller captures tighter doorways at higher bake cost).</summary>
    public float CellSize { get; init; } = 0.25f;

    /// <summary>Vertical voxel resolution in meters.</summary>
    public float CellHeight { get; init; } = 0.20f;

    /// <summary>Minimum ceiling clearance required for an agent to stand/walk, in meters.</summary>
    public float AgentHeight { get; init; } = 1.85f;

    /// <summary>Capsule radius eroded from walls and obstacle edges, in meters.</summary>
    public float AgentRadius { get; init; } = 0.40f;

    /// <summary>Maximum vertical step/stair riser height an agent can climb, in meters.</summary>
    public float AgentMaxClimb { get; init; } = 0.45f;

    /// <summary>Maximum walkable slope angle in degrees.</summary>
    public float AgentMaxSlopeDegrees { get; init; } = 45f;

    /// <summary>Minimum linear region span size (squared inside Recast) below which isolated islands are culled.</summary>
    public int RegionMinSize { get; init; } = 8;

    /// <summary>Minimum linear region span size below which regions are merged with neighbors.</summary>
    public int RegionMergeSize { get; init; } = 20;

    /// <summary>Maximum contour edge length in meters before subdivision.</summary>
    public float EdgeMaxLen { get; init; } = 12f;

    /// <summary>Maximum contour deviation error from raw voxels, in voxels/meters per Recast config.</summary>
    public float EdgeMaxError { get; init; } = 1.3f;

    /// <summary>Maximum vertices per convex NavMesh polygon (3..6).</summary>
    public int VertsPerPoly { get; init; } = 6;

    /// <summary>Sampling distance for detail mesh height approximation, in meters.</summary>
    public float DetailSampleDist { get; init; } = 6f;

    /// <summary>Maximum vertical error permitted for the detail height mesh, in meters.</summary>
    public float DetailSampleMaxError { get; init; } = 1f;

    /// <summary>Tile dimension in voxels along X and Z when building a tiled/dynamic NavMesh.</summary>
    public int TileSize { get; init; } = 50;

    /// <summary>Default navigation settings tuned for grounded humanoids.</summary>
    public static NavMeshBuildSettings HumanoidDefault => new();

    internal void Validate()
    {
        if (!float.IsFinite(CellSize) || CellSize <= 0f)
            throw new ArgumentOutOfRangeException(nameof(CellSize));
        if (!float.IsFinite(CellHeight) || CellHeight <= 0f)
            throw new ArgumentOutOfRangeException(nameof(CellHeight));
        if (!float.IsFinite(AgentHeight) || AgentHeight <= 0f)
            throw new ArgumentOutOfRangeException(nameof(AgentHeight));
        if (!float.IsFinite(AgentRadius) || AgentRadius < 0f)
            throw new ArgumentOutOfRangeException(nameof(AgentRadius));
        if (!float.IsFinite(AgentMaxClimb) || AgentMaxClimb < 0f)
            throw new ArgumentOutOfRangeException(nameof(AgentMaxClimb));
        if (!float.IsFinite(AgentMaxSlopeDegrees) || AgentMaxSlopeDegrees <= 0f || AgentMaxSlopeDegrees >= 90f)
            throw new ArgumentOutOfRangeException(nameof(AgentMaxSlopeDegrees));
        ArgumentOutOfRangeException.ThrowIfNegative(RegionMinSize);
        ArgumentOutOfRangeException.ThrowIfNegative(RegionMergeSize);
        if (!float.IsFinite(EdgeMaxLen) || EdgeMaxLen < 0f)
            throw new ArgumentOutOfRangeException(nameof(EdgeMaxLen));
        if (!float.IsFinite(EdgeMaxError) || EdgeMaxError <= 0f)
            throw new ArgumentOutOfRangeException(nameof(EdgeMaxError));
        if (VertsPerPoly < 3 || VertsPerPoly > 6)
            throw new ArgumentOutOfRangeException(nameof(VertsPerPoly));
        if (!float.IsFinite(DetailSampleDist) || DetailSampleDist < 0f)
            throw new ArgumentOutOfRangeException(nameof(DetailSampleDist));
        if (!float.IsFinite(DetailSampleMaxError) || DetailSampleMaxError < 0f)
            throw new ArgumentOutOfRangeException(nameof(DetailSampleMaxError));
        if (TileSize < 8)
            throw new ArgumentOutOfRangeException(nameof(TileSize));
    }
}
