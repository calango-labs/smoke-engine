using Smoke.Assets;
using Smoke.Assets.Authoring.World;
using Smoke.Assets.Gltf;
using Smoke.Assets.World;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Physics;
using Smoke.Cli.World.Validation;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>Mesh colliders and surface tags from glTF extras through the cooked world to physics.</summary>
public sealed class MeshColliderWorldTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"smoke-mesh-collider-{Guid.NewGuid():N}");

    private static readonly Quaternion Bank = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public MeshColliderWorldTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>A level 2 m square facing +Y; a box of its bounds would have no thickness.</summary>
    private static GlbSceneMeshSpec Plane() => new("Plane",
        [
            new MeshVertex(-1f, 0f, 1f, 1, 1, 1, 0, 1, 0, 0, 0),
            new MeshVertex(1f, 0f, 1f, 1, 1, 1, 0, 1, 0, 1, 0),
            new MeshVertex(1f, 0f, -1f, 1, 1, 1, 0, 1, 0, 1, 1),
            new MeshVertex(-1f, 0f, -1f, 1, 1, 1, 0, 1, 0, 0, 1)
        ],
        [0, 1, 2, 0, 2, 3],
        [new MeshPrimitive(0, 6, 0)]);

    private static GlbSceneNodeSpec Node(string id, int mesh, Vector3 translation, Quaternion? rotation = null,
        Vector3? scale = null, params ImportedExtraProperty[] extras) =>
        new(id, null, mesh, translation, rotation, scale,
            Extras: [ImportedExtraProperty.FromString("semanticId", id), ImportedExtraProperty.FromBoolean("collision", true), .. extras]);

    private static ImportedExtraProperty Mesh => ImportedExtraProperty.FromBoolean("meshCollider", true);
    private static ImportedExtraProperty Tag(double value) => ImportedExtraProperty.FromNumber("surfaceTag", value);

    private string WriteSource(params GlbSceneNodeSpec[] nodes)
    {
        var path = Path.Combine(_root, "track.glb");
        GlbSceneWriter.Write(path, new GlbSceneSpec(
            "Track",
            nodes,
            [Plane(), GlbReferenceWorldFactory.CreateBoxMesh("Unit", Vector3.One, 0)],
            [new MeshMaterial("Asphalt", 0.3f, 0.3f, 0.3f, 1f, 0f, 0.9f)]));
        return path;
    }

    private Task<WorldCookResult> Cook(string output, params GlbSceneNodeSpec[] nodes) =>
        GlbWorldPipeline.CookWorldAsync(WriteSource(nodes), Path.Combine(_root, output), cancellationToken: Token);

    private static CookedRegionEntity Entity(WorldCookResult result, string id) =>
        CookedWorldRegion.Load(Path.Combine(Path.GetDirectoryName(result.IndexPath)!,
            result.WorldIndex!.Regions[0].PayloadRelativePath)).FindBySemanticId(id)!;

    private static string RegionJson(WorldCookResult result) =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(result.IndexPath)!, result.WorldIndex!.Regions[0].PayloadRelativePath));

    private GlbSceneNodeSpec[] Track(double roadTag = 7, bool boxTagged = true) =>
    [
        Node("track.bank", 0, new(0f, 2f, 0f), Bank, new(6f, 1f, 3f), Mesh, Tag(roadTag)),
        Node("track.kerb", 1, new(20f, 0f, 0f), extras: boxTagged ? [Tag(9)] : []),
        Node("track.wall", 1, new(30f, 0f, 0f))
    ];

    [Fact]
    public async Task CookedMeshColliderAndTagsReachPhysicsWithBakedTransform()
    {
        var result = await Cook("cooked", Track());
        Assert.True(result.Published, string.Join(Environment.NewLine, result.ValidationReport.Findings.Select(f => f.Message)));

        var bank = Entity(result, "track.bank");
        Assert.True(bank.HasMeshCollider);
        Assert.Null(bank.Collider);
        Assert.Equal(7u, bank.SurfaceTag);
        Assert.Equal(3, result.ValidationReport.GlobalStats.TotalColliders);

        var world = await AuthoredWorld.LoadAsync(result.IndexPath!, Token);
        using var physics = new PhysicsWorld(new Vector3(0f, -9.81f, 0f), workerThreadCount: 1);
        world.Populate(new GameScene(), physics);

        var normal = Vector3.Transform(Vector3.UnitY, Bank);
        // 5 m along the scaled X axis is inside the 6 m half width, far outside the unscaled mesh.
        var point = new Vector3(0f, 2f, 2.5f) + Vector3.Transform(new Vector3(5f, 0f, 0f), Bank);
        Assert.True(physics.Raycast(point + normal, -normal, 3f, out var hit));
        Assert.Equal(1f, hit.Distance, 3);
        Assert.True(Vector3.Distance(normal, hit.Normal) < 1e-3f);
        Assert.Equal(7u, hit.SurfaceTag);

        Assert.True(physics.Raycast(new Vector3(20f, 5f, 0f), -Vector3.UnitY, 10f, out var kerb));
        Assert.Equal(9u, kerb.SurfaceTag);
        Assert.True(physics.Raycast(new Vector3(30f, 5f, 0f), -Vector3.UnitY, 10f, out var wall));
        Assert.Equal(0u, wall.SurfaceTag);
    }

    [Fact]
    public async Task WorldsWithoutTheExtrasWriteNoNewProperties()
    {
        var result = await Cook("cooked", Track()[2]);

        var json = RegionJson(result);
        Assert.DoesNotContain("hasMeshCollider", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("surfaceTag", json, StringComparison.OrdinalIgnoreCase);
        var wall = Entity(result, "track.wall");
        Assert.NotNull(wall.Collider);
        Assert.False(wall.HasMeshCollider);
    }

    [Fact]
    public async Task IncrementalCookAndDiffNoticeColliderAndTagChanges()
    {
        var before = await Cook("before", Track());
        var again = await Cook("before", Track());
        Assert.Equal(1, again.ReusedRegions);

        var after = await Cook("after", Track(roadTag: 8));
        Assert.NotEqual(before.WorldIndex!.Regions[0].RegionHash, after.WorldIndex!.Regions[0].RegionHash);
        var change = Assert.Single(GlbWorldPipeline.DiffCookedWorlds(before.IndexPath!, after.IndexPath!).Changes,
            c => c.SemanticId == "track.bank");
        Assert.Contains("collision", change.ChangedFields);

        // The same source bytes cooked with another key name are not mistaken for the earlier output.
        var source = WriteSource(Track());
        var renamed = await GlbWorldPipeline.CookWorldAsync(source, Path.Combine(_root, "before"),
            new WorldCookOptions { MappingProfile = new GlbWorldMappingProfile(SurfaceTagKey: "unused") }, Token);
        Assert.NotEqual(before.WorldIndex.Regions[0].RegionHash, renamed.WorldIndex?.Regions[0].RegionHash);
    }

    [Theory]
    [InlineData(-1d)]
    [InlineData(1.5d)]
    [InlineData(4294967296d)]
    public async Task InvalidSurfaceTagsAreRejected(double tag)
    {
        var result = await Cook("cooked", Node("track.bank", 0, Vector3.Zero, extras: [Mesh, Tag(tag)]));

        Assert.False(result.Published);
        Assert.Contains(result.ValidationReport.Findings, f => f.Code == "COLLIDER_INVALID_SURFACE_TAG");
    }

    [Fact]
    public async Task ShearedMeshColliderIsDiagnosed()
    {
        var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.7f);
        var result = await Cook("cooked",
            new GlbSceneNodeSpec("group", null, null, Scale: new(3f, 1f, 1f),
                Extras: [ImportedExtraProperty.FromString("semanticId", "group")]),
            Node("track.bank", 0, Vector3.Zero, turn, extras: Mesh) with { ParentIndex = 0 });

        Assert.Contains(result.ValidationReport.Findings, f => f.Code == "COLLIDER_SHEARED_TRANSFORM");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorldToolValidatesAgainstTheMeshNotItsBounds(bool cooked)
    {
        // "clear" is under the banked plane but inside its axis-aligned bounds; "embedded" straddles the plane.
        static GlbSceneNodeSpec Probe(string id, Vector3 position) => new(id, null, null, position,
            Extras: [ImportedExtraProperty.FromString("semanticId", id)]);
        GlbSceneNodeSpec[] nodes = [.. Track(), Probe("clear", new(4f, 1.5f, 0f)), Probe("embedded", new(0f, 2f, 0f))];
        var path = cooked ? (await Cook("cooked", nodes)).IndexPath! : WriteSource(nodes);

        var report = WorldValidationRunner.Run(path, new WorldValidationRunOptions
        {
            Groups = WorldValidationGroups.Structure | WorldValidationGroups.Physics,
            Config = new WorldValidationConfig
            {
                Spatial = new SpatialValidationConfig
                {
                    Placements =
                    [
                        new PlacementRule { SemanticId = "clear", SphereRadius = 0.3f },
                        new PlacementRule { SemanticId = "embedded", SphereRadius = 0.3f }
                    ]
                }
            }
        }, Token);

        var error = Assert.Single(report.Report.Diagnostics, d => d.Severity == "error");
        Assert.Equal("embedded", error.ElementId);
    }
}
