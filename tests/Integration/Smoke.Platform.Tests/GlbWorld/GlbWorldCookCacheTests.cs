using Smoke.Assets;
using Smoke.Assets.Authoring.World;
using Smoke.Assets.Gltf;
using Smoke.Assets.World;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>Reuse of cooked GLB world outputs must never publish stale, damaged or nondeterministic files.</summary>
public sealed class GlbWorldCookCacheTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"smoke-cook-cache-{Guid.NewGuid():N}");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public GlbWorldCookCacheTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("emissive", """{"emissiveFactor":[0.5,0,0]}""", null)]
    [InlineData("alphaMask", """{"alphaMode":"MASK","alphaCutoff":0.25}""", null)]
    [InlineData("alphaCutoff", """{"alphaMode":"MASK","alphaCutoff":0.25}""", """{"alphaMode":"MASK"}""")]
    [InlineData("shaderPreset", """{"extras":{"smokeShader":"water"}}""", null)]
    [InlineData("foliageCard", """{"extras":{"smokeFoliageCard":true}}""", null)]
    [InlineData("name", """{"name":"renamed"}""", null)]
    public async Task MaterialOnlyChange_IncrementalCookMatchesCleanCook(string change, string materialJson, string? baseJson)
    {
        var asset = await AssertIncrementalMatchesClean(World(), baseJson is null ? null : PatchMaterial(baseJson),
            World(), PatchMaterial(materialJson));

        var material = asset.Mesh.Materials.Span[0];
        switch (change)
        {
            case "emissive":
                Assert.Equal(0.5f, material.EmissiveRed);
                break;
            case "alphaMask" or "alphaCutoff":
                Assert.Equal(MaterialAlphaMode.Mask, material.AlphaMode);
                Assert.Equal(0.25f, material.AlphaCutoff);
                break;
            case "shaderPreset":
                Assert.Equal(MaterialShaderPreset.Water, material.ShaderPreset);
                break;
            case "foliageCard":
                Assert.True(material.FoliageCard);
                break;
            case "name":
                Assert.Equal("renamed", material.Name);
                break;
        }
    }

    [Fact]
    public async Task SamplerOnlyChange_IncrementalCookMatchesCleanCook()
    {
        var world = World() with
        {
            Materials = [Material("x") with { BaseColorTextureIndex = 0 }],
            Images = [new ImportedImage("i", ImportedImageFormat.Png, Png)],
            Textures = [new MeshTexture(0, default)]
        };

        var asset = await AssertIncrementalMatchesClean(world, null, world,
            json => json["samplers"]![0]!["wrapS"] = 33071);

        Assert.Equal(TextureAddressMode.ClampToEdge, asset.Textures[0].Sampler.WrapU);
    }

    [Theory]
    [InlineData("normalTexture", "scale")]
    [InlineData("occlusionTexture", "strength")]
    public async Task TextureSlotChange_IncrementalCookMatchesCleanCook(string slot, string factor)
    {
        var world = World() with
        {
            Images = [new ImportedImage("i", ImportedImageFormat.Png, Png)],
            Textures = [new MeshTexture(0, default)]
        };
        Action<JsonNode> Slot(double value) => json =>
            json["materials"]![0]![slot] = new JsonObject { ["index"] = 0, [factor] = value };

        var asset = await AssertIncrementalMatchesClean(world, Slot(1), world, Slot(0.5));

        var material = asset.Mesh.Materials.Span[0];
        Assert.Equal(0.5f, slot == "normalTexture" ? material.NormalScale : material.OcclusionStrength);
    }

    [Fact]
    public async Task PrimitiveOnlyChange_IncrementalCookMatchesCleanCook()
    {
        static GlbSceneSpec Primitives(uint last) => new("w", [Node("a", 0)],
            [Mesh("m", new MeshPrimitive(0, 3, 0), new MeshPrimitive(3, 3, 1), new MeshPrimitive(6, 3, last))],
            [Material("x"), Material("y", 0.8f)]);

        var asset = await AssertIncrementalMatchesClean(Primitives(0), null, Primitives(1), null);

        Assert.Equal([0u, 1u, 1u], asset.Mesh.Primitives.ToArray().Select(p => p.MaterialIndex));
    }

    [Fact]
    public async Task CleanCook_MeshesDifferingOnlyInEmission_StaySeparate()
    {
        var world = new GlbSceneSpec("w", [Node("a", 0), Node("b", 1, 5f)],
            [Mesh("plain", Whole(0)), Mesh("glow", Whole(1))],
            [Material("x"), Material("x")]);

        var cook = await Cook("out", world,
            json => json["materials"]![1]!["emissiveFactor"] = new JsonArray(1, 0, 0));

        var count = cook.Result.WorldIndex!.SharedAssets.Length;
        Assert.True(count == 2, $"Expected 2 shared assets for materials differing in emission, got {count}.");
        Assert.Equal([0f, 1f], cook.Result.WorldIndex.SharedAssets
            .Select(a => Load(cook, a).Mesh.Materials.Span[0].EmissiveRed)
            .Order());
    }

    private static ImportedImage Image(string name, byte shade) =>
        new(name, ImportedImageFormat.Png, PngImageWriter.Encode([.. Enumerable.Range(0, 8 * 8 * 4).Select(i => i % 4 == 3 ? (byte)255 : (byte)(shade + i))], 8, 8));

    /// <summary>Two different meshes with one texture, and a third with another texture.</summary>
    private static GlbSceneSpec TexturedWorld(byte shade = 10) => new("w", [Node("a", 0), Node("b", 1, 5f), Node("c", 2, 10f)],
        [Mesh("a", Whole(0)), Mesh("b", new MeshPrimitive(0, 3, 0), new MeshPrimitive(3, 6, 0)), Mesh("c", Whole(1))],
        [Material("x") with { BaseColorTextureIndex = 0 }, Material("y") with { BaseColorTextureIndex = 1 }],
        [Image("shared", shade), Image("other", 90)],
        [new MeshTexture(0, default), new MeshTexture(1, default)]);

    private static string[] TextureFiles(CookRun cook) =>
        [.. System.IO.Directory.GetFiles(Path.Combine(cook.Directory, "textures")).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task SharedTexture_IsStoredOnceAndReused()
    {
        var first = await Cook("out", TexturedWorld());
        Assert.Equal(2, TextureFiles(first).Length);
        Assert.Equal(2, first.Result.WorldIndex!.SharedAssets.SelectMany(a => a.TextureHashes!).Distinct().Count());
        AssertAssetCounts(await Cook("out", TexturedWorld()), prepared: 0, reused: 3, "the same world");

        var textures = new Dictionary<string, RgbaTextureImage>();
        var models = first.Result.WorldIndex.SharedAssets
            .Select(a => StaticModelAsset.LoadCooked(Path.Combine(first.Directory, a.AssetRelativePath), textures))
            .ToDictionary(m => m.Mesh.Name);
        Assert.Equal(2, textures.Count);
        Assert.True(models["a"].Images[0].IsShared);
        Assert.Equal(models["a"].Images[0], models["b"].Images[0]);
        Assert.NotEqual(models["a"].Images[0], models["c"].Images[0]);

        var alone = Load(first, first.Result.WorldIndex.SharedAssets.Single(a => a.MeshName == "b"));
        Assert.True(alone.Images[0].Pixels.Span.SequenceEqual(models["b"].Images[0].Pixels.Span));
        await alone.WriteCookedAsync(Path.Combine(_root, "alone.smasset"), Token);
        Assert.True(StaticModelAsset.LoadCooked(Path.Combine(_root, "alone.smasset")).Images[0].Pixels.Span
            .SequenceEqual(alone.Images[0].Pixels.Span));
    }

    [Fact]
    public async Task SharedTextureChange_RebuildsOnlyItsModels()
    {
        var before = await Cook("out", TexturedWorld());
        var beforeIndex = before.Result.WorldIndex!;
        var edited = await Cook("out", TexturedWorld(shade: 20));
        AssertAssetCounts(edited, prepared: 2, reused: 1, "a changed texture");

        var clean = await Cook("clean", TexturedWorld(shade: 20));
        Assert.Equal(clean.Result.WorldIndex!.SharedAssets.Select(a => (a.AssetHash, a.ContentSha256, string.Join(' ', a.TextureHashes!))),
            edited.Result.WorldIndex!.SharedAssets.Select(a => (a.AssetHash, a.ContentSha256, string.Join(' ', a.TextureHashes!))));
        foreach (var file in TextureFiles(clean))
            AssertSameBytes(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(edited.Directory, "textures", Path.GetFileName(file))), file);

        // A game that still holds the previous index can finish loading it.
        Assert.All(beforeIndex.SharedAssets, a => Load(before, a));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DamagedSharedTexture_IsRejectedByTheGameAndRebuiltByTheCook(bool missing)
    {
        var cook = await Cook("out", TexturedWorld());
        var hash = cook.Result.WorldIndex!.SharedAssets.Single(a => a.MeshName == "a").TextureHashes![0];
        var path = Path.Combine(cook.Directory, CookedSharedAssetEntry.GetTextureRelativePath(hash));
        var original = File.ReadAllBytes(path);
        if (missing)
        {
            File.Delete(path);
            Assert.Contains(hash, (await Assert.ThrowsAsync<FileNotFoundException>(() => AuthoredWorld.LoadAsync(cook.Result.IndexPath!, Token))).Message);
        }
        else
        {
            File.WriteAllBytes(path, [.. original.AsSpan(0, original.Length - 1), (byte)~original[^1]]);
            Assert.Contains(hash, (await Assert.ThrowsAsync<InvalidDataException>(() => AuthoredWorld.LoadAsync(cook.Result.IndexPath!, Token))).Message);
        }

        // The first model that uses the texture restores it for the other one.
        AssertAssetCounts(await Cook("out", TexturedWorld()), prepared: 1, reused: 2, "a damaged texture");
        AssertSameBytes(original, File.ReadAllBytes(path), "rebuilt texture");
        await AuthoredWorld.LoadAsync(cook.Result.IndexPath!, Token);
    }

    [Fact]
    public async Task OptimizedWorld_KeepsItsTexturesShared()
    {
        var cook = await Cook("out", TexturedWorld());
        var candidate = Path.Combine(_root, "optimized");
        var report = await GlbWorldOptimizer.OptimizeCookedWorldAsync(cook.Result.IndexPath!, candidate, cancellationToken: Token);
        Assert.True(report.Accepted, report.DecisionReason);
        Assert.Equal(2, System.IO.Directory.GetFiles(Path.Combine(candidate, "textures")).Length);
        await AuthoredWorld.LoadAsync(report.CandidateIndexPath!, Token);
    }

    [Fact]
    public async Task LevelsOfDetail_AreCookedOnceAndFollowTheOption()
    {
        var sphere = PrimitiveMeshBuilder.CreateSphere(16, 12);
        var world = World() with
        {
            Meshes = [new GlbSceneMeshSpec("m", sphere.Vertices.ToArray(), sphere.Indices.ToArray(), sphere.Primitives.ToArray())]
        };
        var options = new WorldCookOptions { LodTriangleRatios = [0.5f, 0.2f] };

        var plain = await Cook("out", world);
        Assert.Null(Load(plain, plain.Result.WorldIndex!.SharedAssets[0]).Lod1Mesh);
        var first = await Cook("out", world, options: options);
        AssertAssetCounts(first, prepared: 1, reused: 0, "adding levels");
        AssertAssetCounts(await Cook("out", world, options: options), prepared: 0, reused: 1, "the same levels");
        var clean = await Cook("clean", world, options: options);
        AssertSameBytes(File.ReadAllBytes(AssetPath(clean)), File.ReadAllBytes(AssetPath(first)), "incremental versus clean");
        var model = Load(first, first.Result.WorldIndex!.SharedAssets[0]);
        Assert.True(model.Lod2Mesh!.Indices.Length < model.Lod1Mesh!.Indices.Length && model.Lod1Mesh.Indices.Length < model.Mesh.Indices.Length);
        AssertAssetCounts(await Cook("out", world, options: new WorldCookOptions { LodTriangleRatios = [0.5f] }), 1, 0, "other levels");

        var scene = new GameScene();
        (await AuthoredWorld.LoadAsync(clean.Result.IndexPath!, Token)).Populate(scene);
        var renderer = new RecordingViewportRenderer();
        scene.Initialize(renderer);
        Assert.Equal([model.Mesh.Indices.Length, model.Lod1Mesh.Indices.Length, model.Lod2Mesh.Indices.Length],
            renderer.Batches.Select(static batch => batch.Mesh.Indices.Length));

        await Assert.ThrowsAsync<ArgumentException>(() => Cook("out", world, options: new WorldCookOptions { LodTriangleRatios = [0.2f, 0.5f] }));
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("flippedByte")]
    [InlineData("empty")]
    public async Task DamagedSharedAsset_IsRebuilt(string damage)
    {
        var first = await Cook("out", World());
        var path = AssetPath(first);
        var original = File.ReadAllBytes(path);
        var damaged = damage switch
        {
            "truncated" => original[..(original.Length / 2)],
            "flippedByte" => [.. original],
            _ => []
        };
        if (damage == "flippedByte")
            damaged[damaged.Length / 2] ^= 0xFF;
        File.WriteAllBytes(path, damaged);

        var second = await Cook("out", World());

        AssertAssetCounts(second, prepared: 1, reused: 0, $"cook over a {damage} .smasset");
        // Byte equality relies on deterministic cooking.
        AssertSameBytes(original, File.ReadAllBytes(AssetPath(second)), $"rebuilt .smasset after {damage} damage");
        Load(second, Assert.Single(second.Result.WorldIndex!.SharedAssets));

        AssertAssetCounts(await Cook("out", World()), prepared: 0, reused: 1, "cook after the rebuild");
    }

    [Fact]
    public async Task DamagedRegionPayload_IsRebuilt()
    {
        var first = await Cook("out", World());
        var path = RegionPath(first);
        var original = File.ReadAllBytes(path);
        File.WriteAllText(path, "{");

        var second = await Cook("out", World());

        AssertRegionCounts(second, prepared: 1, reused: 0, "cook over a damaged .smregion.json");
        CookedWorldRegion.Load(RegionPath(second));
        AssertSameBytes(original, File.ReadAllBytes(RegionPath(second)), "rebuilt region payload");

        AssertRegionCounts(await Cook("out", World()), prepared: 0, reused: 1, "cook after the rebuild");
    }

    [Fact]
    public async Task MappingProfileChange_RewritesRegionPayload()
    {
        var world = World() with
        {
            Nodes =
            [
                Node("a", 0) with
                {
                    Extras = [ImportedExtraProperty.FromString("semanticId", "a"), ImportedExtraProperty.FromString("altId", "alt-a")]
                }
            ]
        };
        await Cook("out", world);

        var second = await Cook("out", world,
            options: new WorldCookOptions { MappingProfile = new GlbWorldMappingProfile(SemanticIdKey: "altId") });

        var region = CookedWorldRegion.Load(RegionPath(second));
        Assert.Equal(["alt-a"], region.Entities.Select(e => e.SemanticId));
    }

    [Fact]
    public async Task RepeatedCleanCooks_ProduceIdenticalFiles()
    {
        var first = await Cook("first", World());
        // Zip entry timestamps have a 2 s resolution.
        await Task.Delay(2100, Token);
        var second = await Cook("second", World());

        static string[] Files(string directory) => Directory
            .GetFiles(directory, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(directory, f))
            .Order(StringComparer.Ordinal)
            .ToArray();

        var files = Files(first.Directory);
        Assert.Equal(files, Files(second.Directory));
        foreach (var file in files)
        {
            AssertSameBytes(File.ReadAllBytes(Path.Combine(first.Directory, file)),
                File.ReadAllBytes(Path.Combine(second.Directory, file)), file);
        }
    }

    [Fact]
    public async Task MeshRename_KeepsSharedAssetReused()
    {
        var first = await Cook("out", World());

        var second = await Cook("out", World() with { Meshes = [Mesh("renamed", Whole(0))] });

        Assert.Equal(Assert.Single(first.Result.WorldIndex!.SharedAssets).AssetHash,
            Assert.Single(second.Result.WorldIndex!.SharedAssets).AssetHash);
        AssertAssetCounts(second, prepared: 0, reused: 1, "cook after renaming the mesh");
    }

    [Fact]
    public async Task UnchangedWorld_ReusesEverything()
    {
        await Cook("out", World());

        var second = await Cook("out", World());

        AssertAssetCounts(second, prepared: 0, reused: 1, "unchanged cook");
        AssertRegionCounts(second, prepared: 0, reused: 1, "unchanged cook");
    }

    [Fact]
    public async Task IndexWithoutContentHash_RebuildsAssetsOnce()
    {
        var first = await Cook("out", World());
        var index = JsonNode.Parse(File.ReadAllText(first.Result.IndexPath!))!;
        var entries = index.AsObject()
            .Single(p => p.Key.Equals("sharedAssets", StringComparison.OrdinalIgnoreCase)).Value!.AsArray();
        foreach (var entry in entries)
            entry!.AsObject().Remove("contentSha256");
        File.WriteAllText(first.Result.IndexPath!, index.ToJsonString());

        AssertAssetCounts(await Cook("out", World()), prepared: 1, reused: 0, "cook over an index without content hashes");
        AssertAssetCounts(await Cook("out", World()), prepared: 0, reused: 1, "cook after the rebuild");
    }

    [Fact]
    public async Task FailedReplacement_KeepsPublishedIndex()
    {
        var first = await Cook("out", World());
        var index = File.ReadAllBytes(first.Result.IndexPath!);
        var path = AssetPath(first);
        File.Delete(path);
        // A directory in the way makes the replacement fail on every platform.
        System.IO.Directory.CreateDirectory(path);

        var error = await Record.ExceptionAsync(() => Cook("out", World()));

        Assert.True(error is IOException or UnauthorizedAccessException, $"Unexpected outcome: {error}");
        AssertSameBytes(index, File.ReadAllBytes(first.Result.IndexPath!), "published index");
    }

    [Fact]
    public async Task OptimizedWorld_RecordsHashesOfItsOwnFiles()
    {
        var source = GlbReferenceWorldFactory.WriteReferenceWorld(Path.Combine(_root, "reference"));
        var cook = await GlbWorldPipeline.CookWorldAsync(source.IndexGlbPath, Path.Combine(_root, "out"), cancellationToken: Token);
        var directory = Path.Combine(_root, "optimized");

        var report = await GlbWorldOptimizer.OptimizeCookedWorldAsync(cook.IndexPath!, directory, cancellationToken: Token);

        Assert.True(report.Accepted, report.DecisionReason);
        Assert.Contains(report.Attempts, a => a.Applied);
        Assert.All(CookedWorldIndex.Load(report.CandidateIndexPath!).SharedAssets, asset => Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(directory, asset.AssetRelativePath)))),
            asset.ContentSha256));
    }

    private sealed record CookRun(WorldCookResult Result, string Directory);

    private static MeshMaterial Material(string name, float red = 0.3f) => new(name, red, 0.3f, 0.3f, 1f, 0f, 0.9f);

    private static MeshPrimitive Whole(uint material) => new(0, 9, material);

    private static GlbSceneMeshSpec Mesh(string name, params MeshPrimitive[] primitives) => new(name,
        [
            new MeshVertex(-1f, 0f, 1f, 1, 1, 1, 0, 1, 0, 0, 0),
            new MeshVertex(1f, 0f, 1f, 1, 1, 1, 0, 1, 0, 1, 0),
            new MeshVertex(1f, 0f, -1f, 1, 1, 1, 0, 1, 0, 1, 1),
            new MeshVertex(-1f, 0f, -1f, 1, 1, 1, 0, 1, 0, 0, 1)
        ],
        // Three triangles so a test can split the mesh into three primitives.
        [0, 1, 2, 0, 2, 3, 0, 1, 2],
        primitives);

    private static GlbSceneNodeSpec Node(string id, int mesh, float x = 0f) =>
        new(id, null, mesh, new Vector3(x, 0f, 0f), Extras: [ImportedExtraProperty.FromString("semanticId", id)]);

    private static GlbSceneSpec World() => new("w", [Node("a", 0)], [Mesh("m", Whole(0))], [Material("x")]);

    private static Action<JsonNode> PatchMaterial(string materialJson) => json =>
    {
        foreach (var (key, value) in JsonNode.Parse(materialJson)!.AsObject())
            json["materials"]![0]![key] = value!.DeepClone();
    };

    // GlbSceneWriter does not write emission, alpha modes, material extras or extra texture slots.
    private static byte[] Patch(byte[] glb, Action<JsonNode> patch)
    {
        var jsonLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12));
        var json = JsonNode.Parse(glb.AsSpan(20, jsonLength))!;
        patch(json);
        var text = json.ToJsonString();
        text = text.PadRight(text.Length + (4 - Encoding.UTF8.GetByteCount(text) % 4) % 4);
        var bytes = Encoding.UTF8.GetBytes(text);
        byte[] patched = [.. glb.AsSpan(0, 20), .. bytes, .. glb.AsSpan(20 + jsonLength)];
        BinaryPrimitives.WriteUInt32LittleEndian(patched.AsSpan(8), (uint)patched.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(patched.AsSpan(12), (uint)bytes.Length);
        return patched;
    }

    private async Task<CookRun> Cook(string output, GlbSceneSpec spec, Action<JsonNode>? patch = null,
        WorldCookOptions? options = null)
    {
        var source = Path.Combine(_root, "src", "w.glb");
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        var glb = GlbSceneWriter.Encode(spec);
        File.WriteAllBytes(source, patch is null ? glb : Patch(glb, patch));
        var directory = Path.Combine(_root, output);
        var result = await GlbWorldPipeline.CookWorldAsync(source, directory, options, Token);
        Assert.True(result.Published, string.Join(Environment.NewLine, result.ValidationReport.Findings.Select(f => f.Message)));
        return new CookRun(result, directory);
    }

    private async Task<StaticModelAsset> AssertIncrementalMatchesClean(GlbSceneSpec before, Action<JsonNode>? beforePatch,
        GlbSceneSpec after, Action<JsonNode>? afterPatch)
    {
        await Cook("out", before, beforePatch);
        var incremental = await Cook("out", after, afterPatch);
        var clean = await Cook("clean", after, afterPatch);

        var prepared = incremental.Result.PreparedAssets;
        Assert.True(prepared == 1,
            $"Incremental cook of the changed source prepared {prepared} assets and reused {incremental.Result.ReusedAssets}; expected 1 prepared.");
        var entry = Assert.Single(incremental.Result.WorldIndex!.SharedAssets);
        Assert.Equal(Assert.Single(clean.Result.WorldIndex!.SharedAssets).AssetRelativePath, entry.AssetRelativePath);
        AssertSameBytes(File.ReadAllBytes(AssetPath(clean)), File.ReadAllBytes(AssetPath(incremental)),
            "incremental .smasset versus clean .smasset");
        return Load(incremental, entry);
    }

    private static string AssetPath(CookRun cook) =>
        Path.Combine(cook.Directory, Assert.Single(cook.Result.WorldIndex!.SharedAssets).AssetRelativePath);

    private static string RegionPath(CookRun cook) =>
        Path.Combine(cook.Directory, Assert.Single(cook.Result.WorldIndex!.Regions).PayloadRelativePath);

    private static StaticModelAsset Load(CookRun cook, CookedSharedAssetEntry entry) =>
        StaticModelAsset.LoadCooked(Path.Combine(cook.Directory, entry.AssetRelativePath));

    private static void AssertSameBytes(byte[] expected, byte[] actual, string what) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual),
            $"Bytes differ for {what}: expected {expected.Length} bytes, got {actual.Length}, " +
            $"first difference at offset {expected.AsSpan().CommonPrefixLength(actual)}.");

    private static void AssertAssetCounts(CookRun cook, int prepared, int reused, string step) =>
        Assert.True(cook.Result.PreparedAssets == prepared && cook.Result.ReusedAssets == reused,
            $"Assets on {step}: expected {prepared} prepared and {reused} reused, " +
            $"got {cook.Result.PreparedAssets} and {cook.Result.ReusedAssets}.");

    private static void AssertRegionCounts(CookRun cook, int prepared, int reused, string step) =>
        Assert.True(cook.Result.PreparedRegions == prepared && cook.Result.ReusedRegions == reused,
            $"Regions on {step}: expected {prepared} prepared and {reused} reused, " +
            $"got {cook.Result.PreparedRegions} and {cook.Result.ReusedRegions}.");
}
