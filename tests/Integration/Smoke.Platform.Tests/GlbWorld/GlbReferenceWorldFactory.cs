using Smoke.Assets;
using Smoke.Assets.Gltf;
using Smoke.Graphics.Abstractions;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>
/// Generates real, self-contained glTF 2.0 (.glb) files for the synthetic 3-region reference world
/// (courtyard, rampway, gallery) plus a world index GLB, without requiring Blender.
/// </summary>
internal static class GlbReferenceWorldFactory
{
    public const string RegionCourtyard = "courtyard";
    public const string RegionRampway = "rampway";
    public const string RegionGallery = "gallery";

    public const string IdSpawn = "courtyard.spawn";
    public const string IdGate = "courtyard.gate";
    public const string IdConsole = "courtyard.console";
    public const string IdHazard = "courtyard.hazard";
    public const string IdPillarA = "courtyard.pillar_a";
    public const string IdPillarB = "courtyard.pillar_b";
    public const string IdDomeStatue = "courtyard.dome_statue";
    public const string IdRampBarrier = "rampway.barrier";
    public const string IdRampLowerGoalCheck = "rampway.under_goal";
    public const string IdRampUpperGoal = "rampway.upper_landing";
    public const string IdGalleryDoor = "gallery.door";
    public const string IdGalleryTerminal = "gallery.terminal";
    public const string IdGalleryExit = "gallery.exit";

    public sealed record GeneratedWorldPaths(
        string RootDirectory,
        string IndexGlbPath,
        string CourtyardGlbPath,
        string RampwayGlbPath,
        string GalleryGlbPath);

    public sealed record WorldGenerationOptions(
        int Seed = 1337,
        bool BlockRampwayBarrier = false,
        bool SpawnInsideObstacle = false,
        bool CosmeticReorderAndRename = false,
        bool IncludeOptimizationRedundancy = true);

    public static GeneratedWorldPaths WriteReferenceWorld(string outputDirectory, WorldGenerationOptions? options = null)
    {
        options ??= new WorldGenerationOptions();
        Directory.CreateDirectory(outputDirectory);

        var courtyardPath = Path.Combine(outputDirectory, "courtyard.glb");
        var rampwayPath = Path.Combine(outputDirectory, "rampway.glb");
        var galleryPath = Path.Combine(outputDirectory, "gallery.glb");
        var indexPath = Path.Combine(outputDirectory, "world_index.glb");

        GlbSceneWriter.Write(courtyardPath, BuildCourtyardSpec(options));
        GlbSceneWriter.Write(rampwayPath, BuildRampwaySpec(options));
        GlbSceneWriter.Write(galleryPath, BuildGallerySpec(options));
        GlbSceneWriter.Write(indexPath, BuildWorldIndexSpec(options));

        return new GeneratedWorldPaths(outputDirectory, indexPath, courtyardPath, rampwayPath, galleryPath);
    }

    public static byte[] BuildSingleRegionCourtyardGlb(WorldGenerationOptions? options = null) =>
        GlbSceneWriter.Encode(BuildCourtyardSpec(options ?? new WorldGenerationOptions()));

    public static byte[] BuildRampwayGlb(WorldGenerationOptions? options = null) =>
        GlbSceneWriter.Encode(BuildRampwaySpec(options ?? new WorldGenerationOptions()));

    private static GlbSceneSpec BuildWorldIndexSpec(WorldGenerationOptions options)
    {
        var nodes = new GlbSceneNodeSpec[]
        {
            new(
                Name: "WorldRoot",
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "world.root"),
                    ImportedExtraProperty.FromString("role", "world_index"),
                    ImportedExtraProperty.FromNumber("seed", options.Seed),
                    ImportedExtraProperty.FromString("generator", "GlbReferenceWorldFactory"),
                    ImportedExtraProperty.FromNumber("generatorVersion", 1)
                ]),
            new(
                Name: "Region_Courtyard",
                ParentIndex: 0,
                Translation: new Vector3(0f, 0f, 0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "region.courtyard"),
                    ImportedExtraProperty.FromString("role", "region_ref"),
                    ImportedExtraProperty.FromString("regionId", RegionCourtyard),
                    ImportedExtraProperty.FromString("sourceFile", "courtyard.glb"),
                    ImportedExtraProperty.FromVector3("boundsMin", new Vector3(-9f, -1f, -10f)),
                    ImportedExtraProperty.FromVector3("boundsMax", new Vector3(9f, 7f, 10f))
                ]),
            new(
                Name: "Region_Rampway",
                ParentIndex: 0,
                Translation: new Vector3(0f, 0f, 0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "region.rampway"),
                    ImportedExtraProperty.FromString("role", "region_ref"),
                    ImportedExtraProperty.FromString("regionId", RegionRampway),
                    ImportedExtraProperty.FromString("sourceFile", "rampway.glb"),
                    ImportedExtraProperty.FromVector3("boundsMin", new Vector3(-9f, -1f, -30f)),
                    ImportedExtraProperty.FromVector3("boundsMax", new Vector3(9f, 8f, -10f))
                ]),
            new(
                Name: "Region_Gallery",
                ParentIndex: 0,
                Translation: new Vector3(0f, 0f, 0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "region.gallery"),
                    ImportedExtraProperty.FromString("role", "region_ref"),
                    ImportedExtraProperty.FromString("regionId", RegionGallery),
                    ImportedExtraProperty.FromString("sourceFile", "gallery.glb"),
                    ImportedExtraProperty.FromVector3("boundsMin", new Vector3(-9f, 1.5f, -50f)),
                    ImportedExtraProperty.FromVector3("boundsMax", new Vector3(9f, 10f, -30f))
                ])
        };

        return new GlbSceneSpec("ReferenceWorldIndex", nodes, [], []);
    }

    private static GlbSceneSpec BuildCourtyardSpec(WorldGenerationOptions options)
    {
        var rng = new Random(options.Seed);
        var cosmeticJitter = (float)(rng.NextDouble() - 0.5) * 0.02f;

        var checkerPng = CreateTinyPng(8, 8, (180, 190, 200, 255), (120, 130, 145, 255));
        var images = options.IncludeOptimizationRedundancy
            ? new ImportedImage[]
            {
                new("StoneAlbedo", ImportedImageFormat.Png, checkerPng),
                // Deliberate duplicate image bytes for lossless deduplication in Stage 6
                new("StoneAlbedoDuplicate", ImportedImageFormat.Png, checkerPng.ToArray())
            }
            : new ImportedImage[]
            {
                new("StoneAlbedo", ImportedImageFormat.Png, checkerPng)
            };

        var textures = options.IncludeOptimizationRedundancy
            ? new MeshTexture[]
            {
                new(0, default),
                new(1, default)
            }
            : new MeshTexture[]
            {
                new(0, default)
            };

        var materials = new List<MeshMaterial>
        {
            new("FloorStone", 0.72f, 0.74f, 0.78f, 1f, 0.05f, 0.85f) { BaseColorTextureIndex = 0 },
            new("WallConcrete", 0.45f, 0.48f, 0.52f, 1f, 0.05f, 0.90f),
            new("PillarTrim", 0.80f, 0.68f, 0.42f, 1f, 0.25f, 0.55f) { BaseColorTextureIndex = 0 },
            new("GateMetal", 0.85f, 0.28f, 0.20f, 1f, 0.65f, 0.35f),
            new("DomeMarble", 0.88f, 0.86f, 0.82f, 1f, 0.10f, 0.40f)
            {
                BaseColorTextureIndex = options.IncludeOptimizationRedundancy ? 1 : 0
            }
        };

        // Meshes
        var floorMesh = CreateBoxMesh("CourtyardFloorMesh", new Vector3(16f, 1f, 20f), 0);
        var dividerWallMesh = CreateBoxMesh("DividerWallMesh", new Vector3(1.2f, 3.0f, 11.0f), 1);
        var sharedPillarMesh = CreateSharedPillarMesh(materialIndex: 2);
        var gateMesh = CreateBoxMesh("GateMesh", new Vector3(5.6f, 3.0f, 0.8f), 3);
        var hazardMesh = CreateBoxMesh("HazardBoxMesh", new Vector3(2.0f, 1.8f, 2.0f), 3);
        var domeMesh = CreateUvSphereMesh("DomeStatueMesh", radius: 1.0f, latSegments: 24, lonSegments: 32, materialIndex: 4);

        var meshes = new[] { floorMesh, dividerWallMesh, sharedPillarMesh, gateMesh, hazardMesh, domeMesh };

        var spawnPos = options.SpawnInsideObstacle
            ? new Vector3(4.5f, 0.5f, 4.5f) // Inside hazard box!
            : new Vector3(0f, 0f, 6.0f);

        var renamePrefix = options.CosmeticReorderAndRename ? "Renamed_" : string.Empty;

        var nodes = new List<GlbSceneNodeSpec>
        {
            // 0: Floor (walkable + solid)
            new(
                Name: renamePrefix + "CourtyardFloor",
                MeshIndex: 0,
                Translation: new Vector3(0f, -0.5f, 0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "courtyard.floor"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),

            // 1: Center divider wall separating direct route (x in [-2, 2]) from western detour (x ~ -5.5)
            // Runs from z = -7.5 to z = +3.5 at x = -2.8, so from spawn (0, 0, 6) going around west initially moves +Z/+X away or around z = +4.5
            new(
                Name: renamePrefix + "DividerWall",
                MeshIndex: 1,
                Translation: new Vector3(-2.8f, 1.5f, -1.5f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "courtyard.divider_wall"),
                    ImportedExtraProperty.FromString("role", "obstacle"),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),

            // 2: East wall closing eastern side so detour MUST go west
            new(
                Name: renamePrefix + "EastWall",
                MeshIndex: 1,
                Translation: new Vector3(3.4f, 1.5f, -2.5f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "courtyard.east_wall"),
                    ImportedExtraProperty.FromString("role", "obstacle"),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),

            // 3: Spawn marker (empty node, no mesh)
            new(
                Name: renamePrefix + "SpawnMarker",
                Translation: spawnPos,
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdSpawn),
                    ImportedExtraProperty.FromString("role", "spawn"),
                    ImportedExtraProperty.FromString("region", RegionCourtyard)
                ]),

            // 4: Blockable gate on direct corridor (starts open/retracted to the side or tracked by consumer)
            new(
                Name: renamePrefix + "DirectGate",
                MeshIndex: 3,
                Translation: new Vector3(0.3f, 1.5f, -4.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdGate),
                    ImportedExtraProperty.FromString("role", "gate"),
                    ImportedExtraProperty.FromString("interaction", "toggle"),
                    ImportedExtraProperty.FromBoolean("collision", false),
                    ImportedExtraProperty.FromBoolean("dynamicGate", true)
                ]),

            // 5: Interaction console marker
            new(
                Name: renamePrefix + "ConsoleMarker",
                Translation: new Vector3(2.0f, 0f, 2.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdConsole),
                    ImportedExtraProperty.FromString("role", "interaction"),
                    ImportedExtraProperty.FromString("interaction", "open")
                ]),

            // 6: Exclusion/collision hazard box
            new(
                Name: renamePrefix + "HazardZone",
                MeshIndex: 4,
                Translation: new Vector3(4.5f, 0.9f, 4.5f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdHazard),
                    ImportedExtraProperty.FromString("role", "exclusion_zone"),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),

            // 7: 3-level hierarchy root (empty node with rotation)
            new(
                Name: renamePrefix + "RigRoot",
                Translation: new Vector3(-6.0f, 0f, 5.0f),
                Rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.25f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "courtyard.rig_root"),
                    ImportedExtraProperty.FromString("role", "group")
                ]),

            // 8: Level 2 empty pivot node with non-unit uniform scale and offset pivot
            new(
                Name: renamePrefix + "RigPivot",
                ParentIndex: 7,
                Translation: new Vector3(0.5f, 0f, 0.25f),
                Scale: new Vector3(1.1f, 1.1f, 1.1f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "courtyard.rig_pivot"),
                    ImportedExtraProperty.FromString("role", "pivot")
                ]),

            // 9: Level 3 Pillar instance A (shared mesh index 2, offset pivot)
            new(
                Name: renamePrefix + "PillarInstanceA",
                ParentIndex: 8,
                MeshIndex: 2,
                Translation: new Vector3(0.25f, 0f, 0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdPillarA),
                    ImportedExtraProperty.FromString("role", "prop"),
                    ImportedExtraProperty.FromBoolean("collision", false)
                ]),

            // 10: Pillar instance B (shares same mesh index 2)
            new(
                Name: renamePrefix + "PillarInstanceB",
                MeshIndex: 2,
                Translation: new Vector3(6.2f + cosmeticJitter, 0f, -6.5f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdPillarB),
                    ImportedExtraProperty.FromString("role", "prop"),
                    ImportedExtraProperty.FromBoolean("collision", false)
                ]),

            // 11: Dense smooth decorative statue (target for Stage 6 LOD simplification, non-collider)
            new(
                Name: renamePrefix + "DomeStatue",
                MeshIndex: 5,
                Translation: new Vector3(6.0f, 1.0f, 0.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdDomeStatue),
                    ImportedExtraProperty.FromString("role", "decorative"),
                    ImportedExtraProperty.FromBoolean("collision", false)
                ]),

            // 12: Portal marker to Rampway
            new(
                Name: renamePrefix + "PortalToRampway",
                Translation: new Vector3(0f, 0f, -10.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "portal.courtyard_to_rampway"),
                    ImportedExtraProperty.FromString("role", "portal"),
                    ImportedExtraProperty.FromString("targetRegion", RegionRampway),
                    ImportedExtraProperty.FromString("targetPortal", "portal.rampway_from_courtyard")
                ])
        };

        if (options.CosmeticReorderAndRename)
        {
            // Swap two independent root nodes (10 and 11) to prove semantic ID stability independent of node index
            (nodes[10], nodes[11]) = (nodes[11], nodes[10]);
        }

        return new GlbSceneSpec("CourtyardScene", [.. nodes], meshes, [.. materials], images, textures);
    }

    private static GlbSceneSpec BuildRampwaySpec(WorldGenerationOptions options)
    {
        var checkerPng = CreateTinyPng(8, 8, (180, 190, 200, 255), (120, 130, 145, 255));
        var images = new[] { new ImportedImage("StoneAlbedo", ImportedImageFormat.Png, checkerPng) };
        var textures = new[] { new MeshTexture(0, default) };
        var materials = new[]
        {
            new MeshMaterial("RampStone", 0.65f, 0.67f, 0.72f, 1f, 0.05f, 0.85f) { BaseColorTextureIndex = 0 },
            new MeshMaterial("PillarTrim", 0.80f, 0.68f, 0.42f, 1f, 0.25f, 0.55f) { BaseColorTextureIndex = 0 },
            new MeshMaterial("BarrierRed", 0.88f, 0.22f, 0.18f, 1f, 0.2f, 0.6f)
        };

        // Lower entry deck: Z in [-18, -10] at Y = 0
        var lowerDeckMesh = CreateBoxMesh("LowerDeckMesh", new Vector3(14f, 1f, 8f), 0);
        // Under-deck chamber directly below upper landing: Z in [-30, -18] at Y = 0 (creates two overlapping XZ levels!)
        var underChamberMesh = CreateBoxMesh("UnderChamberMesh", new Vector3(8f, 1f, 12f), 0);
        // Ramp climbing from (Z = -18, Y = 0) to (Z = -24, Y = 3.0) along X in [-3, 3]
        var rampSlopeMesh = CreateRampMesh("RampSlopeMesh", width: 6.0f, length: 6.0f, height: 3.0f, materialIndex: 0);
        // Upper landing: Z in [-30, -24] at Y = 3.0
        var upperLandingMesh = CreateBoxMesh("UpperLandingMesh", new Vector3(14f, 0.6f, 6f), 0);
        // Same SharedPillarMesh geometry + material as Courtyard (shared asset across regions!)
        var sharedPillarMesh = CreateSharedPillarMesh(materialIndex: 1);
        // Editable barrier box
        var barrierMesh = CreateBoxMesh("RampBarrierMesh", new Vector3(6.4f, 2.4f, 1.0f), 2);

        var meshes = new[] { lowerDeckMesh, underChamberMesh, rampSlopeMesh, upperLandingMesh, sharedPillarMesh, barrierMesh };

        var barrierPos = options.BlockRampwayBarrier
            ? new Vector3(0f, 1.2f, -15.0f) // Blocks the ramp entry completely
            : new Vector3(5.5f, 1.2f, -15.0f); // Parked safely to the side

        var nodes = new GlbSceneNodeSpec[]
        {
            new(
                Name: "RampLowerDeck",
                MeshIndex: 0,
                Translation: new Vector3(0f, -0.5f, -14.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "rampway.lower_deck"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "RampUnderChamber",
                MeshIndex: 1,
                Translation: new Vector3(0f, -0.5f, -24.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "rampway.under_chamber"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "RampSlope",
                MeshIndex: 2,
                Translation: new Vector3(0f, 0f, -18.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "rampway.slope"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "RampUpperLanding",
                MeshIndex: 3,
                Translation: new Vector3(0f, 2.7f, -27.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "rampway.upper_deck"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "RampSharedPillar",
                MeshIndex: 4,
                Translation: new Vector3(-5.5f, 0f, -14.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "rampway.pillar_shared"),
                    ImportedExtraProperty.FromString("role", "prop"),
                    ImportedExtraProperty.FromBoolean("collision", false)
                ]),
            new(
                Name: "RampBarrier",
                MeshIndex: 5,
                Translation: barrierPos,
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdRampBarrier),
                    ImportedExtraProperty.FromString("role", "obstacle"),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "RampUnderGoalCheck",
                Translation: new Vector3(0f, 0f, -27.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdRampLowerGoalCheck),
                    ImportedExtraProperty.FromString("role", "waypoint")
                ]),
            new(
                Name: "RampUpperGoal",
                Translation: new Vector3(0f, 3.0f, -27.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdRampUpperGoal),
                    ImportedExtraProperty.FromString("role", "objective")
                ]),
            new(
                Name: "PortalFromCourtyard",
                Translation: new Vector3(0f, 0f, -10.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "portal.rampway_from_courtyard"),
                    ImportedExtraProperty.FromString("role", "portal"),
                    ImportedExtraProperty.FromString("targetRegion", RegionCourtyard),
                    ImportedExtraProperty.FromString("targetPortal", "portal.courtyard_to_rampway")
                ]),
            new(
                Name: "PortalToGallery",
                Translation: new Vector3(0f, 3.0f, -30.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "portal.rampway_to_gallery"),
                    ImportedExtraProperty.FromString("role", "portal"),
                    ImportedExtraProperty.FromString("targetRegion", RegionGallery),
                    ImportedExtraProperty.FromString("targetPortal", "portal.gallery_from_rampway")
                ])
        };

        return new GlbSceneSpec("RampwayScene", nodes, meshes, materials, images, textures);
    }

    private static GlbSceneSpec BuildGallerySpec(WorldGenerationOptions options)
    {
        var galleryPng = CreateTinyPng(8, 8, (60, 120, 175, 255), (45, 95, 145, 255));
        var images = new[] { new ImportedImage("GalleryTile", ImportedImageFormat.Png, galleryPng) };
        var textures = new[] { new MeshTexture(0, default) };
        var materials = new[]
        {
            new MeshMaterial("GalleryFloorMat", 0.55f, 0.65f, 0.78f, 1f, 0.1f, 0.65f) { BaseColorTextureIndex = 0 },
            new MeshMaterial("GalleryArchMat", 0.25f, 0.55f, 0.80f, 1f, 0.35f, 0.45f),
            new MeshMaterial("GalleryDoorMat", 0.90f, 0.65f, 0.15f, 1f, 0.5f, 0.4f)
        };

        var floorMesh = CreateBoxMesh("GalleryFloorMesh", new Vector3(16f, 0.6f, 20f), 0);
        // Exclusive mesh only present in Gallery (not shared with Courtyard or Rampway)
        var archMesh = CreateBoxMesh("GalleryArchMesh", new Vector3(2.4f, 4.2f, 1.2f), 1);
        var doorMesh = CreateBoxMesh("GalleryDoorMesh", new Vector3(3.0f, 2.8f, 0.5f), 2);

        var meshes = new[] { floorMesh, archMesh, doorMesh };

        var nodes = new GlbSceneNodeSpec[]
        {
            new(
                Name: "GalleryFloor",
                MeshIndex: 0,
                Translation: new Vector3(0f, 2.7f, -40.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "gallery.floor"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
            new(
                Name: "GalleryExclusiveArch",
                MeshIndex: 1,
                Translation: new Vector3(-5.0f, 5.1f, -40.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "gallery.arch"),
                    ImportedExtraProperty.FromString("role", "prop"),
                    ImportedExtraProperty.FromBoolean("collision", false)
                ]),
            new(
                Name: "GalleryLogicalDoor",
                MeshIndex: 2,
                Translation: new Vector3(4.5f, 4.4f, -38.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdGalleryDoor),
                    ImportedExtraProperty.FromString("role", "door"),
                    ImportedExtraProperty.FromString("interaction", "open"),
                    ImportedExtraProperty.FromBoolean("collision", false)
                ]),
            new(
                Name: "GalleryTerminal",
                Translation: new Vector3(2.5f, 3.0f, -42.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdGalleryTerminal),
                    ImportedExtraProperty.FromString("role", "interaction"),
                    ImportedExtraProperty.FromString("interaction", "activate")
                ]),
            new(
                Name: "GalleryExitObjective",
                Translation: new Vector3(0f, 3.0f, -46.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", IdGalleryExit),
                    ImportedExtraProperty.FromString("role", "objective"),
                    ImportedExtraProperty.FromString("interaction", "complete")
                ]),
            new(
                Name: "PortalFromRampway",
                Translation: new Vector3(0f, 3.0f, -30.0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "portal.gallery_from_rampway"),
                    ImportedExtraProperty.FromString("role", "portal"),
                    ImportedExtraProperty.FromString("targetRegion", RegionRampway),
                    ImportedExtraProperty.FromString("targetPortal", "portal.rampway_to_gallery")
                ])
        };

        return new GlbSceneSpec("GalleryScene", nodes, meshes, materials, images, textures);
    }

    public static GlbSceneMeshSpec CreateSharedPillarMesh(uint materialIndex) =>
        // Offset pivot: base sits at y = 0 and extends to y = 3.2 (pivot at bottom-center, shifted in X by +0.15)
        CreateBoxMesh("SharedPillarMesh", new Vector3(0.8f, 3.2f, 0.8f), materialIndex, new Vector3(0.15f, 1.6f, 0f));

    public static GlbSceneMeshSpec CreateBoxMesh(string name, Vector3 size, uint materialIndex, Vector3 centerOffset = default)
    {
        var hx = size.X * 0.5f;
        var hy = size.Y * 0.5f;
        var hz = size.Z * 0.5f;
        var c = centerOffset;

        var vertices = new MeshVertex[24];
        var indices = new uint[36];

        void AddFace(int faceIndex, Vector3 n, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3)
        {
            var v = faceIndex * 4;
            var i = faceIndex * 6;
            vertices[v + 0] = new MeshVertex(p0.X + c.X, p0.Y + c.Y, p0.Z + c.Z, 1, 1, 1, n.X, n.Y, n.Z, 0, 0);
            vertices[v + 1] = new MeshVertex(p1.X + c.X, p1.Y + c.Y, p1.Z + c.Z, 1, 1, 1, n.X, n.Y, n.Z, 1, 0);
            vertices[v + 2] = new MeshVertex(p2.X + c.X, p2.Y + c.Y, p2.Z + c.Z, 1, 1, 1, n.X, n.Y, n.Z, 1, 1);
            vertices[v + 3] = new MeshVertex(p3.X + c.X, p3.Y + c.Y, p3.Z + c.Z, 1, 1, 1, n.X, n.Y, n.Z, 0, 1);
            indices[i + 0] = (uint)(v + 0);
            indices[i + 1] = (uint)(v + 1);
            indices[i + 2] = (uint)(v + 2);
            indices[i + 3] = (uint)(v + 0);
            indices[i + 4] = (uint)(v + 2);
            indices[i + 5] = (uint)(v + 3);
        }

        // +Y (top), -Y (bottom), +Z, -Z, +X, -X (CCW outward)
        AddFace(0, Vector3.UnitY, new(-hx, hy, hz), new(hx, hy, hz), new(hx, hy, -hz), new(-hx, hy, -hz));
        AddFace(1, -Vector3.UnitY, new(-hx, -hy, -hz), new(hx, -hy, -hz), new(hx, -hy, hz), new(-hx, -hy, hz));
        AddFace(2, Vector3.UnitZ, new(-hx, -hy, hz), new(hx, -hy, hz), new(hx, hy, hz), new(-hx, hy, hz));
        AddFace(3, -Vector3.UnitZ, new(hx, -hy, -hz), new(-hx, -hy, -hz), new(-hx, hy, -hz), new(hx, hy, -hz));
        AddFace(4, Vector3.UnitX, new(hx, -hy, hz), new(hx, -hy, -hz), new(hx, hy, -hz), new(hx, hy, hz));
        AddFace(5, -Vector3.UnitX, new(-hx, -hy, -hz), new(-hx, -hy, hz), new(-hx, hy, hz), new(-hx, hy, -hz));

        return new GlbSceneMeshSpec(name, vertices, indices, [new MeshPrimitive(0, (uint)indices.Length, materialIndex)]);
    }

    public static GlbSceneMeshSpec CreateRampMesh(string name, float width, float length, float height, uint materialIndex)
    {
        // Wedge rising from z = 0 (y = 0) to z = -length (y = height), with thickness 0.4 below
        var hw = width * 0.5f;
        var normal = Vector3.Normalize(new Vector3(0f, length, height));
        var vertices = new MeshVertex[]
        {
            // Top sloped face
            new(-hw, 0f, 0f, 1, 1, 1, normal.X, normal.Y, normal.Z, 0, 0),
            new(hw, 0f, 0f, 1, 1, 1, normal.X, normal.Y, normal.Z, 1, 0),
            new(hw, height, -length, 1, 1, 1, normal.X, normal.Y, normal.Z, 1, 1),
            new(-hw, height, -length, 1, 1, 1, normal.X, normal.Y, normal.Z, 0, 1),
            // Back vertical face
            new(hw, 0f, -length, 1, 1, 1, 0, 0, -1, 0, 0),
            new(-hw, 0f, -length, 1, 1, 1, 0, 0, -1, 1, 0),
            new(-hw, height, -length, 1, 1, 1, 0, 0, -1, 1, 1),
            new(hw, height, -length, 1, 1, 1, 0, 0, -1, 0, 1),
        };
        var indices = new uint[]
        {
            0, 1, 2, 0, 2, 3,
            4, 5, 6, 4, 6, 7
        };
        return new GlbSceneMeshSpec(name, vertices, indices, [new MeshPrimitive(0, (uint)indices.Length, materialIndex)]);
    }

    public static GlbSceneMeshSpec CreateUvSphereMesh(string name, float radius, int latSegments, int lonSegments, uint materialIndex)
    {
        var vertices = new List<MeshVertex>((latSegments + 1) * (lonSegments + 1));
        var indices = new List<uint>(latSegments * lonSegments * 6);

        for (var lat = 0; lat <= latSegments; lat++)
        {
            var v = (float)lat / latSegments;
            var theta = v * MathF.PI;
            var sinTheta = MathF.Sin(theta);
            var cosTheta = MathF.Cos(theta);

            for (var lon = 0; lon <= lonSegments; lon++)
            {
                var u = (float)lon / lonSegments;
                var phi = u * MathF.Tau;
                var nx = MathF.Cos(phi) * sinTheta;
                var ny = cosTheta;
                var nz = MathF.Sin(phi) * sinTheta;
                vertices.Add(new MeshVertex(
                    nx * radius, ny * radius, nz * radius,
                    1, 1, 1,
                    nx, ny, nz,
                    u, v));
            }
        }

        var stride = lonSegments + 1;
        for (var lat = 0; lat < latSegments; lat++)
        {
            for (var lon = 0; lon < lonSegments; lon++)
            {
                var a = (uint)(lat * stride + lon);
                var b = (uint)((lat + 1) * stride + lon);
                var c = (uint)((lat + 1) * stride + lon + 1);
                var d = (uint)(lat * stride + lon + 1);
                indices.Add(a); indices.Add(b); indices.Add(d);
                indices.Add(b); indices.Add(c); indices.Add(d);
            }
        }

        return new GlbSceneMeshSpec(name, [.. vertices], [.. indices], [new MeshPrimitive(0, (uint)indices.Count, materialIndex)]);
    }

    public static byte[] CreateTinyPng(
        int width,
        int height,
        (byte R, byte G, byte B, byte A) colorA,
        (byte R, byte G, byte B, byte A) colorB)
    {
        using var ms = new MemoryStream();
        // PNG signature
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        // IHDR
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(ms, "IHDR", ihdr);

        // Raw scanlines
        var raw = new byte[height * (1 + width * 4)];
        for (var y = 0; y < height; y++)
        {
            var row = y * (1 + width * 4);
            raw[row] = 0; // filter None
            for (var x = 0; x < width; x++)
            {
                var c = ((x + y) & 1) == 0 ? colorA : colorB;
                var o = row + 1 + x * 4;
                raw[o + 0] = c.R;
                raw[o + 1] = c.G;
                raw[o + 2] = c.B;
                raw[o + 3] = c.A;
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(raw);
        WriteChunk(ms, "IDAT", compressed.ToArray());
        WriteChunk(ms, "IEND", []);

        return ms.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);

        var crc = ComputeCrc32(typeBytes, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        output.Write(len);
    }

    private static uint ComputeCrc32(byte[] typeBytes, byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        crc = UpdateCrc(crc, typeBytes);
        crc = UpdateCrc(crc, data);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            crc ^= bytes[i];
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return crc;
    }
}
