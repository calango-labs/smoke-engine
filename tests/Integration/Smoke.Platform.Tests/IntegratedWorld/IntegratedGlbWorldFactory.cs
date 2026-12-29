using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Graphics.Abstractions;
using Smoke.Platform.Tests.GlbWorld;
using System.Numerics;

namespace Smoke.Platform.Tests.IntegratedWorld;

/// <summary>
/// Generates a self-contained, deterministic 3-region GLB world (region_a -> region_b -> region_c)
/// aligned to an 8 m NavMesh streaming tile grid with a dynamic obstacle corridor, western detour,
/// full-width seal slot, 3D elevation ramp, shared cross-region assets, and exclusive region assets.
/// </summary>
internal static class IntegratedGlbWorldFactory
{
    public const string RegionA = "region_a";
    public const string RegionB = "region_b";
    public const string RegionC = "region_c";

    public const string IdSpawn = "origin.spawn";
    public const string IdPortalAToB = "portal.a_to_b";
    public const string IdPortalBFromA = "portal.b_from_a";
    public const string IdPortalBToC = "portal.b_to_c";
    public const string IdPortalCFromB = "portal.c_from_b";
    public const string IdCorridorGate = "corridor.gate";
    public const string IdCorridorFullSeal = "corridor.full_seal";
    public const string IdCorridorRamp = "corridor.ramp";
    public const string IdSanctuaryGoal = "sanctuary.goal";
    public const string IdRegionASharedPillar = "region_a.shared_pillar";
    public const string IdRegionBSharedPillar = "region_b.shared_pillar";
    public const string IdRegionCExclusiveMonument = "sanctuary.exclusive_monument";

    public static readonly Vector2 TileGridOriginXZ = new(-16f, -48f);
    public const float ElevationUpperY = 2.4f;

    public sealed record GeneratedWorldPaths(
        string RootDirectory,
        string IndexGlbPath,
        string RegionAGlbPath,
        string RegionBGlbPath,
        string RegionCGlbPath);

    public static GeneratedWorldPaths WriteWorld(string outputDirectory, int seed = 1337)
    {
        Directory.CreateDirectory(outputDirectory);

        var regionAPath = Path.Combine(outputDirectory, "region_a.glb");
        var regionBPath = Path.Combine(outputDirectory, "region_b.glb");
        var regionCPath = Path.Combine(outputDirectory, "region_c.glb");
        var indexPath = Path.Combine(outputDirectory, "world_index.glb");

        GlbSceneWriter.Write(regionAPath, BuildRegionASpec());
        GlbSceneWriter.Write(regionBPath, BuildRegionBSpec());
        GlbSceneWriter.Write(regionCPath, BuildRegionCSpec());
        GlbSceneWriter.Write(indexPath, BuildWorldIndexSpec(seed));

        return new GeneratedWorldPaths(outputDirectory, indexPath, regionAPath, regionBPath, regionCPath);
    }

    private static GlbSceneSpec BuildWorldIndexSpec(int seed)
    {
        var nodes = new GlbSceneNodeSpec[]
        {
            new(
                Name: "WorldRoot",
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "world.root"),
                    ImportedExtraProperty.FromString("role", "world_index"),
                    ImportedExtraProperty.FromNumber("seed", seed),
                    ImportedExtraProperty.FromString("generator", nameof(IntegratedGlbWorldFactory)),
                    ImportedExtraProperty.FromNumber("generatorVersion", 1)
                ]),
            new(
                Name: "Region_A",
                ParentIndex: 0,
                Translation: Vector3.Zero,
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "region.a"),
                    ImportedExtraProperty.FromString("role", "region_ref"),
                    ImportedExtraProperty.FromString("regionId", RegionA),
                    ImportedExtraProperty.FromString("sourceFile", "region_a.glb"),
                    ImportedExtraProperty.FromVector3("boundsMin", new Vector3(-16f, -1f, 0f)),
                    ImportedExtraProperty.FromVector3("boundsMax", new Vector3(16f, 6f, 16f))
                ]),
            new(
                Name: "Region_B",
                ParentIndex: 0,
                Translation: Vector3.Zero,
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "region.b"),
                    ImportedExtraProperty.FromString("role", "region_ref"),
                    ImportedExtraProperty.FromString("regionId", RegionB),
                    ImportedExtraProperty.FromString("sourceFile", "region_b.glb"),
                    ImportedExtraProperty.FromVector3("boundsMin", new Vector3(-16f, -1f, -24f)),
                    ImportedExtraProperty.FromVector3("boundsMax", new Vector3(16f, 7f, 0f))
                ]),
            new(
                Name: "Region_C",
                ParentIndex: 0,
                Translation: Vector3.Zero,
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "region.c"),
                    ImportedExtraProperty.FromString("role", "region_ref"),
                    ImportedExtraProperty.FromString("regionId", RegionC),
                    ImportedExtraProperty.FromString("sourceFile", "region_c.glb"),
                    ImportedExtraProperty.FromVector3("boundsMin", new Vector3(-16f, 1.4f, -40f)),
                    ImportedExtraProperty.FromVector3("boundsMax", new Vector3(16f, 9f, -24f))
                ])
        };

        return new GlbSceneSpec("IntegratedWorldIndex", nodes, [], []);
    }

    private static GlbSceneSpec BuildRegionASpec()
    {
        var sharedPng = GlbReferenceWorldFactory.CreateTinyPng(8, 8, (175, 185, 195, 255), (125, 135, 150, 255));
        var images = new[] { new ImportedImage("SharedStone", ImportedImageFormat.Png, sharedPng) };
        var textures = new[] { new MeshTexture(0, default) };
        var materials = new[]
        {
            new MeshMaterial("OriginFloorMat", 0.70f, 0.72f, 0.76f, 1f, 0.05f, 0.85f) { BaseColorTextureIndex = 0 },
            new MeshMaterial("SharedPillarMat", 0.80f, 0.68f, 0.42f, 1f, 0.25f, 0.55f) { BaseColorTextureIndex = 0 }
        };

        var floorMesh = GlbReferenceWorldFactory.CreateBoxMesh("RegionAFloorMesh", new Vector3(20f, 1f, 16f), 0);
        var sharedPillarMesh = GlbReferenceWorldFactory.CreateSharedPillarMesh(materialIndex: 1);
        var meshes = new[] { floorMesh, sharedPillarMesh };

        var nodes = new GlbSceneNodeSpec[]
        {
            new(
                Name: "RegionAFloor",
                MeshIndex: 0,
                Translation: new Vector3(0f, -0.5f, 8f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "region_a.floor"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "OriginSpawn",
                Translation: new Vector3(0f, 0f, 12f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdSpawn),
                    ImportedExtraProperty.FromString("role", "spawn"),
                    ImportedExtraProperty.FromString("region", RegionA)
                ]),
            new(
                Name: "RegionASharedPillar",
                MeshIndex: 1,
                Translation: new Vector3(8.0f, 0f, 8.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdRegionASharedPillar),
                    ImportedExtraProperty.FromString("role", "prop"),
                    ImportedExtraProperty.FromBoolean("collision", false)
                ]),
            new(
                Name: "PortalAToB",
                Translation: new Vector3(0f, 0f, 0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdPortalAToB),
                    ImportedExtraProperty.FromString("role", "portal"),
                    ImportedExtraProperty.FromString("targetRegion", RegionB),
                    ImportedExtraProperty.FromString("targetPortal", IdPortalBFromA)
                ])
        };

        return new GlbSceneSpec("RegionAScene", nodes, meshes, materials, images, textures);
    }

    private static GlbSceneSpec BuildRegionBSpec()
    {
        var sharedPng = GlbReferenceWorldFactory.CreateTinyPng(8, 8, (175, 185, 195, 255), (125, 135, 150, 255));
        var images = new[] { new ImportedImage("SharedStone", ImportedImageFormat.Png, sharedPng) };
        var textures = new[] { new MeshTexture(0, default) };
        var materials = new[]
        {
            new MeshMaterial("CorridorFloorMat", 0.65f, 0.68f, 0.72f, 1f, 0.05f, 0.85f) { BaseColorTextureIndex = 0 },
            new MeshMaterial("SharedPillarMat", 0.80f, 0.68f, 0.42f, 1f, 0.25f, 0.55f) { BaseColorTextureIndex = 0 },
            new MeshMaterial("WallMat", 0.45f, 0.48f, 0.52f, 1f, 0.05f, 0.90f),
            new MeshMaterial("GateMat", 0.86f, 0.24f, 0.18f, 1f, 0.55f, 0.35f)
        };

        var lowerDeckMesh = GlbReferenceWorldFactory.CreateBoxMesh("RegionBLowerDeckMesh", new Vector3(20f, 1f, 12f), 0);
        var dividerWallMesh = GlbReferenceWorldFactory.CreateBoxMesh("DividerWallMesh", new Vector3(1.2f, 3.0f, 6.0f), 2);
        var eastWingWallMesh = GlbReferenceWorldFactory.CreateBoxMesh("EastWingWallMesh", new Vector3(6.4f, 3.0f, 1.2f), 2);
        var gateMesh = GlbReferenceWorldFactory.CreateBoxMesh("CorridorGateMesh", new Vector3(4.8f, 3.0f, 1.0f), 3);
        var fullSealMesh = GlbReferenceWorldFactory.CreateBoxMesh("CorridorFullSealMesh", new Vector3(20.0f, 3.0f, 1.2f), 3);
        var rampMesh = GlbReferenceWorldFactory.CreateRampMesh("CorridorRampMesh", width: 6.0f, length: 8.0f, height: ElevationUpperY, materialIndex: 0);
        var upperLandingMesh = GlbReferenceWorldFactory.CreateBoxMesh("RegionBUpperLandingMesh", new Vector3(20f, 0.6f, 4f), 0);
        var sharedPillarMesh = GlbReferenceWorldFactory.CreateSharedPillarMesh(materialIndex: 1);

        var meshes = new[]
        {
            lowerDeckMesh,
            dividerWallMesh,
            eastWingWallMesh,
            gateMesh,
            fullSealMesh,
            rampMesh,
            upperLandingMesh,
            sharedPillarMesh
        };

        var nodes = new GlbSceneNodeSpec[]
        {
            new(
                Name: "RegionBLowerDeck",
                MeshIndex: 0,
                Translation: new Vector3(0f, -0.5f, -6f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "region_b.lower_deck"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "CorridorDividerWall",
                MeshIndex: 1,
                Translation: new Vector3(-3.0f, 1.5f, -6.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "corridor.divider_wall"),
                    ImportedExtraProperty.FromString("role", "obstacle"),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "CorridorEastWall",
                MeshIndex: 1,
                Translation: new Vector3(3.0f, 1.5f, -6.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "corridor.east_wall"),
                    ImportedExtraProperty.FromString("role", "obstacle"),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "CorridorEastWingWall",
                MeshIndex: 2,
                Translation: new Vector3(6.8f, 1.5f, -6.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "corridor.east_wing_wall"),
                    ImportedExtraProperty.FromString("role", "obstacle"),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "CorridorDynamicGate",
                MeshIndex: 3,
                Translation: new Vector3(0f, 1.5f, -6.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdCorridorGate),
                    ImportedExtraProperty.FromString("role", "gate"),
                    ImportedExtraProperty.FromBoolean("collision", false),
                    ImportedExtraProperty.FromBoolean("dynamicGate", true)
                ]),
            new(
                Name: "CorridorFullSeal",
                MeshIndex: 4,
                Translation: new Vector3(0f, 1.5f, -10.8f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdCorridorFullSeal),
                    ImportedExtraProperty.FromString("role", "gate"),
                    ImportedExtraProperty.FromBoolean("collision", false),
                    ImportedExtraProperty.FromBoolean("fullSeal", true)
                ]),
            new(
                Name: "CorridorRamp",
                MeshIndex: 5,
                Translation: new Vector3(0f, 0f, -12.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdCorridorRamp),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true),
                    ImportedExtraProperty.FromBoolean("isRamp", true)
                ]),
            new(
                Name: "RegionBUpperLanding",
                MeshIndex: 6,
                Translation: new Vector3(0f, ElevationUpperY - 0.3f, -22.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "region_b.upper_landing"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "RegionBSharedPillar",
                MeshIndex: 7,
                Translation: new Vector3(-8.5f, 0f, -2.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdRegionBSharedPillar),
                    ImportedExtraProperty.FromString("role", "prop"),
                    ImportedExtraProperty.FromBoolean("collision", false)
                ]),
            new(
                Name: "PortalBFromA",
                Translation: new Vector3(0f, 0f, 0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdPortalBFromA),
                    ImportedExtraProperty.FromString("role", "portal"),
                    ImportedExtraProperty.FromString("targetRegion", RegionA),
                    ImportedExtraProperty.FromString("targetPortal", IdPortalAToB)
                ]),
            new(
                Name: "PortalBToC",
                Translation: new Vector3(0f, ElevationUpperY, -24.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdPortalBToC),
                    ImportedExtraProperty.FromString("role", "portal"),
                    ImportedExtraProperty.FromString("targetRegion", RegionC),
                    ImportedExtraProperty.FromString("targetPortal", IdPortalCFromB)
                ])
        };

        return new GlbSceneSpec("RegionBScene", nodes, meshes, materials, images, textures);
    }

    private static GlbSceneSpec BuildRegionCSpec()
    {
        var exclusivePng = GlbReferenceWorldFactory.CreateTinyPng(8, 8, (55, 115, 175, 255), (40, 88, 140, 255));
        var images = new[] { new ImportedImage("SanctuaryTile", ImportedImageFormat.Png, exclusivePng) };
        var textures = new[] { new MeshTexture(0, default) };
        var materials = new[]
        {
            new MeshMaterial("SanctuaryFloorMat", 0.55f, 0.65f, 0.78f, 1f, 0.10f, 0.65f) { BaseColorTextureIndex = 0 },
            new MeshMaterial("SanctuaryWallMat", 0.35f, 0.45f, 0.60f, 1f, 0.10f, 0.80f),
            new MeshMaterial("SanctuaryMonumentMat", 0.88f, 0.74f, 0.25f, 1f, 0.45f, 0.35f)
        };

        var floorMesh = GlbReferenceWorldFactory.CreateBoxMesh("RegionCFloorMesh", new Vector3(20f, 0.6f, 16f), 0);
        var baffleWallMesh = GlbReferenceWorldFactory.CreateBoxMesh("SanctuaryBaffleMesh", new Vector3(6.0f, 3.0f, 1.0f), 1);
        var exclusiveMonumentMesh = GlbReferenceWorldFactory.CreateBoxMesh("SanctuaryMonumentMesh", new Vector3(1.6f, 3.4f, 1.6f), 2);

        var meshes = new[] { floorMesh, baffleWallMesh, exclusiveMonumentMesh };

        var nodes = new GlbSceneNodeSpec[]
        {
            new(
                Name: "RegionCFloor",
                MeshIndex: 0,
                Translation: new Vector3(0f, ElevationUpperY - 0.3f, -32.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "region_c.floor"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "SanctuaryBaffleWall",
                MeshIndex: 1,
                Translation: new Vector3(-1.0f, ElevationUpperY + 1.5f, -29.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "sanctuary.baffle_wall"),
                    ImportedExtraProperty.FromString("role", "obstacle"),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "SanctuaryExclusiveMonument",
                MeshIndex: 2,
                Translation: new Vector3(-6.5f, ElevationUpperY + 1.7f, -36.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdRegionCExclusiveMonument),
                    ImportedExtraProperty.FromString("role", "prop"),
                    ImportedExtraProperty.FromBoolean("collision", false)
                ]),
            new(
                Name: "SanctuaryGoal",
                Translation: new Vector3(4.0f, ElevationUpperY, -34.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdSanctuaryGoal),
                    ImportedExtraProperty.FromString("role", "objective")
                ]),
            new(
                Name: "PortalCFromB",
                Translation: new Vector3(0f, ElevationUpperY, -24.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdPortalCFromB),
                    ImportedExtraProperty.FromString("role", "portal"),
                    ImportedExtraProperty.FromString("targetRegion", RegionB),
                    ImportedExtraProperty.FromString("targetPortal", IdPortalBToC)
                ])
        };

        return new GlbSceneSpec("RegionCScene", nodes, meshes, materials, images, textures);
    }
}
