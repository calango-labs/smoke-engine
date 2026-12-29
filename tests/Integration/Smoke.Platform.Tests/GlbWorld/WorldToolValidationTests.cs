using Smoke.Assets;
using Smoke.Assets.Authoring.World;
using Smoke.Assets.Gltf;
using Smoke.Assets.World;
using Smoke.Graphics.Abstractions;
using Smoke.WorldTool.Validation;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests.GlbWorld;

/// <summary>
/// Comprehensive headless validation tests for <c>Smoke.WorldTool validate</c>, covering
/// structural, spatial, physics, navigation, optional-cost isolation, determinism,
/// cancellation/disposal, and real CLI process execution & exit codes.
/// </summary>
public sealed class WorldToolValidationTests
{
    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"smoke-worldval-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunWorldToolCli(params string[] args)
    {
        var toolDll = typeof(Smoke.WorldTool.Program).Assembly.Location;
        Assert.True(File.Exists(toolDll), $"Expected Smoke.WorldTool assembly at '{toolDll}'.");

        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(toolDll);
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Smoke.WorldTool process.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        Assert.True(proc.WaitForExit(60_000), "Smoke.WorldTool CLI timed out.");
        return (proc.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    private static GlbSceneMeshSpec CreateBoxMesh(string name, Vector3 size) =>
        GlbReferenceWorldFactory.CreateBoxMesh(name, size, materialIndex: 0);

    private static string WriteSyntheticRoomGlb(
        string path,
        List<GlbSceneNodeSpec> extraNodes,
        List<GlbSceneMeshSpec>? extraMeshes = null,
        float floorSizeX = 16f,
        float floorSizeZ = 16f)
    {
        var meshes = new List<GlbSceneMeshSpec>
        {
            CreateBoxMesh("FloorMesh", new Vector3(floorSizeX, 1f, floorSizeZ))
        };
        if (extraMeshes is not null)
            meshes.AddRange(extraMeshes);

        var nodes = new List<GlbSceneNodeSpec>
        {
            new(
                Name: "Floor",
                MeshIndex: 0,
                Translation: new Vector3(0f, -0.5f, 0f),
                Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "room.floor"),
                    ImportedExtraProperty.FromString("role", "walkable_surface"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ])
        };
        nodes.AddRange(extraNodes);

        var mat = new MeshMaterial("DefaultMat", 0.7f, 0.7f, 0.7f, 1f, 0.1f, 0.8f);
        GlbSceneWriter.Write(path, new GlbSceneSpec("SyntheticRoom", [.. nodes], [.. meshes], [mat]));
        return path;
    }

    // ---- 1. Valid world without diagnostics (GLB & cooked) ----

    [Fact]
    public async Task ValidWorld_HasZeroDiagnostics_ForBothGlbAndCookedInputs()
    {
        var token = TestContext.Current.CancellationToken;
        var root = CreateTempDir("valid");
        try
        {
            var srcDir = Path.Combine(root, "src");
            var cookedDir = Path.Combine(root, "cooked");
            var glbPath = WriteSyntheticRoomGlb(Path.Combine(srcDir, "clean_world.glb"),
            [
                new("StartPoint", Translation: new Vector3(-4f, 0f, 0f), Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "room.start"),
                    ImportedExtraProperty.FromString("role", "anchor")
                ]),
                new("EndPoint", Translation: new Vector3(4f, 0f, 0f), Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "room.end"),
                    ImportedExtraProperty.FromString("role", "anchor")
                ])
            ]);

            var config = new WorldValidationConfig
            {
                Structure = new StructureValidationConfig { RequireSemanticIds = true },
                Spatial = new SpatialValidationConfig
                {
                    Placements =
                    [
                        new PlacementRule
                        {
                            Id = "start_point",
                            SemanticId = "room.start",
                            CapsuleRadius = 0.4f,
                            CapsuleHeight = 1.8f,
                            RequireGroundSupport = true,
                            GroundGapLimit = 0.15f,
                            GroundBurialLimit = 0.15f
                        }
                    ],
                    ScaleBounds = new ScaleBoundsRule { MinScale = 0.1f, MaxScale = 10f }
                },
                Navigation = new NavigationValidationConfig
                {
                    Projections =
                    [
                        new NavProjectionRule { SemanticId = "room.start" },
                        new NavProjectionRule { SemanticId = "room.end" }
                    ],
                    Routes =
                    [
                        new NavRouteRule
                        {
                            Id = "start_to_end",
                            FromSemanticId = "room.start",
                            ToSemanticId = "room.end"
                        }
                    ]
                }
            };

            var glbResult = WorldValidationRunner.Run(
                glbPath,
                new WorldValidationRunOptions { Config = config },
                token);

            Assert.True(glbResult.Report.Passed, glbResult.Report.ToJson());
            Assert.Equal("passed", glbResult.Report.OverallStatus);
            Assert.Empty(glbResult.Report.Diagnostics);
            Assert.Equal(glbResult.PhysicsWorldsCreated, glbResult.PhysicsWorldsDisposed);

            // Cook and validate cooked world too
            var cook = await GlbWorldPipeline.CookWorldAsync(glbPath, cookedDir, cancellationToken: token);
            Assert.True(cook.Published);

            var cookedResult = WorldValidationRunner.Run(
                cook.IndexPath!,
                new WorldValidationRunOptions { Config = config },
                token);

            Assert.True(cookedResult.Report.Passed, cookedResult.Report.ToJson());
            Assert.Equal("passed", cookedResult.Report.OverallStatus);
            Assert.Equal("cooked", cookedResult.Report.InputFormat);
            Assert.Empty(cookedResult.Report.Diagnostics);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 2. Malformed or truncated GLB ----

    [Fact]
    public void MalformedOrTruncatedGlb_FailsStructureAndMarksDependentGroupsUnavailable()
    {
        var root = CreateTempDir("truncated");
        try
        {
            var badPath = Path.Combine(root, "broken.glb");
            File.WriteAllBytes(badPath, [0x67, 0x6C, 0x54, 0x46, 0x02, 0x00]); // Truncated header

            var result = WorldValidationRunner.Run(badPath, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.Report.Passed);
            Assert.Equal("failed", result.Report.OverallStatus);
            Assert.Contains(result.Report.Diagnostics, d => d.Code == "GLB_TRUNCATED_HEADER" && d.Group == "structure");
            Assert.Equal(0, result.PhysicsWorldsCreated);
            Assert.Equal(0, result.NavMeshesBuilt);
            Assert.Contains(result.Report.Groups, g => g.Group == "navigation" && g.Status == "unavailable");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 3. Duplicate semantic identifiers ----

    [Fact]
    public void DuplicateSemanticIds_ReportsEntityDuplicateError()
    {
        var root = CreateTempDir("dup-id");
        try
        {
            var glb = WriteSyntheticRoomGlb(Path.Combine(root, "dup.glb"),
            [
                new("MarkerA", Translation: new Vector3(1f, 0f, 0f), Extras: [ImportedExtraProperty.FromString("semanticId", "anchor.alpha")]),
                new("MarkerB", Translation: new Vector3(2f, 0f, 0f), Extras: [ImportedExtraProperty.FromString("semanticId", "anchor.alpha")])
            ]);

            var result = WorldValidationRunner.Run(glb, new WorldValidationRunOptions { Groups = WorldValidationGroups.Structure }, TestContext.Current.CancellationToken);

            Assert.False(result.Report.Passed);
            Assert.Contains(result.Report.Diagnostics, d => d.Code == "ENTITY_DUPLICATE_SEMANTIC_ID" && d.ElementId == "anchor.alpha");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 4. Invalid region reference ----

    [Fact]
    public void InvalidRegionReference_ReportsRegionFileNotFound()
    {
        var root = CreateTempDir("bad-region");
        try
        {
            var indexPath = Path.Combine(root, "world_index.glb");
            var nodes = new GlbSceneNodeSpec[]
            {
                new("Root", Extras: [ImportedExtraProperty.FromString("role", "world_index")]),
                new("MissingRegion", ParentIndex: 0, Extras:
                [
                    ImportedExtraProperty.FromString("role", "region_ref"),
                    ImportedExtraProperty.FromString("regionId", "missing_zone"),
                    ImportedExtraProperty.FromString("sourceFile", "does_not_exist.glb")
                ])
            };
            GlbSceneWriter.Write(indexPath, new GlbSceneSpec("BadIndex", nodes, [], []));

            var result = WorldValidationRunner.Run(indexPath, new WorldValidationRunOptions { Groups = WorldValidationGroups.Structure }, TestContext.Current.CancellationToken);

            Assert.False(result.Report.Passed);
            Assert.Contains(result.Report.Diagnostics, d => d.Code == "REGION_FILE_NOT_FOUND" && d.RegionId == "missing_zone");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 5. Point inside collider ----

    [Fact]
    public void PointInsideCollider_ReportsSpatialSpawnBlocked()
    {
        var root = CreateTempDir("inside-col");
        try
        {
            var glb = WriteSyntheticRoomGlb(
                Path.Combine(root, "inside.glb"),
                extraNodes:
                [
                    new("SolidBlock", MeshIndex: 1, Translation: new Vector3(3f, 1f, 0f), Extras:
                    [
                        ImportedExtraProperty.FromString("semanticId", "prop.block"),
                        ImportedExtraProperty.FromBoolean("collision", true)
                    ]),
                    new("AnchorInside", Translation: new Vector3(3f, 0.5f, 0f), Extras:
                    [
                        ImportedExtraProperty.FromString("semanticId", "point.entry")
                    ])
                ],
                extraMeshes: [CreateBoxMesh("BlockMesh", new Vector3(2f, 2f, 2f))]);

            var config = new WorldValidationConfig
            {
                Spatial = new SpatialValidationConfig
                {
                    Placements =
                    [
                        new PlacementRule { SemanticId = "point.entry", CheckInsideCollider = true }
                    ]
                }
            };

            var result = WorldValidationRunner.Run(glb, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Structure | WorldValidationGroups.Physics,
                Config = config
            }, TestContext.Current.CancellationToken);

            Assert.False(result.Report.Passed);
            Assert.Contains(result.Report.Diagnostics, d => d.Code == "SPATIAL_SPAWN_BLOCKED" && d.Group == "physics");
            Assert.Equal(1, result.PhysicsWorldsCreated);
            Assert.Equal(1, result.PhysicsWorldsDisposed);
            Assert.Equal(0, result.NavMeshesBuilt);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 6. Character volume without sufficient clearance (low ceiling) ----

    [Fact]
    public void CharacterVolumeInsufficientSpace_ReportsCapsuleBlocked()
    {
        var root = CreateTempDir("low-ceiling");
        try
        {
            var glb = WriteSyntheticRoomGlb(
                Path.Combine(root, "ceiling.glb"),
                extraNodes:
                [
                    // Ceiling bottom sits at Y = 1.2m — too low for a 1.8m character, fine for a 1.0m character
                    new("LowCeiling", MeshIndex: 1, Translation: new Vector3(0f, 1.45f, 0f), Extras:
                    [
                        ImportedExtraProperty.FromString("semanticId", "arch.ceiling"),
                        ImportedExtraProperty.FromBoolean("collision", true)
                    ]),
                    new("StandPoint", Translation: new Vector3(0f, 0f, 0f), Extras:
                    [
                        ImportedExtraProperty.FromString("semanticId", "point.under_arch")
                    ])
                ],
                extraMeshes: [CreateBoxMesh("CeilingMesh", new Vector3(4f, 0.5f, 4f))]);

            var tallConfig = new WorldValidationConfig
            {
                Spatial = new SpatialValidationConfig
                {
                    Placements =
                    [
                        new PlacementRule
                        {
                            SemanticId = "point.under_arch",
                            CapsuleRadius = 0.35f,
                            CapsuleHeight = 1.8f
                        }
                    ]
                }
            };

            var tallResult = WorldValidationRunner.Run(glb, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Physics,
                Config = tallConfig
            }, TestContext.Current.CancellationToken);
            Assert.False(tallResult.Report.Passed);
            Assert.Contains(tallResult.Report.Diagnostics, d => d.Code == "SPATIAL_SPAWN_BLOCKED");

            // Same world passes for a smaller consumer-configured volume (no hardcoded character size!)
            var shortConfig = new WorldValidationConfig
            {
                Spatial = new SpatialValidationConfig
                {
                    Placements =
                    [
                        new PlacementRule
                        {
                            SemanticId = "point.under_arch",
                            CapsuleRadius = 0.3f,
                            CapsuleHeight = 1.0f
                        }
                    ]
                }
            };

            var shortResult = WorldValidationRunner.Run(glb, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Physics,
                Config = shortConfig
            }, TestContext.Current.CancellationToken);
            Assert.True(shortResult.Report.Passed, shortResult.Report.ToJson());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 7. Physically inaccessible interaction point (wall obstruction) ----

    [Fact]
    public void InaccessibleInteractionPoint_ReportsObstructedSightline()
    {
        var root = CreateTempDir("interaction");
        try
        {
            var glb = WriteSyntheticRoomGlb(
                Path.Combine(root, "interaction.glb"),
                extraNodes:
                [
                    new("DividerWall", MeshIndex: 1, Translation: new Vector3(0f, 1.5f, 0f), Extras:
                    [
                        ImportedExtraProperty.FromString("semanticId", "wall.divider"),
                        ImportedExtraProperty.FromBoolean("collision", true)
                    ]),
                    new("ActorSpot", Translation: new Vector3(0f, 1.0f, 1.0f), Extras:
                    [
                        ImportedExtraProperty.FromString("semanticId", "point.actor")
                    ]),
                    new("SwitchTarget", Translation: new Vector3(0f, 1.0f, -1.0f), Extras:
                    [
                        ImportedExtraProperty.FromString("semanticId", "interact.switch"),
                        ImportedExtraProperty.FromString("role", "interactable")
                    ])
                ],
                extraMeshes: [CreateBoxMesh("WallMesh", new Vector3(6f, 3f, 0.4f))]);

            var config = new WorldValidationConfig
            {
                Spatial = new SpatialValidationConfig
                {
                    Interactions =
                    [
                        new InteractionRule
                        {
                            Id = "reach_switch",
                            TargetSemanticId = "interact.switch",
                            ActorSemanticId = "point.actor",
                            MaxReach = 3.0f,
                            CheckLineOfSight = true
                        }
                    ]
                }
            };

            var result = WorldValidationRunner.Run(glb, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Physics,
                Config = config
            }, TestContext.Current.CancellationToken);

            Assert.False(result.Report.Passed);
            Assert.Contains(result.Report.Diagnostics, d => d.Code == "SPATIAL_INTERACTION_OBSTRUCTED");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 8, 9, 10. Multi-region connectivity: connected, required-disconnected, intentionally-disconnected ----

    [Fact]
    public void RegionConnectivity_DistinguishesConnected_RequiredDisconnected_AndIntentionallyDisconnected()
    {
        var root = CreateTempDir("regions");
        try
        {
            // 8. Connected regions (reference 3-region world: courtyard -> rampway -> gallery)
            var connectedDir = Path.Combine(root, "connected");
            var connected = GlbReferenceWorldFactory.WriteReferenceWorld(
                connectedDir,
                new GlbReferenceWorldFactory.WorldGenerationOptions(IncludeOptimizationRedundancy: false));

            var connectedConfig = new WorldValidationConfig
            {
                Navigation = new NavigationValidationConfig
                {
                    RegionConnections =
                    [
                        new RegionConnectionRule
                        {
                            Id = "courtyard_to_rampway",
                            FromRegionId = GlbReferenceWorldFactory.RegionCourtyard,
                            ToRegionId = GlbReferenceWorldFactory.RegionRampway,
                            Bidirectional = true
                        },
                        new RegionConnectionRule
                        {
                            Id = "rampway_to_gallery",
                            FromRegionId = GlbReferenceWorldFactory.RegionRampway,
                            ToRegionId = GlbReferenceWorldFactory.RegionGallery,
                            Bidirectional = true
                        }
                    ]
                }
            };

            var connResult = WorldValidationRunner.Run(connected.IndexGlbPath, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Navigation,
                Config = connectedConfig
            }, TestContext.Current.CancellationToken);
            Assert.True(connResult.Report.Passed, connResult.Report.ToJson());

            // 9 & 10. Two physically separated islands (100m gap)
            var disconnDir = Path.Combine(root, "disconnected");
            Directory.CreateDirectory(disconnDir);
            WriteSyntheticRoomGlb(Path.Combine(disconnDir, "island_a.glb"),
            [
                new("AnchorA", Translation: new Vector3(0f, 0f, 0f), Extras: [ImportedExtraProperty.FromString("semanticId", "island_a.anchor")])
            ]);
            WriteSyntheticRoomGlb(Path.Combine(disconnDir, "island_b.glb"),
            [
                new("FloorB", MeshIndex: 0, Translation: new Vector3(100f, -0.5f, 0f), Extras:
                [
                    ImportedExtraProperty.FromString("semanticId", "island_b.floor"),
                    ImportedExtraProperty.FromBoolean("navWalkable", true),
                    ImportedExtraProperty.FromBoolean("collision", true)
                ]),
                new("AnchorB", Translation: new Vector3(100f, 0f, 0f), Extras: [ImportedExtraProperty.FromString("semanticId", "island_b.anchor")])
            ]);
            var indexPath = Path.Combine(disconnDir, "world_index.glb");
            GlbSceneWriter.Write(indexPath, new GlbSceneSpec("TwoIslands",
            [
                new("Root", Extras: [ImportedExtraProperty.FromString("role", "world_index")]),
                new("RegA", ParentIndex: 0, Extras:
                [
                    ImportedExtraProperty.FromString("role", "region_ref"),
                    ImportedExtraProperty.FromString("regionId", "island_a"),
                    ImportedExtraProperty.FromString("sourceFile", "island_a.glb")
                ]),
                new("RegB", ParentIndex: 0, Extras:
                [
                    ImportedExtraProperty.FromString("role", "region_ref"),
                    ImportedExtraProperty.FromString("regionId", "island_b"),
                    ImportedExtraProperty.FromString("sourceFile", "island_b.glb")
                ])
            ], [], []));

            // 9. Required connection fails with NAV_REGION_DISCONNECTED
            var requiredConnConfig = new WorldValidationConfig
            {
                Navigation = new NavigationValidationConfig
                {
                    RegionConnections =
                    [
                        new RegionConnectionRule
                        {
                            Id = "must_connect_a_b",
                            FromRegionId = "island_a",
                            ToRegionId = "island_b",
                            FromSemanticId = "island_a.anchor",
                            ToSemanticId = "island_b.anchor"
                        }
                    ]
                }
            };
            var disconnFail = WorldValidationRunner.Run(indexPath, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Navigation,
                Config = requiredConnConfig
            }, TestContext.Current.CancellationToken);
            Assert.False(disconnFail.Report.Passed);
            Assert.Contains(disconnFail.Report.Diagnostics, d => d.Code == "NAV_REGION_DISCONNECTED");

            // 10. Intentionally disconnected (no required RegionConnection) passes
            var intentionalConfig = new WorldValidationConfig
            {
                Navigation = new NavigationValidationConfig
                {
                    VerifyDeclaredPortals = false,
                    Projections =
                    [
                        new NavProjectionRule { SemanticId = "island_a.anchor" },
                        new NavProjectionRule { SemanticId = "island_b.anchor" }
                    ]
                }
            };
            var intentionalPass = WorldValidationRunner.Run(indexPath, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Navigation,
                Config = intentionalConfig
            }, TestContext.Current.CancellationToken);
            Assert.True(intentionalPass.Report.Passed, intentionalPass.Report.ToJson());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 11 & 12. Optional subsystems disabled perform zero work ----

    [Fact]
    public void DisabledNavigationAndPhysics_PerformZeroSubsystemWork()
    {
        var root = CreateTempDir("optional-off");
        try
        {
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(
                root,
                new GlbReferenceWorldFactory.WorldGenerationOptions(IncludeOptimizationRedundancy: false));

            // 11. Navigation disabled
            var noNav = WorldValidationRunner.Run(paths.IndexGlbPath, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Structure | WorldValidationGroups.Spatial | WorldValidationGroups.Physics
            }, TestContext.Current.CancellationToken);
            Assert.True(noNav.Report.Passed);
            Assert.Equal(0, noNav.NavMeshesBuilt);
            Assert.Contains(noNav.Report.Groups, g => g.Group == "navigation" && g.Status == "skipped");

            // 12. Physics disabled
            var noPhys = WorldValidationRunner.Run(paths.IndexGlbPath, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Structure | WorldValidationGroups.Spatial | WorldValidationGroups.Navigation
            }, TestContext.Current.CancellationToken);
            Assert.True(noPhys.Report.Passed);
            Assert.Equal(0, noPhys.PhysicsWorldsCreated);
            Assert.Contains(noPhys.Report.Groups, g => g.Group == "physics" && g.Status == "skipped");

            // Structure only: neither physics nor navmesh allocated
            var structOnly = WorldValidationRunner.Run(paths.IndexGlbPath, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Structure
            }, TestContext.Current.CancellationToken);
            Assert.True(structOnly.Report.Passed);
            Assert.Equal(0, structOnly.PhysicsWorldsCreated);
            Assert.Equal(0, structOnly.NavMeshesBuilt);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 13 & 14. Invalid projection & insufficient search budget ----

    [Fact]
    public void Navigation_DistinguishesProjectionFailure_FromSearchBudgetInconclusive()
    {
        var root = CreateTempDir("nav-edge");
        try
        {
            // 13. Point floating far over the void fails projection
            var glb = WriteSyntheticRoomGlb(Path.Combine(root, "proj.glb"),
            [
                new("ValidPoint", Translation: new Vector3(-6f, 0f, -6f), Extras: [ImportedExtraProperty.FromString("semanticId", "nav.valid_a")]),
                new("ValidPointB", Translation: new Vector3(6f, 0f, 6f), Extras: [ImportedExtraProperty.FromString("semanticId", "nav.valid_b")]),
                new("VoidPoint", Translation: new Vector3(50f, 20f, 50f), Extras: [ImportedExtraProperty.FromString("semanticId", "nav.void")])
            ]);

            var projConfig = new WorldValidationConfig
            {
                Navigation = new NavigationValidationConfig
                {
                    Projections = [new NavProjectionRule { SemanticId = "nav.void", Tolerance = 1.0f }]
                }
            };
            var projRes = WorldValidationRunner.Run(glb, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Navigation,
                Config = projConfig
            }, TestContext.Current.CancellationToken);
            Assert.False(projRes.Report.Passed);
            Assert.Contains(projRes.Report.Diagnostics, d => d.Code == "SPATIAL_PROJECTION_FAILED" && d.ElementId == "nav.void");

            // 14. Tight search budget (MaxSearchNodes = 1) on a long multi-region route reports NAV_QUERY_INCONCLUSIVE
            var refDir = Path.Combine(root, "ref");
            var refPaths = GlbReferenceWorldFactory.WriteReferenceWorld(
                refDir,
                new GlbReferenceWorldFactory.WorldGenerationOptions(IncludeOptimizationRedundancy: false));

            var budgetConfig = new WorldValidationConfig
            {
                Navigation = new NavigationValidationConfig
                {
                    VerifyDeclaredPortals = false,
                    Routes =
                    [
                        new NavRouteRule
                        {
                            Id = "long_route",
                            FromSemanticId = GlbReferenceWorldFactory.IdSpawn,
                            ToSemanticId = GlbReferenceWorldFactory.IdGalleryExit,
                            MaxSearchNodes = 1
                        }
                    ]
                }
            };
            var budgetRes = WorldValidationRunner.Run(refPaths.IndexGlbPath, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Navigation,
                Config = budgetConfig
            }, TestContext.Current.CancellationToken);
            Assert.False(budgetRes.Report.Passed);
            Assert.Equal("inconclusive", budgetRes.Report.OverallStatus);
            Assert.True(budgetRes.Report.Summary.InconclusiveCount >= 1);
            Assert.Contains(budgetRes.Report.Diagnostics, d => d.Code == "NAV_QUERY_INCONCLUSIVE" && d.ElementId == "long_route");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 15 & 16. Max diagnostics truncation & warnings-as-errors ----

    [Fact]
    public void MaxDiagnosticsTruncation_AndWarningsAsErrors_WorkDeterministically()
    {
        var root = CreateTempDir("trunc-warn");
        try
        {
            // Reference world with IncludeOptimizationRedundancy: true emits GLB_DUPLICATE_IMAGE_DATA warnings
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(
                root,
                new GlbReferenceWorldFactory.WorldGenerationOptions(IncludeOptimizationRedundancy: true));

            // Without --warnings-as-errors: passes with warnings
            var warnPass = WorldValidationRunner.Run(paths.IndexGlbPath, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Structure,
                WarningsAsErrors = false
            }, TestContext.Current.CancellationToken);
            Assert.True(warnPass.Report.Passed);
            Assert.Equal("passed_with_warnings", warnPass.Report.OverallStatus);
            Assert.True(warnPass.Report.Summary.WarningCount >= 1);

            // 16. With --warnings-as-errors: fails
            var warnFail = WorldValidationRunner.Run(paths.IndexGlbPath, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Structure,
                WarningsAsErrors = true
            }, TestContext.Current.CancellationToken);
            Assert.False(warnFail.Report.Passed);
            Assert.Equal("failed", warnFail.Report.OverallStatus);

            // 15. Duplicate IDs + maxDiagnostics = 1 truncates cleanly
            var dupGlb = WriteSyntheticRoomGlb(Path.Combine(root, "many.glb"),
            [
                new("A1", Extras: [ImportedExtraProperty.FromString("semanticId", "id.a")]),
                new("A2", Extras: [ImportedExtraProperty.FromString("semanticId", "id.a")]),
                new("B1", Extras: [ImportedExtraProperty.FromString("semanticId", "id.b")]),
                new("B2", Extras: [ImportedExtraProperty.FromString("semanticId", "id.b")])
            ]);
            var truncRes = WorldValidationRunner.Run(dupGlb, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Structure,
                MaxDiagnostics = 1
            }, TestContext.Current.CancellationToken);
            Assert.False(truncRes.Report.Passed);
            Assert.True(truncRes.Report.Summary.Truncated);
            Assert.Single(truncRes.Report.Diagnostics);
            Assert.True(truncRes.Report.Summary.TotalDiagnosticsBeforeTruncation >= 2);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 17. Deterministic reports across repeated executions & no absolute paths ----

    [Fact]
    public void RepeatedExecutions_ProduceByteIdenticalDeterministicReportsWithoutAbsolutePaths()
    {
        var root = CreateTempDir("determinism");
        try
        {
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(
                root,
                new GlbReferenceWorldFactory.WorldGenerationOptions(IncludeOptimizationRedundancy: true));

            var opts = new WorldValidationRunOptions { Groups = WorldValidationGroups.All };
            var json1 = WorldValidationRunner.Run(paths.IndexGlbPath, opts, TestContext.Current.CancellationToken).Report.ToJson();
            var json2 = WorldValidationRunner.Run(paths.IndexGlbPath, opts, TestContext.Current.CancellationToken).Report.ToJson();

            Assert.Equal(json1, json2);
            Assert.DoesNotContain(root, json1, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 18. Cancellation & resource disposal ----

    [Fact]
    public void Cancellation_ThrowsOperationCanceledAndLeaksNoResources()
    {
        var root = CreateTempDir("cancel");
        try
        {
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(root);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.Throws<OperationCanceledException>(() =>
                WorldValidationRunner.Run(paths.IndexGlbPath, new WorldValidationRunOptions(), cts.Token));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CancellationDuringPhysicsChecks_DisposesEveryCreatedPhysicsWorld()
    {
        var root = CreateTempDir("cancel-mid");
        try
        {
            var glb = WriteSyntheticRoomGlb(Path.Combine(root, "mid.glb"),
            [
                new("Point", Translation: new Vector3(0f, 0f, 0f), Extras: [ImportedExtraProperty.FromString("semanticId", "mid.point")])
            ]);

            var config = new WorldValidationConfig
            {
                Spatial = new SpatialValidationConfig
                {
                    Placements =
                    [
                        new PlacementRule { Id = "first", SemanticId = "mid.point" },
                        new PlacementRule { Id = "second", SemanticId = "mid.point" }
                    ]
                }
            };

            using var cts = new CancellationTokenSource();
            var events = new List<string>();
            var options = new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Physics,
                Config = config,
                PhaseObserver = e =>
                {
                    events.Add(e);
                    if (e.StartsWith("physics-created:", StringComparison.Ordinal))
                        cts.Cancel();
                }
            };

            Assert.Throws<OperationCanceledException>(() => WorldValidationRunner.Run(glb, options, cts.Token));

            var created = events.Count(e => e.StartsWith("physics-created:", StringComparison.Ordinal));
            var disposed = events.Count(e => e.StartsWith("physics-disposed:", StringComparison.Ordinal));
            Assert.Equal(1, created);
            Assert.Equal(created, disposed);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConfigWithUnknownField_IsRejectedAsInvalidInput()
    {
        var root = CreateTempDir("cfg-typo");
        try
        {
            var configPath = Path.Combine(root, "rules.json");
            File.WriteAllText(configPath, """{ "schemaVersion": 1, "spatial": { "placements": [ { "semanticIdd": "x" } ] } }""");
            Assert.Throws<JsonException>(() => WorldValidationConfig.Load(configPath));

            var world = WriteSyntheticRoomGlb(Path.Combine(root, "w.glb"), []);
            var (exit, _, _) = RunWorldToolCli("validate", world, "--config", configPath);
            Assert.Equal(WorldValidationExitCodes.InvalidArgumentsOrInput, exit);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- 19 & 20. Real CLI execution: invalid arguments & documented exit codes ----

    [Fact]
    public void RealCli_ReturnsDocumentedExitCodesAndWritesCiReport()
    {
        var root = CreateTempDir("cli");
        try
        {
            var validGlb = WriteSyntheticRoomGlb(Path.Combine(root, "valid_cli.glb"),
            [
                new("Anchor", Translation: new Vector3(0f, 0f, 0f), Extras: [ImportedExtraProperty.FromString("semanticId", "cli.anchor")])
            ]);
            var reportPath = Path.Combine(root, "out", "validation.json");

            // Exit 0: valid world
            var (exitOk, _, errOk) = RunWorldToolCli(
                "validate", validGlb,
                "--report", reportPath,
                "--require-ids");
            Assert.Equal(WorldValidationExitCodes.Success, exitOk);
            Assert.True(string.IsNullOrEmpty(errOk), errOk);
            Assert.True(File.Exists(reportPath));

            using (var doc = JsonDocument.Parse(File.ReadAllText(reportPath)))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
                Assert.Equal("world-validation", doc.RootElement.GetProperty("kind").GetString());
                Assert.Equal("passed", doc.RootElement.GetProperty("overallStatus").GetString());
            }

            // Exit 1: validation failure (truncated GLB)
            var badGlb = Path.Combine(root, "bad.glb");
            File.WriteAllBytes(badGlb, [1, 2, 3, 4]);
            var (exitFail, _, _) = RunWorldToolCli("validate", badGlb);
            Assert.Equal(WorldValidationExitCodes.ValidationFailed, exitFail);

            // Exit 1: warnings-as-errors on world with warnings
            var warnDir = Path.Combine(root, "warn");
            var warnPaths = GlbReferenceWorldFactory.WriteReferenceWorld(
                warnDir,
                new GlbReferenceWorldFactory.WorldGenerationOptions(IncludeOptimizationRedundancy: true));
            var (exitWarnFail, _, _) = RunWorldToolCli("validate", warnPaths.IndexGlbPath, "--warnings-as-errors", "--groups", "structure");
            Assert.Equal(WorldValidationExitCodes.ValidationFailed, exitWarnFail);

            // Exit 2: invalid CLI arguments (unknown option, bad group, non-positive max-diagnostics, missing file)
            var (exitUnknownFlag, _, _) = RunWorldToolCli("validate", validGlb, "--not-a-real-flag");
            Assert.Equal(WorldValidationExitCodes.InvalidArgumentsOrInput, exitUnknownFlag);

            var (exitBadGroup, _, _) = RunWorldToolCli("validate", validGlb, "--groups", "bogus");
            Assert.Equal(WorldValidationExitCodes.InvalidArgumentsOrInput, exitBadGroup);

            var (exitBadMax, _, _) = RunWorldToolCli("validate", validGlb, "--max-diagnostics", "0");
            Assert.Equal(WorldValidationExitCodes.InvalidArgumentsOrInput, exitBadMax);

            var (exitMissingFile, _, _) = RunWorldToolCli("validate", Path.Combine(root, "nope.glb"));
            Assert.Equal(WorldValidationExitCodes.InvalidArgumentsOrInput, exitMissingFile);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // ---- Bonus: Cooked manifest inconsistency & navigation filter restrictions ----

    [Fact]
    public async Task CookedManifestInconsistency_DetectsMissingRegionAndHashMismatch()
    {
        var token = TestContext.Current.CancellationToken;
        var root = CreateTempDir("cooked-bad");
        try
        {
            var srcDir = Path.Combine(root, "src");
            var cookedDir = Path.Combine(root, "cooked");
            var paths = GlbReferenceWorldFactory.WriteReferenceWorld(
                srcDir,
                new GlbReferenceWorldFactory.WorldGenerationOptions(IncludeOptimizationRedundancy: false));
            var cook = await GlbWorldPipeline.CookWorldAsync(paths.IndexGlbPath, cookedDir, cancellationToken: token);
            Assert.True(cook.Published);

            // Delete one cooked region file to simulate manifest/payload inconsistency
            var firstRegion = cook.WorldIndex!.Regions[0];
            File.Delete(cook.WorldIndex.ResolveSafePath(cookedDir, firstRegion.PayloadRelativePath));

            var result = WorldValidationRunner.Run(cook.IndexPath!, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Structure
            }, token);

            Assert.False(result.Report.Passed);
            Assert.Contains(result.Report.Diagnostics, d => d.Code == "COOKED_REGION_FILE_MISSING" && d.RegionId == firstRegion.RegionId);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NavigationAreaFilter_BlocksRouteThroughExcludedHazardArea()
    {
        var root = CreateTempDir("nav-filter");
        try
        {
            // Narrow bridge where the middle is marked as a Hazard area volume
            var glb = WriteSyntheticRoomGlb(
                Path.Combine(root, "bridge.glb"),
                extraNodes:
                [
                    new("Start", Translation: new Vector3(0f, 0f, -6f), Extras: [ImportedExtraProperty.FromString("semanticId", "bridge.start")]),
                    new("End", Translation: new Vector3(0f, 0f, 6f), Extras: [ImportedExtraProperty.FromString("semanticId", "bridge.end")]),
                    new("HazardZone", MeshIndex: 1, Translation: new Vector3(0f, 0.25f, 0f), Extras:
                    [
                        ImportedExtraProperty.FromString("semanticId", "zone.lava"),
                        ImportedExtraProperty.FromString("role", "hazard_zone"),
                        ImportedExtraProperty.FromBoolean("collision", false)
                    ])
                ],
                extraMeshes: [CreateBoxMesh("HazardVolume", new Vector3(4f, 1.0f, 4f))],
                floorSizeX: 3f,
                floorSizeZ: 16f);

            var config = new WorldValidationConfig
            {
                Navigation = new NavigationValidationConfig
                {
                    AreaMappings = [new NavAreaMappingRule { Role = "hazard_zone", Area = "hazard", PaddingMeters = 0.5f }],
                    Filters = new Dictionary<string, NavFilterRule>(StringComparer.Ordinal)
                    {
                        ["no_hazards"] = new NavFilterRule { IncludeFlags = ["all"], ExcludeFlags = ["hazard"] }
                    },
                    Routes =
                    [
                        new NavRouteRule
                        {
                            Id = "cross_bridge_safely",
                            FromSemanticId = "bridge.start",
                            ToSemanticId = "bridge.end",
                            Filter = "no_hazards"
                        }
                    ]
                }
            };

            var res = WorldValidationRunner.Run(glb, new WorldValidationRunOptions
            {
                Groups = WorldValidationGroups.Navigation,
                Config = config
            }, TestContext.Current.CancellationToken);

            Assert.False(res.Report.Passed);
            Assert.Contains(res.Report.Diagnostics, d => d.Code == "SPATIAL_UNREACHABLE" && d.ElementId == "cross_bridge_safely");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
