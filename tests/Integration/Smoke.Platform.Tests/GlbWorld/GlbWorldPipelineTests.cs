using Smoke.Assets;
using Smoke.Assets.Authoring.World;
using Smoke.Assets.Gltf;
using Smoke.Assets.World;
using Smoke.Graphics.Abstractions;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>
/// Stage 2 proofs: faithful GLB world import, structured validation (positive + controlled negative variants),
/// incremental cooking, shared-asset deduplication, atomic rollback safety, isolated cooked-only runtime load,
/// semantic diff independent of node order, and custom consumer mapping profiles.
/// </summary>
public sealed class GlbWorldPipelineTests
{
    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"smoke-stage2-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task FullWorldCook_LoadsIsolatedFromCookedOutputWithoutSourceGlbsAndDeduplicatesSharedAssets()
    {
        var token = TestContext.Current.CancellationToken;
        var root = CreateTempDir("isolated");
        var srcDir = Path.Combine(root, "src");
        var outDir = Path.Combine(root, "cooked");
        try
        {
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(srcDir);
            var cook = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, outDir, cancellationToken: token);

            Assert.True(cook.Published);
            Assert.NotNull(cook.IndexPath);
            Assert.NotNull(cook.WorldIndex);
            Assert.False(cook.ValidationReport.HasErrors);
            Assert.Equal(3, cook.PreparedRegions);
            Assert.Equal(0, cook.ReusedRegions);
            Assert.True(cook.ValidationReport.GlobalStats.SharedAssetDeduplicatedBytes > 0);

            // Delete the entire source GLB directory to prove cooked output is 100% self-contained!
            Directory.Delete(srcDir, recursive: true);
            Assert.False(Directory.Exists(srcDir));

            // Runtime consumer reads ONLY CookedWorldIndex + CookedWorldRegion + StaticModelAsset.LoadCooked
            var index = CookedWorldIndex.Load(cook.IndexPath!);
            Assert.Equal(3, index.Regions.Length);

            var courtyardEntry = index.FindRegion(GlbReferenceWorldFactory.RegionCourtyard);
            var rampwayEntry = index.FindRegion(GlbReferenceWorldFactory.RegionRampway);
            var galleryEntry = index.FindRegion(GlbReferenceWorldFactory.RegionGallery);
            Assert.NotNull(courtyardEntry);
            Assert.NotNull(rampwayEntry);
            Assert.NotNull(galleryEntry);

            var courtyard = CookedWorldRegion.Load(index.ResolveSafePath(outDir, courtyardEntry!.PayloadRelativePath));
            var rampway = CookedWorldRegion.Load(index.ResolveSafePath(outDir, rampwayEntry!.PayloadRelativePath));
            var gallery = CookedWorldRegion.Load(index.ResolveSafePath(outDir, galleryEntry!.PayloadRelativePath));

            // Verify 3-level hierarchy, empty pivot, shared mesh instances, and shared asset across Courtyard & Rampway
            var pillarA = courtyard.FindBySemanticId(GlbReferenceWorldFactory.IdPillarA);
            var pillarB = courtyard.FindBySemanticId(GlbReferenceWorldFactory.IdPillarB);
            var rampPillar = rampway.FindBySemanticId("rampway.pillar_shared");
            Assert.NotNull(pillarA);
            Assert.NotNull(pillarB);
            Assert.NotNull(rampPillar);
            Assert.Equal(pillarA!.AssetHash, pillarB!.AssetHash);
            Assert.Equal(pillarA.AssetHash, rampPillar!.AssetHash);

            // Verify parent hierarchy preserved (RigRoot -> RigPivot -> PillarInstanceA)
            Assert.NotNull(pillarA.ParentIndex);
            var pivot = courtyard.Entities[pillarA.ParentIndex!.Value];
            Assert.Equal("courtyard.rig_pivot", pivot.SemanticId);
            Assert.NotNull(pivot.ParentIndex);
            var rigRoot = courtyard.Entities[pivot.ParentIndex!.Value];
            Assert.Equal("courtyard.rig_root", rigRoot.SemanticId);

            // Load the shared cooked StaticModelAsset without GLB importer
            var sharedEntry = index.FindSharedAsset(pillarA.AssetHash!);
            Assert.NotNull(sharedEntry);
            var loadedModel = StaticModelAsset.LoadCooked(index.ResolveSafePath(outDir, sharedEntry!.AssetRelativePath));
            Assert.True(loadedModel.Mesh.Vertices.Length > 0);
            Assert.True(loadedModel.Images.Length > 0);

            // Verify semantic objective and door in Gallery
            var exit = gallery.FindBySemanticId(GlbReferenceWorldFactory.IdGalleryExit);
            Assert.NotNull(exit);
            Assert.Equal("objective", exit!.Role);
            Assert.InRange(exit.WorldPosition.Y, 2.99f, 3.01f);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task IncrementalCook_ReusesWarmCacheAndInvalidatesOnlyModifiedRegionOrOptions()
    {
        var token = TestContext.Current.CancellationToken;
        var root = CreateTempDir("incremental");
        var srcDir = Path.Combine(root, "src");
        var outDir = Path.Combine(root, "cooked");
        try
        {
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(srcDir);

            // 1. Cold cook
            var cold = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, outDir, cancellationToken: token);
            Assert.True(cold.Published);
            Assert.Equal(3, cold.PreparedRegions);
            Assert.Equal(0, cold.ReusedRegions);

            // 2. Warm cook (unchanged)
            var warm = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, outDir, cancellationToken: token);
            Assert.True(warm.Published);
            Assert.Equal(0, warm.PreparedRegions);
            Assert.Equal(3, warm.ReusedRegions);
            Assert.Equal(0, warm.PreparedAssets);
            Assert.True(warm.ReusedAssets > 0);
            Assert.Equal(cold.WorldIndex!.WorldHash, warm.WorldIndex!.WorldHash);

            // 3. Localized edit to rampway only (move rampway.barrier)
            GlbReferenceWorldFactory.WriteReferenceWorld(srcDir, new GlbReferenceWorldFactory.WorldGenerationOptions(BlockRampwayBarrier: true));
            var localized = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, outDir, cancellationToken: token);
            Assert.True(localized.Published);
            Assert.Equal(1, localized.PreparedRegions);
            Assert.Equal(2, localized.ReusedRegions);
            Assert.Equal(0, localized.PreparedAssets); // Same mesh geometry, only node transform moved!

            // 4. Options change invalidates and rebuilds
            var optionsChanged = await GlbWorldPipeline.CookWorldAsync(
                paths.IndexGlbPath, outDir, new WorldCookOptions { CompressTextures = true }, cancellationToken: token);
            Assert.True(optionsChanged.Published);
            Assert.Equal(3, optionsChanged.PreparedRegions);
            Assert.NotEqual(localized.WorldIndex!.OptionsHash, optionsChanged.WorldIndex!.OptionsHash);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AtomicPublish_FailureBeforeCommitOrInvalidContentNeverOverwritesLastValidWorld()
    {
        var token = TestContext.Current.CancellationToken;
        var root = CreateTempDir("atomic");
        var srcDir = Path.Combine(root, "src");
        var outDir = Path.Combine(root, "cooked");
        try
        {
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(srcDir);
            var valid = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, outDir, cancellationToken: token);
            Assert.True(valid.Published);
            var validHash = valid.WorldIndex!.WorldHash;

            // 1. Deliberate failure right before commit
            GlbReferenceWorldFactory.WriteReferenceWorld(srcDir, new GlbReferenceWorldFactory.WorldGenerationOptions(BlockRampwayBarrier: true));
            await Assert.ThrowsAsync<IOException>(() => GlbWorldPipeline.CookWorldAsync(
                paths.IndexGlbPath,
                outDir,
                new WorldCookOptions { BeforeCommitAsync = (_, _) => throw new IOException("Simulated power loss before commit") },
                cancellationToken: token));

            var stillValidAfterCrash = CookedWorldIndex.Load(valid.IndexPath!);
            Assert.Equal(validHash, stillValidAfterCrash.WorldHash);

            // 2. Invalid content (spawn inside obstacle) fails validation and does not overwrite valid index
            GlbReferenceWorldFactory.WriteReferenceWorld(srcDir, new GlbReferenceWorldFactory.WorldGenerationOptions(SpawnInsideObstacle: true));
            var invalidCook = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, outDir, cancellationToken: token);
            Assert.False(invalidCook.Published);
            Assert.True(invalidCook.ValidationReport.HasErrors);
            Assert.Contains(invalidCook.ValidationReport.Findings, f => f.Code == "SPAWN_INSIDE_OBSTACLE");

            var stillValidAfterInvalid = CookedWorldIndex.Load(valid.IndexPath!);
            Assert.Equal(validHash, stillValidAfterInvalid.WorldHash);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SemanticDiff_IgnoresCosmeticRenamesAndReorderingAndPinpointsSingleMovedEntity()
    {
        var token = TestContext.Current.CancellationToken;
        var root = CreateTempDir("diff");
        try
        {
            var v1Src = Path.Combine(root, "v1_src");
            var v1CosmeticSrc = Path.Combine(root, "v1_cosmetic_src");
            var v2Src = Path.Combine(root, "v2_src");
            var v1Out = Path.Combine(root, "v1_out");
            var v1CosmeticOut = Path.Combine(root, "v1_cosmetic_out");
            var v2Out = Path.Combine(root, "v2_out");

            var p1 = GlbReferenceWorldFactory.WriteReferenceWorld(v1Src);
            var p1c = GlbReferenceWorldFactory.WriteReferenceWorld(v1CosmeticSrc,
                new GlbReferenceWorldFactory.WorldGenerationOptions(CosmeticReorderAndRename: true));
            var p2 = GlbReferenceWorldFactory.WriteReferenceWorld(v2Src,
                new GlbReferenceWorldFactory.WorldGenerationOptions(BlockRampwayBarrier: true));

            var c1 = await GlbWorldPipeline.CookWorldAsync(p1.IndexGlbPath, v1Out, cancellationToken: token);
            var c1c = await GlbWorldPipeline.CookWorldAsync(p1c.IndexGlbPath, v1CosmeticOut, cancellationToken: token);
            var c2 = await GlbWorldPipeline.CookWorldAsync(p2.IndexGlbPath, v2Out, cancellationToken: token);

            // Cosmetic rename + node reorder produces ZERO semantic changes
            var cosmeticDiff = GlbWorldPipeline.DiffCookedWorlds(c1.IndexPath!, c1c.IndexPath!);
            Assert.False(cosmeticDiff.HasSemanticChanges);
            Assert.Empty(cosmeticDiff.Changes);

            // Moving rampway.barrier produces exactly 1 modified entity with transform + collision
            var v1ToV2 = GlbWorldPipeline.DiffCookedWorlds(c1.IndexPath!, c2.IndexPath!);
            Assert.True(v1ToV2.HasSemanticChanges);
            Assert.Single(v1ToV2.Changes);
            Assert.Equal(GlbReferenceWorldFactory.IdRampBarrier, v1ToV2.Changes[0].SemanticId);
            Assert.Contains("transform", v1ToV2.Changes[0].ChangedFields);
            Assert.Contains("collision", v1ToV2.Changes[0].ChangedFields);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NegativeValidationVariants_ReportExactDiagnosticCodesAndTruncateDeterministically()
    {
        var token = TestContext.Current.CancellationToken;
        var root = CreateTempDir("negatives");
        try
        {
            // 1. Truncated GLB
            var truncatedPath = Path.Combine(root, "truncated.glb");
            File.WriteAllBytes(truncatedPath, [0x67, 0x6C, 0x54, 0x46, 2, 0, 0, 0]);
            var truncReport = GlbWorldPipeline.InspectAndValidate(truncatedPath, cancellationToken: token);
            Assert.True(truncReport.HasErrors);
            Assert.Contains(truncReport.Findings, f => f.Code == "GLB_TRUNCATED_HEADER");

            // 2. Zero scale + Reflected scale + Sheared collider + Duplicate semantic ID
            var boxMesh = GlbReferenceWorldFactory.CreateBoxMesh("Box", Vector3.One, 0);
            var mat = new MeshMaterial("Mat", 0.5f, 0.5f, 0.5f, 1f, 0f, 0.8f);

            var zeroScalePath = Path.Combine(root, "zero_scale.glb");
            GlbSceneWriter.Write(zeroScalePath, new GlbSceneSpec("ZeroScale",
                [new("ZeroNode", MeshIndex: 0, Scale: new Vector3(1f, 0f, 1f),
                    Extras: [ImportedExtraProperty.FromString("semanticId", "z.1")])],
                [boxMesh], [mat]));
            var zeroReport = GlbWorldPipeline.InspectAndValidate(zeroScalePath, cancellationToken: token);
            Assert.Contains(zeroReport.Findings, f => f.Code == "TRANSFORM_ZERO_SCALE");

            var reflectedPath = Path.Combine(root, "reflected.glb");
            GlbSceneWriter.Write(reflectedPath, new GlbSceneSpec("Reflected",
                [new("MirrorNode", MeshIndex: 0, Scale: new Vector3(-1f, 1f, 1f),
                    Extras: [ImportedExtraProperty.FromString("semanticId", "m.1")])],
                [boxMesh], [mat]));
            var reflectedReport = GlbWorldPipeline.InspectAndValidate(reflectedPath, cancellationToken: token);
            Assert.Contains(reflectedReport.Findings, f => f.Code == "TRANSFORM_REFLECTED_SCALE");

            // Non-uniform parent scale + rotated child = sheared world matrix on collider
            var shearedPath = Path.Combine(root, "sheared.glb");
            GlbSceneWriter.Write(shearedPath, new GlbSceneSpec("Sheared",
                [
                    new("ParentNonUniform", Scale: new Vector3(2f, 1f, 1f),
                        Extras: [ImportedExtraProperty.FromString("semanticId", "s.parent")]),
                    new("ChildRotatedCollider", ParentIndex: 0, MeshIndex: 0,
                        Rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f),
                        Extras:
                        [
                            ImportedExtraProperty.FromString("semanticId", "s.child"),
                            ImportedExtraProperty.FromBoolean("collision", true)
                        ])
                ],
                [boxMesh], [mat]));
            var shearedReport = GlbWorldPipeline.InspectAndValidate(shearedPath, cancellationToken: token);
            Assert.Contains(shearedReport.Findings, f => f.Code == "COLLIDER_SHEARED_TRANSFORM");

            // Duplicate semantic ID + MaxFindings truncation
            var dupPath = Path.Combine(root, "duplicate_id.glb");
            GlbSceneWriter.Write(dupPath, new GlbSceneSpec("DupIds",
                [
                    new("A", MeshIndex: 0, Extras: [ImportedExtraProperty.FromString("semanticId", "dup.id")]),
                    new("B", MeshIndex: 0, Extras: [ImportedExtraProperty.FromString("semanticId", "dup.id")]),
                    new("C", MeshIndex: 0)
                ],
                [boxMesh], [mat]));
            var dupReport = GlbWorldPipeline.InspectAndValidate(dupPath,
                new WorldCookOptions { RequireSemanticIds = true, MaxFindings = 1 }, cancellationToken: token);
            Assert.True(dupReport.HasErrors);
            Assert.True(dupReport.Truncated);
            Assert.Single(dupReport.Findings);
            Assert.True(dupReport.TotalFindingsBeforeTruncation >= 2);

            // Unsafe path traversal in world index
            var unsafeIdxPath = Path.Combine(root, "unsafe_index.glb");
            GlbSceneWriter.Write(unsafeIdxPath, new GlbSceneSpec("UnsafeIndex",
                [
                    new("RegionEscape", Extras:
                    [
                        ImportedExtraProperty.FromString("role", "region_ref"),
                        ImportedExtraProperty.FromString("regionId", "escape"),
                        ImportedExtraProperty.FromString("sourceFile", "../outside.glb")
                    ])
                ], [], []));
            var unsafeReport = GlbWorldPipeline.InspectAndValidate(unsafeIdxPath, cancellationToken: token);
            Assert.Contains(unsafeReport.Findings, f => f.Code == "WORLD_UNSAFE_REGION_PATH");

            // Explicit refusal of unsupported future CookedWorldIndex version
            var badVersionPath = Path.Combine(root, "future.smworld.json");
            File.WriteAllText(badVersionPath, """{"version":99,"worldId":"x","worldHash":"y","optionsHash":"z","generator":"t","regions":[],"sharedAssets":[]}""");
            Assert.Throws<InvalidDataException>(() => CookedWorldIndex.Load(badVersionPath));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CustomMappingProfile_SupportsSecondConsumerWithDifferentExtraKeys()
    {
        var token = TestContext.Current.CancellationToken;
        var root = CreateTempDir("custom_map");
        var srcDir = Path.Combine(root, "src");
        var outDir = Path.Combine(root, "cooked");
        Directory.CreateDirectory(srcDir);
        try
        {
            var glbPath = Path.Combine(srcDir, "custom_game.glb");
            var boxMesh = GlbReferenceWorldFactory.CreateBoxMesh("Floor", new Vector3(10, 1, 10), 0);
            var mat = new MeshMaterial("Stone", 0.5f, 0.5f, 0.5f, 1f, 0f, 0.8f);
            GlbSceneWriter.Write(glbPath, new GlbSceneSpec("CustomGame",
                [
                    new("Floor", MeshIndex: 0, Extras:
                    [
                        ImportedExtraProperty.FromString("uid", "alt.floor"),
                        ImportedExtraProperty.FromString("kind", "surface"),
                        ImportedExtraProperty.FromBoolean("walkable", true),
                        ImportedExtraProperty.FromBoolean("solid", true)
                    ]),
                    new("Beacon", Translation: new Vector3(0, 1, -3), Extras:
                    [
                        ImportedExtraProperty.FromString("uid", "alt.beacon"),
                        ImportedExtraProperty.FromString("kind", "goal"),
                        ImportedExtraProperty.FromString("verb", "collect")
                    ])
                ],
                [boxMesh], [mat]));

            var customProfile = new GlbWorldMappingProfile(
                SemanticIdKey: "uid",
                RoleKey: "kind",
                InteractionKey: "verb",
                WalkableKey: "walkable",
                CollisionKey: "solid");

            var cook = await GlbWorldPipeline.CookWorldAsync(
                glbPath, outDir, new WorldCookOptions { MappingProfile = customProfile, RequireSemanticIds = true }, cancellationToken: token);

            Assert.True(cook.Published);
            var region = CookedWorldRegion.Load(cook.WorldIndex!.ResolveSafePath(outDir, cook.WorldIndex.Regions[0].PayloadRelativePath));
            var beacon = region.FindBySemanticId("alt.beacon");
            Assert.NotNull(beacon);
            Assert.Equal("goal", beacon!.Role);
            Assert.Equal("collect", beacon.Interaction);
            var floor = region.FindBySemanticId("alt.floor");
            Assert.True(floor!.IsWalkable);
            Assert.True(floor.HasCollision);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void InspectAndValidate_EmbeddedJpegImage_ReportsUnsupportedDiagnosticInsteadOfThrowing(int imageCount)
    {
        var root = CreateTempDir("jpeg-diag");
        try
        {
            var glbPath = Path.Combine(root, "jpeg_scene.glb");
            var vertices = new MeshVertex[]
            {
                new(0, 0, 0, 0, 0, 1, 0, 0, 1, 1, 1),
                new(1, 0, 0, 0, 0, 1, 1, 0, 1, 1, 1),
                new(0, 1, 0, 0, 0, 1, 0, 1, 1, 1, 1)
            };
            var mat = new MeshMaterial("JpegMat", 1, 1, 1, 1, 0, 0.5f) { BaseColorTextureIndex = 0 };
            var mesh = new MeshData("Tri", vertices, [0u, 1u, 2u], [new MeshPrimitive(0u, 3u, 0u)], [mat]);
            var fakeJpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01 };
            var images = Enumerable.Range(0, imageCount)
                .Select(i => new ImportedImage($"img_{i}", ImportedImageFormat.Jpeg, fakeJpeg))
                .ToArray();
            var textures = Enumerable.Range(0, imageCount)
                .Select(i => new MeshTexture(i, default))
                .ToArray();
            GlbWriter.Write(glbPath, mesh, images, textures);

            var report = GlbWorldPipeline.InspectAndValidate(glbPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(report.HasErrors);
            Assert.Contains(report.Findings, d => d.Code == "GLB_UNSUPPORTED_FEATURE" && d.Field == "images");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
