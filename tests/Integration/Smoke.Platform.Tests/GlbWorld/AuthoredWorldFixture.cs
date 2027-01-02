using Smoke.Assets;
using Smoke.Assets.Authoring.World;
using Smoke.Assets.Gltf;
using Smoke.Assets.World;
using Smoke.Hosting;
using Smoke.Mathematics;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>A small GLB world cooked by the real pipeline; the source GLBs are deleted before it is loaded.</summary>
internal sealed class AuthoredWorldFixture : IDisposable
{
    public const string IdSpawn = "spawn.player";
    public const string IdFloor = "yard.floor";
    public const string IdLedge = "yard.ledge";
    public const string IdGhost = "yard.ghost";
    public const string IdCrateA = "yard.crate_a";
    public const string IdCrateB = "yard.crate_b";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"smoke-authored-{Guid.NewGuid():N}");

    private AuthoredWorldFixture() => Directory.CreateDirectory(_root);

    public string CookedDirectory => Path.Combine(_root, "cooked");
    public string IndexPath { get; private set; } = string.Empty;

    /// <summary>
    /// One region: a walkable floor, a spawn marker, a 6 m ledge yawed 90 degrees under a translated group,
    /// a hidden solid block and two instances of one textured crate.
    /// </summary>
    public static Task<AuthoredWorldFixture> CookYardAsync(
        ImportedExtraProperty[]? crateExtras = null,
        Vector3? crateScale = null) =>
        CookAsync(source =>
        {
            var path = Path.Combine(source, "yard.glb");
            GlbSceneWriter.Write(path, new GlbSceneSpec(
                "Yard",
                [
                    Node(IdFloor, mesh: 0, translation: new(0f, -0.5f, 0f), extras:
                    [
                        ImportedExtraProperty.FromBoolean("navWalkable", true),
                        ImportedExtraProperty.FromBoolean("collision", true)
                    ]),
                    Node(IdSpawn, translation: new(1f, 0f, 2f), extras: [ImportedExtraProperty.FromString("role", "spawn")]),
                    Node("yard.group", translation: new(5f, 0f, 0f)),
                    // Index 3: a unit box scaled into a beam whose long axis the yaw turns from X to Z.
                    Node(IdLedge, mesh: 1, parent: 2, translation: new(0f, 0.5f, 0f),
                        rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f), scale: new(6f, 1f, 1f),
                        extras: [ImportedExtraProperty.FromBoolean("collision", true)]),
                    Node(IdGhost, mesh: 1, translation: new(-6f, 0.5f, -6f), extras:
                    [
                        ImportedExtraProperty.FromBoolean("visible", false),
                        ImportedExtraProperty.FromBoolean("collision", true)
                    ]),
                    Node(IdCrateA, mesh: 2, translation: new(-4f, 0.5f, 4f), scale: crateScale, extras: crateExtras),
                    Node(IdCrateB, mesh: 2, translation: new(-4f, 0.5f, 6f))
                ],
                [
                    GlbReferenceWorldFactory.CreateBoxMesh("Floor", new(20f, 1f, 20f), 0),
                    GlbReferenceWorldFactory.CreateBoxMesh("Unit", Vector3.One, 0),
                    GlbReferenceWorldFactory.CreateBoxMesh("Crate", new(0.8f, 1f, 0.8f), 1)
                ],
                [
                    new MeshMaterial("Stone", 0.6f, 0.6f, 0.6f, 1f, 0f, 0.9f),
                    new MeshMaterial("Wood", 0.8f, 0.6f, 0.4f, 1f, 0f, 0.8f) { BaseColorTextureIndex = 0 }
                ],
                [new ImportedImage("Grain", ImportedImageFormat.Png,
                    GlbReferenceWorldFactory.CreateTinyPng(4, 4, (180, 150, 100, 255), (120, 90, 60, 255)))],
                [new MeshTexture(0, default)]));
            return path;
        });

    /// <summary>One sphere, cooked with two simpler levels.</summary>
    public static Task<AuthoredWorldFixture> CookLevelsAsync(params ImportedExtraProperty[] extras) =>
        CookAsync(source =>
        {
            var sphere = PrimitiveMeshBuilder.CreateSphere(32, 24);
            var path = Path.Combine(source, "levels.glb");
            GlbSceneWriter.Write(path, new GlbSceneSpec(
                "Levels",
                [Node(IdCrateA, mesh: 0, extras: extras)],
                [new("Sphere", sphere.Vertices.ToArray(), sphere.Indices.ToArray(), sphere.Primitives.ToArray())],
                [new MeshMaterial("Stone", 0.6f, 0.6f, 0.6f, 1f, 0f, 0.9f)]));
            return path;
        }, new() { Lods = [new(0.3f, 0.5f), new(0.1f, 0.15f)] });

    /// <summary>Two regions that each hold one empty node with the same semantic ID, and a solid block of one shared mesh. The east region is at X = 30.</summary>
    public static Task<AuthoredWorldFixture> CookDuplicateIdAsync(string semanticId) =>
        CookAsync(source =>
        {
            foreach (var region in new[] { "east", "west" })
            {
                GlbSceneWriter.Write(Path.Combine(source, $"{region}.glb"),
                    new GlbSceneSpec(
                    region,
                    [
                        Node(semanticId, translation: new(region == "east" ? 30f : 0f, 0.5f, 0f)),
                        Node($"{region}.block", mesh: 0, translation: new(region == "east" ? 30f : 0f, 0.5f, 0f),
                            extras: [ImportedExtraProperty.FromBoolean("collision", true)])
                    ],
                    [GlbReferenceWorldFactory.CreateBoxMesh("Unit", Vector3.One, 0)],
                    [new MeshMaterial("Stone", 0.6f, 0.6f, 0.6f, 1f, 0f, 0.9f)]));
            }
            var index = Path.Combine(source, "index.glb");
            GlbSceneWriter.Write(index, new GlbSceneSpec(
                "Index",
                [.. new[] { "east", "west" }.Select(region => new GlbSceneNodeSpec(region, Extras:
                [
                    ImportedExtraProperty.FromString("role", "region_ref"),
                    ImportedExtraProperty.FromString("regionId", region),
                    ImportedExtraProperty.FromString("sourceFile", $"{region}.glb")
                ]))],
                [],
                []));
            return index;
        });

    private static GlbSceneNodeSpec Node(
        string id,
        int? mesh = null,
        int? parent = null,
        Vector3? translation = null,
        Quaternion? rotation = null,
        Vector3? scale = null,
        ImportedExtraProperty[]? extras = null) =>
        new(id, parent, mesh, translation, rotation, scale,
            Extras: [ImportedExtraProperty.FromString("semanticId", id), .. extras ?? []]);

    private static async Task<AuthoredWorldFixture> CookAsync(Func<string, string> writeSources, WorldCookOptions? options = null)
    {
        var fixture = new AuthoredWorldFixture();
        var source = Path.Combine(fixture._root, "source");
        Directory.CreateDirectory(source);
        var result = await GlbWorldPipeline.CookWorldAsync(
            writeSources(source), fixture.CookedDirectory, options, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Published, string.Join(Environment.NewLine, result.ValidationReport.Findings.Select(f => f.Message)));
        fixture.IndexPath = result.IndexPath!;
        Directory.Delete(source, recursive: true);
        return fixture;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    /// <summary>Keeps the instances a scene submits, in batch order.</summary>
    internal sealed class InstanceRecorder : IViewportRenderer
    {
        public List<(MeshData Mesh, ViewportMeshInstance Instance)> Instances { get; } = [];

        public ViewportMeshInstance At(Vector3 position) =>
            Assert.Single(Instances, i => Vector3.Distance(i.Instance.Position, position) < 1e-3f).Instance;

        public MeshData MeshAt(Vector3 position) =>
            Assert.Single(Instances, i => Vector3.Distance(i.Instance.Position, position) < 1e-3f).Mesh;

        public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default)
        {
            foreach (var pose in poses)
                Instances.Add((mesh, pose));
            return default;
        }

        public string DeviceName => "Recording";
        public uint Width => 1280;
        public uint Height => 720;
        public ulong PresentedFrameCount => 0;
        public string MeshName => "Recording";
        public bool FrustumCullingEnabled { get; set; }
        public bool GpuInstancingEnabled { get; set; }
        public bool ShadowsEnabled { get; set; }
        public int ShadowCascadeCount { get; set; }
        public float ShadowDistance { get; set; }
        public int MsaaSampleCount { get; set; }
        public int ActiveMsaaSampleCount => 1;
        public bool PostProcessingEnabled { get; set; }
        public bool AmbientOcclusionEnabled { get; set; }
        public bool BloomEnabled { get; set; }
        public ViewportAtmosphere? Atmosphere { get; set; }
        public DirectionalLight Light { get; set; }
        public void SetBatchPreview(string name, Vector3 boundsMin, Vector3 boundsMax) { }
        public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
        public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) { }
        public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) { }
        public void SetMeshInstance(int index, ViewportMeshInstance instance) { }
        public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
        public void SetCamera(in Camera3D camera) { }
        public void ClearCustomCamera() { }
        public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveMeshBatch(MeshBatchHandle batch) => false;
        public SkinnedBatchHandle AddSkinnedMeshBatch(SkinnedMeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses, Vector3 boundsMin, Vector3 boundsMax,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => default;
        public void SetSkinnedMeshPalettes(SkinnedBatchHandle batch, ReadOnlySpan<Matrix4x4> palettes) { }
        public void SetSkinnedMeshInstance(SkinnedBatchHandle batch, int index, ViewportMeshInstance instance) { }
        public bool RemoveSkinnedMeshBatch(SkinnedBatchHandle batch) => false;
        public void SetUIFontAtlases(MsdfFontAtlasSet atlases) { }
        public void SetUIDrawList(UIDrawList? drawList) { }
        public void RenderFrame(uint width, uint height) { }
        public void Dispose() { }
    }
}
