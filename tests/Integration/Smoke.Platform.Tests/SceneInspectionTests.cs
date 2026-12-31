using Smoke.Platform.Tests.VisualTesting;
using Smoke.Navigation;
using Smoke.Physics;
using Smoke.Camera;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Inspection;
using Smoke.Mathematics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SceneInspectionTests
{
    private sealed class SideEffectProbeGame : Game
    {
        public Entity Target { get; private set; }
        public int UpdateCalls { get; private set; }
        public int DrawCalls { get; private set; }
        public GameScene ActiveScene => Scene;
        public FollowCameraController ActiveCamera => Camera;

        protected override void Load()
        {
            Target = Scene.Add(Primitives.Box(new(2f, 2f, 2f)), new(1f, 2f, -5f));
            Camera.Follow(Target);
            Camera.Yaw = 0.25f;
            Camera.Pitch = -0.35f;
            Camera.Distance = 9f;
            Camera.TargetOffset = new(0f, 1f, -2f);
        }

        protected override void Update(float deltaTime) => UpdateCalls++;
        protected override void Draw(IViewportRenderer renderer) => DrawCalls++;
    }

    private static void AssertVectorNear(Vector3 expected, Vector3 actual, float tolerance = 1e-4f)
    {
        Assert.InRange(MathF.Abs(actual.X - expected.X), 0f, tolerance);
        Assert.InRange(MathF.Abs(actual.Y - expected.Y), 0f, tolerance);
        Assert.InRange(MathF.Abs(actual.Z - expected.Z), 0f, tolerance);
    }

    private static void AssertBoxNear(Vector3 expectedMin, Vector3 expectedMax, BoundingBox3? actual, float tolerance = 1e-4f)
    {
        Assert.NotNull(actual);
        AssertVectorNear(expectedMin, actual.Value.Min, tolerance);
        AssertVectorNear(expectedMax, actual.Value.Max, tolerance);
    }

    [Fact]
    public void EmptySceneProducesValidSnapshotBeforeAndAfterSeal()
    {
        var scene = new GameScene();

        var unsealed = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Scenario = "empty-scene",
            Checkpoint = "before-seal"
        });

        Assert.Equal(InspectionStatus.Passed, unsealed.Status);
        Assert.False(unsealed.SceneIsSealed);
        Assert.False(scene.IsSealed);
        Assert.Equal(0, unsealed.Counts.TotalEntities);
        Assert.Equal(0, unsealed.Counts.ReportedEntities);
        Assert.Equal(0, unsealed.Counts.TotalParts);
        Assert.Empty(unsealed.Entities);
        Assert.Empty(unsealed.Issues);
        Assert.Null(unsealed.Camera);
        Assert.Null(unsealed.FrameIndex);
        Assert.Null(unsealed.SimulationStep);
        Assert.Null(unsealed.PresentedFrameIndex);

        scene.Seal();
        var afterSeal = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Scenario = "empty-scene",
            Checkpoint = "after-seal"
        });

        Assert.Equal(InspectionStatus.Passed, afterSeal.Status);
        Assert.True(afterSeal.SceneIsSealed);
        Assert.Empty(afterSeal.Entities);

        using var doc = JsonDocument.Parse(SceneInspectionJsonWriter.ToUtf8Bytes(afterSeal));
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("inspection", root.GetProperty("kind").GetString());
        Assert.Equal("passed", root.GetProperty("status").GetString());
        Assert.True(root.GetProperty("scene").GetProperty("isSealed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("camera").ValueKind);
        Assert.Equal(0, root.GetProperty("entities").GetArrayLength());
    }

    [Fact]
    public void TwoInstancesOfSameMeshReportIndependentWorldBoundsAndLocalIds()
    {
        var scene = new GameScene();
        var firstBox = scene.Add(Primitives.Box(new(2f, 4f, 6f)), new(1f, 2f, 3f));
        _ = scene.Add(Primitives.Sphere(1f), new(10f, 0f, 0f)); // Different batch interleaved between boxes.
        var secondBox = scene.Add(Primitives.Box(new(1f, 1f, 1f)), new(-5f, 0f, -4f));

        Assert.Same(Primitives.Box(new(2f, 4f, 6f)).Mesh, Primitives.Box(new(1f, 1f, 1f)).Mesh);

        var snapshot = SceneInspector.Capture(scene);

        Assert.Equal(InspectionStatus.Passed, snapshot.Status);
        Assert.Equal(3, snapshot.Counts.TotalEntities);
        Assert.Equal(3, snapshot.Counts.ReportedEntities);
        Assert.Equal(0, snapshot.Counts.NamedEntities);
        Assert.Equal(3, snapshot.Counts.UnnamedEntities);
        Assert.Equal(3, snapshot.Counts.TotalParts);

        // Unnamed keys follow append-only creation order, never batch order.
        Assert.Equal(["entity:0", "entity:1", "entity:2"], snapshot.Entities.Select(e => e.Id).ToArray());

        var e0 = snapshot.GetRequiredEntity("entity:0");
        Assert.Equal(EntityIdKind.Local, e0.IdKind);
        AssertVectorNear(firstBox.Position, e0.Position!.Value);
        AssertBoxNear(new(0f, 0f, 0f), new(2f, 4f, 6f), e0.BoundsWorld);

        var e2 = snapshot.GetRequiredEntity("entity:2");
        Assert.Equal(EntityIdKind.Local, e2.IdKind);
        AssertVectorNear(secondBox.Position, e2.Position!.Value);
        AssertBoxNear(new(-5.5f, -0.5f, -4.5f), new(-4.5f, 0.5f, -3.5f), e2.BoundsWorld);
    }

    [Fact]
    public void RotatedAndScaledRootMovesAttachmentsAndWorldBounds()
    {
        var scene = new GameScene();
        var root = scene.Add(Primitives.Box(new(4f, 1f, 1f)), new(10f, 0f, 0f));
        scene.Attach(root, Primitives.Cube(1f), new(2f, 0f, 0f));
        root.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        root.Scale = new(2f, 1f, 1f);

        var parts = SceneInspector.Capture(scene).GetRequiredEntity("entity:0").Parts;

        AssertBoxNear(new(9.5f, -0.5f, -4f), new(10.5f, 0.5f, 4f), parts[0].BoundsWorld);
        AssertVectorNear(new(10f, 0f, -4f), parts[1].WorldPosition!.Value);
        AssertBoxNear(new(9.5f, -0.5f, -5f), new(10.5f, 0.5f, -3f), parts[1].BoundsWorld);
    }

    [Fact]
    public void IndividualAndBatchPositionUpdatesAreReflectedWithoutCallingDraw()
    {
        var scene = new GameScene();
        var a = scene.Add(Primitives.Cube(2f), new(0f, 0f, 0f));
        var b = scene.Add(Primitives.Cube(1f), new(2f, 0f, 0f));
        var c = scene.Add(Primitives.Cube(1f), new(4f, 0f, 0f));

        var bindings = new[]
        {
            new EntityBinding("a", a),
            new EntityBinding("b", b),
            new EntityBinding("c", c)
        };

        // Pre-seal updates (individual and batch).
        a.Position = new(1f, 2f, 3f);
        scene.SetPositions([b, c], [new(5f, 1f, -2f), new(-3f, 4f, -6f)]);

        var beforeSeal = SceneInspector.Capture(scene, new SceneInspectionRequest { Bindings = bindings });
        Assert.False(scene.IsSealed);
        AssertVectorNear(new(1f, 2f, 3f), beforeSeal.GetRequiredEntity("a").Position!.Value);
        AssertBoxNear(new(0f, 1f, 2f), new(2f, 3f, 4f), beforeSeal.GetRequiredEntity("a").BoundsWorld);
        AssertVectorNear(new(5f, 1f, -2f), beforeSeal.GetRequiredEntity("b").Position!.Value);
        AssertBoxNear(new(4.5f, 0.5f, -2.5f), new(5.5f, 1.5f, -1.5f), beforeSeal.GetRequiredEntity("b").BoundsWorld);
        AssertVectorNear(new(-3f, 4f, -6f), beforeSeal.GetRequiredEntity("c").Position!.Value);
        AssertBoxNear(new(-3.5f, 3.5f, -6.5f), new(-2.5f, 4.5f, -5.5f), beforeSeal.GetRequiredEntity("c").BoundsWorld);

        // Post-seal updates without Initialize or Draw.
        scene.Seal();
        a.Position = new(-1f, 0f, -8f);
        scene.SetPositions([b, c], [new(10f, 2f, 0f), new(0f, 2f, -12f)]);

        var afterSeal = SceneInspector.Capture(scene, new SceneInspectionRequest { Bindings = bindings });
        Assert.True(afterSeal.SceneIsSealed);
        AssertVectorNear(new(-1f, 0f, -8f), afterSeal.GetRequiredEntity("a").Position!.Value);
        AssertBoxNear(new(-2f, -1f, -9f), new(0f, 1f, -7f), afterSeal.GetRequiredEntity("a").BoundsWorld);
        AssertVectorNear(new(10f, 2f, 0f), afterSeal.GetRequiredEntity("b").Position!.Value);
        AssertVectorNear(new(0f, 2f, -12f), afterSeal.GetRequiredEntity("c").Position!.Value);
    }

    [Fact]
    public void InvisibleEntityAndDisplacedAttachmentPreserveEntityCountAndExactBounds()
    {
        var scene = new GameScene();
        var root = scene.Add(Primitives.Box(new(2f, 1f, 4f)), new(1f, 2f, -5f));
        scene.Attach(root, Primitives.Box(new(1f, 2f, 1f)), new(3f, 0.5f, 1f));
        root.Visible = false;

        var snapshot = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Bindings = [new EntityBinding("rig", root)]
        });

        Assert.Equal(InspectionStatus.Passed, snapshot.Status);
        Assert.Equal(1, snapshot.Counts.TotalEntities);
        Assert.Equal(1, snapshot.Counts.ReportedEntities);
        Assert.Equal(0, snapshot.Counts.VisibleEntities);
        Assert.Equal(1, snapshot.Counts.HiddenEntities);
        Assert.Equal(1, snapshot.Counts.NamedEntities);
        Assert.Equal(0, snapshot.Counts.UnnamedEntities);
        Assert.Equal(2, snapshot.Counts.TotalParts);

        var rig = snapshot.GetRequiredEntity("rig");
        Assert.False(rig.Visible);
        Assert.False(rig.Visibility.DrawEnabled);
        Assert.Equal(OcclusionStatus.Unknown, rig.Visibility.Occlusion);
        Assert.Equal(2, rig.Parts.Count);

        // Primary part: center (1, 2, -5), half-size (1, 0.5, 2) => [0, 1.5, -7] .. [2, 2.5, -3]
        Assert.Equal("primary", rig.Parts[0].Role);
        AssertVectorNear(Vector3.Zero, rig.Parts[0].Offset);
        AssertVectorNear(new(1f, 2f, -5f), rig.Parts[0].WorldPosition!.Value);
        AssertBoxNear(new(0f, 1.5f, -7f), new(2f, 2.5f, -3f), rig.Parts[0].BoundsWorld);

        // Attachment: center (4, 2.5, -4), half-size (0.5, 1, 0.5) => [3.5, 1.5, -4.5] .. [4.5, 3.5, -3.5]
        Assert.Equal("attachment", rig.Parts[1].Role);
        AssertVectorNear(new(3f, 0.5f, 1f), rig.Parts[1].Offset);
        AssertVectorNear(new(4f, 2.5f, -4f), rig.Parts[1].WorldPosition!.Value);
        AssertBoxNear(new(3.5f, 1.5f, -4.5f), new(4.5f, 3.5f, -3.5f), rig.Parts[1].BoundsWorld);

        // Union bounds: [0, 1.5, -7] .. [4.5, 3.5, -3]
        AssertBoxNear(new(0f, 1.5f, -7f), new(4.5f, 3.5f, -3f), rig.BoundsWorld);
    }

    [Fact]
    public void DuplicateIdsDuplicateHandlesAbsentAndForeignEntitiesProduceActionableIssues()
    {
        var scene = new GameScene();
        var otherScene = new GameScene();
        var a = scene.Add(Primitives.Cube(), new(0f, 0f, 0f));
        var b = scene.Add(Primitives.Cube(), new(2f, 0f, 0f));
        var foreign = otherScene.Add(Primitives.Cube(), new(9f, 0f, 0f));

        var snapshot = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Bindings =
            [
                new("   ", a),
                new("ship", a),
                new("ship", b),
                new("alias", a),
                new("missing", default),
                new("foreign", foreign),
                new("entity:1", a), // Duplicate handle rejected before collision; bind to a new entity via colliding ID below.
            ]
        });

        Assert.Equal(InspectionStatus.Failed, snapshot.Status);
        Assert.Contains(snapshot.Issues, i => i.Code == "binding.invalid_id");
        Assert.Contains(snapshot.Issues, i => i.Code == "binding.duplicate_id" && i.EntityId == "ship");
        Assert.Contains(snapshot.Issues, i => i.Code == "binding.duplicate_entity" && i.EntityId == "alias");
        Assert.Contains(snapshot.Issues, i => i.Code == "entity.absent" && i.EntityId == "missing");
        Assert.Contains(snapshot.Issues, i => i.Code == "entity.foreign_scene" && i.EntityId == "foreign");

        // Verify local ID collision when a semantic ID claims another entity's generated ordinal key.
        var collisionSnapshot = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Bindings = [new("entity:0", b)]
        });
        Assert.Equal(InspectionStatus.Failed, collisionSnapshot.Status);
        Assert.Contains(collisionSnapshot.Issues, i => i.Code == "binding.local_id_collision" && i.EntityId == "entity:0");
        Assert.Equal(2, collisionSnapshot.Entities.Count);
        Assert.Equal(2, collisionSnapshot.Entities.Select(e => e.Id).Distinct(StringComparer.Ordinal).Count());

        using var doc = JsonDocument.Parse(SceneInspectionJsonWriter.ToUtf8Bytes(snapshot));
        Assert.Equal("failed", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(["entity:1", "ship"], snapshot.Entities.Select(e => e.Id).ToArray());
    }

    [Fact]
    public void UnknownIdQueriesAndFilteredSnapshotsReportMissingIdentifiers()
    {
        var scene = new GameScene();
        var ship = scene.Add(Primitives.Cube(), new(0f, 2f, -8f));
        var beacon = scene.Add(Primitives.Cube(), new(0f, 2f, -12f));
        var bindings = new[]
        {
            new EntityBinding("ship", ship),
            new EntityBinding("beacon", beacon)
        };

        var unknownOnly = SceneInspector.CaptureEntity(scene, "does-not-exist", new SceneInspectionRequest
        {
            Bindings = bindings
        });
        Assert.Equal(InspectionStatus.Failed, unknownOnly.Status);
        Assert.Equal(InspectionCaptureMode.Filtered, unknownOnly.CaptureMode);
        Assert.Equal(2, unknownOnly.Counts.TotalEntities);
        Assert.Equal(0, unknownOnly.Counts.ReportedEntities);
        Assert.Empty(unknownOnly.Entities);
        Assert.Contains(unknownOnly.Issues, i => i.Code == "query.unknown_id" && i.EntityId == "does-not-exist");

        var mixed = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Bindings = bindings,
            EntityIds = ["ship", "ship", "does-not-exist", " "]
        });
        Assert.Equal(InspectionStatus.Failed, mixed.Status);
        Assert.Single(mixed.Entities);
        Assert.Equal("ship", mixed.Entities[0].Id);
        Assert.Contains(mixed.Issues, i => i.Code == "query.duplicate_requested_id" && i.Severity == InspectionIssueSeverity.Warning);
        Assert.Contains(mixed.Issues, i => i.Code == "query.unknown_id" && i.EntityId == "does-not-exist");
        Assert.Contains(mixed.Issues, i => i.Code == "query.invalid_id");

        var full = SceneInspector.Capture(scene, new SceneInspectionRequest { Bindings = bindings });
        Assert.False(full.TryGetEntity("does-not-exist", out _));
        Assert.Throws<KeyNotFoundException>(() => full.GetRequiredEntity("does-not-exist"));

        var filteredFromSnapshot = full.CreateFiltered(["does-not-exist"]);
        Assert.Equal(InspectionStatus.Failed, filteredFromSnapshot.Status);
        Assert.Equal(InspectionCaptureMode.Filtered, filteredFromSnapshot.CaptureMode);
        Assert.Equal(2, filteredFromSnapshot.Counts.TotalEntities);
        Assert.Equal(0, filteredFromSnapshot.Counts.ReportedEntities);
        Assert.Contains(filteredFromSnapshot.Issues, i => i.Code == "query.unknown_id" && i.EntityId == "does-not-exist");
    }

    [Fact]
    public void CaptureBeforeAndAfterSealSnapshotStabilityAndNoSideEffects()
    {
        var game = new SideEffectProbeGame();
        var window = new GameWindow(game);
        try
        {
            var yawBefore = game.ActiveCamera.Yaw;
            var pitchBefore = game.ActiveCamera.Pitch;
            var distanceBefore = game.ActiveCamera.Distance;
            var offsetBefore = game.ActiveCamera.TargetOffset;
            var cameraPoseBefore = game.ActiveCamera.GetCamera();

            var bindings = new[] { new EntityBinding("target", game.Target) };
            var request = new SceneInspectionRequest
            {
                Scenario = "stability",
                Checkpoint = "check",
                FrameIndex = 0,
                SimulationStep = 0,
                Bindings = bindings,
                Camera = InspectionCameraInput.FromFollowCamera(game.ActiveCamera, new InspectionViewport(1280, 720))
            };

            var first = SceneInspector.Capture(game.ActiveScene, request);
            var second = SceneInspector.Capture(game.ActiveScene, request);
            var firstJson = SceneInspectionJsonWriter.ToJson(first);
            var secondJson = SceneInspectionJsonWriter.ToJson(second);

            Assert.Equal(firstJson, secondJson);
            Assert.Equal(0, game.UpdateCalls);
            Assert.Equal(0, game.DrawCalls);
            Assert.Equal(yawBefore, game.ActiveCamera.Yaw);
            Assert.Equal(pitchBefore, game.ActiveCamera.Pitch);
            Assert.Equal(distanceBefore, game.ActiveCamera.Distance);
            Assert.Equal(offsetBefore, game.ActiveCamera.TargetOffset);
            Assert.Equal(cameraPoseBefore, game.ActiveCamera.GetCamera());

            // Mutate live scene state and dispose the window; snapshot `first` must remain immutable.
            var target = game.Target;
            target.Position = new(99f, 50f, -200f);
            target.Visible = false;
            window.Dispose();

            Assert.Equal(firstJson, SceneInspectionJsonWriter.ToJson(first));
            AssertVectorNear(new(1f, 2f, -5f), first.GetRequiredEntity("target").Position!.Value);
            Assert.True(first.GetRequiredEntity("target").Visible);
        }
        finally
        {
            window.Dispose();
        }
    }

    [Fact]
    public void CameraAndFrustumDifferentiateVisibleFrustumAndOcclusion()
    {
        var scene = new GameScene();
        var insideVisible = scene.Add(Primitives.Cube(1f), new(0f, 2f, -10f));
        var insideHidden = scene.Add(Primitives.Cube(1f), new(0f, 2f, -10f));
        insideHidden.Visible = false;
        var behind = scene.Add(Primitives.Cube(1f), new(0f, 2f, 5f));

        // Camera looks down -Z with 60 deg vertical FOV and 16:9 viewport.
        // At depth 10, half-width = tan(30 deg) * 10 * (16 / 9) ≈ 10.2640.
        var halfWidthAt10 = MathF.Tan(MathF.PI / 6f) * 10f * (1280f / 720f);
        var partialRight = scene.Add(Primitives.Box(new(2f, 1f, 1f)), new(halfWidthAt10, 2f, -10f));
        var outsideRight = scene.Add(Primitives.Cube(1f), new(25f, 2f, -10f));
        var beyondFar = scene.Add(Primitives.Cube(1f), new(0f, 2f, -80f));

        var bindings = new[]
        {
            new EntityBinding("inside-visible", insideVisible),
            new EntityBinding("inside-hidden", insideHidden),
            new EntityBinding("behind", behind),
            new EntityBinding("partial-right", partialRight),
            new EntityBinding("outside-right", outsideRight),
            new EntityBinding("beyond-far", beyondFar)
        };

        var noCamera = SceneInspector.Capture(scene, new SceneInspectionRequest { Bindings = bindings });
        Assert.Equal(InspectionStatus.Passed, noCamera.Status);
        Assert.Null(noCamera.Camera);
        Assert.Equal(FrustumIntersection.Unknown, noCamera.GetRequiredEntity("inside-visible").Visibility.FrustumIntersection);
        Assert.Null(noCamera.GetRequiredEntity("inside-visible").Visibility.IntersectsFrustum);
        Assert.Equal(OcclusionStatus.Unknown, noCamera.GetRequiredEntity("inside-visible").Visibility.Occlusion);

        var camera = new Camera3D(new(0f, 2f, 0f), new(0f, 2f, -10f), Vector3.UnitY, MathF.PI / 3f, 0.5f, 50f);

        var noViewport = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Bindings = bindings,
            Camera = new InspectionCameraInput(camera, Viewport: null)
        });
        Assert.Equal(InspectionStatus.Passed, noViewport.Status);
        Assert.NotNull(noViewport.Camera);
        Assert.False(noViewport.Camera.FrustumAvailable);
        Assert.Null(noViewport.Camera.Projection.AspectRatio);
        Assert.Equal(FrustumIntersection.Unknown, noViewport.GetRequiredEntity("inside-visible").Visibility.FrustumIntersection);

        var withViewport = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Bindings = bindings,
            Camera = new InspectionCameraInput(camera, new InspectionViewport(1280, 720))
        });
        Assert.Equal(InspectionStatus.Passed, withViewport.Status);
        Assert.NotNull(withViewport.Camera);
        Assert.True(withViewport.Camera.FrustumAvailable);
        Assert.InRange(MathF.Abs(withViewport.Camera.Projection.AspectRatio!.Value - (1280f / 720f)), 0f, 1e-5f);

        var vis = withViewport.GetRequiredEntity("inside-visible").Visibility;
        Assert.True(vis.DrawEnabled);
        Assert.Equal(FrustumIntersection.Inside, vis.FrustumIntersection);
        Assert.True(vis.IntersectsFrustum);
        Assert.Equal(OcclusionStatus.Unknown, vis.Occlusion);

        var hiddenVis = withViewport.GetRequiredEntity("inside-hidden").Visibility;
        Assert.False(hiddenVis.DrawEnabled);
        Assert.Equal(FrustumIntersection.Inside, hiddenVis.FrustumIntersection);
        Assert.Equal(OcclusionStatus.Unknown, hiddenVis.Occlusion);

        Assert.Equal(FrustumIntersection.Outside, withViewport.GetRequiredEntity("behind").Visibility.FrustumIntersection);
        Assert.False(withViewport.GetRequiredEntity("behind").Visibility.IntersectsFrustum);

        Assert.Equal(FrustumIntersection.Partial, withViewport.GetRequiredEntity("partial-right").Visibility.FrustumIntersection);
        Assert.True(withViewport.GetRequiredEntity("partial-right").Visibility.IntersectsFrustum);

        Assert.Equal(FrustumIntersection.Outside, withViewport.GetRequiredEntity("outside-right").Visibility.FrustumIntersection);
        Assert.Equal(FrustumIntersection.Outside, withViewport.GetRequiredEntity("beyond-far").Visibility.FrustumIntersection);
    }

    [Fact]
    public void InvalidDataProducesEntityAndFieldDiagnosticsWithValidJson()
    {
        var scene = new GameScene();
        var overflow = scene.Add(Primitives.Cube(), new(3e38f, 0f, 0f));
        scene.Attach(overflow, Primitives.Cube(), new(3e38f, 0f, 0f));

        var badCamera = new Camera3D(
            Eye: new(float.NaN, 2f, 0f),
            Target: new(0f, 2f, -10f),
            Up: Vector3.UnitY,
            VerticalFovRadians: 0f,
            NearPlane: -1f,
            FarPlane: -2f);

        var snapshot = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Bindings = [new("overflow", overflow)],
            Camera = new InspectionCameraInput(badCamera, new InspectionViewport(0, 720))
        });

        Assert.Equal(InspectionStatus.Failed, snapshot.Status);

        var entity = snapshot.GetRequiredEntity("overflow");
        Assert.Null(entity.BoundsWorld);
        Assert.NotNull(entity.BoundsUnavailableReason);
        Assert.Equal(FrustumIntersection.Unknown, entity.Visibility.FrustumIntersection);

        Assert.Contains(snapshot.Issues, i => i.EntityId == "overflow" && i.TryGetDetail("field", out var f) && f.StringValue == "boundsWorld");
        Assert.Contains(snapshot.Issues, i => i.Code == "camera.invalid_field" && i.TryGetDetail("field", out var f) && f.StringValue == "camera.position");
        Assert.Contains(snapshot.Issues, i => i.Code == "camera.invalid_field" && i.TryGetDetail("field", out var f) && f.StringValue == "camera.projection.verticalFovRadians");
        Assert.Contains(snapshot.Issues, i => i.Code == "camera.invalid_field" && i.TryGetDetail("field", out var f) && f.StringValue == "camera.projection.nearPlane");
        Assert.Contains(snapshot.Issues, i => i.Code == "camera.invalid_field" && i.TryGetDetail("field", out var f) && f.StringValue == "camera.projection.farPlane");
        Assert.Contains(snapshot.Issues, i => i.Code == "camera.invalid_field" && i.TryGetDetail("field", out var f) && f.StringValue == "camera.projection.viewport");

        using var doc = JsonDocument.Parse(SceneInspectionJsonWriter.ToUtf8Bytes(snapshot));
        var entityJson = doc.RootElement.GetProperty("entities")[0];
        Assert.Equal(JsonValueKind.Null, entityJson.GetProperty("boundsWorld").ValueKind);
        Assert.Equal(JsonValueKind.String, entityJson.GetProperty("boundsUnavailableReason").ValueKind);
        Assert.False(doc.RootElement.GetProperty("camera").GetProperty("frustumAvailable").GetBoolean());

        var coincidentCamera = new Camera3D(
            Eye: new(0f, 2f, 0f),
            Target: new(0f, 2f, 0f),
            Up: Vector3.UnitY,
            VerticalFovRadians: MathF.PI / 3f,
            NearPlane: 0.1f,
            FarPlane: 100f);

        var coincidentSnapshot = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Bindings = [new("overflow", overflow)],
            Camera = new InspectionCameraInput(coincidentCamera, new InspectionViewport(1280, 720))
        });

        Assert.Equal(InspectionStatus.Failed, coincidentSnapshot.Status);
        Assert.NotNull(coincidentSnapshot.Camera);
        Assert.NotNull(coincidentSnapshot.Camera.Target);
        AssertVectorNear(new(0f, 2f, 0f), coincidentSnapshot.Camera.Target.Value);
        Assert.False(coincidentSnapshot.Camera.FrustumAvailable);
        Assert.Contains(coincidentSnapshot.Issues, i => i.Code == "camera.invalid_field" && i.TryGetDetail("field", out var f) && f.StringValue == "camera.target");
    }

    [Fact]
    public void JsonSerializationIsCultureIndependentAndDeterministicallyOrdered()
    {
        var scene = new GameScene();
        var zeta = scene.Add(Primitives.Cube(1.5f), new(1.25f, 2.5f, -3.75f));
        var alpha = scene.Add(Primitives.Cube(1.25f), new(-0.5f, 1.125f, -8.25f));
        var mid = scene.Add(Primitives.Cube(0.75f), new(0.125f, 0.25f, -12.5f));

        var snapshot = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Scenario = "beacon-flight",
            Checkpoint = "culture",
            Bindings =
            [
                new("zeta", zeta),
                new("mid", mid),
                new("alpha", alpha)
            ]
        });

        Assert.Equal(["alpha", "mid", "zeta"], snapshot.Entities.Select(e => e.Id).ToArray());

        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var invariantJson = SceneInspectionJsonWriter.ToJson(snapshot);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
            var ptBrJson = SceneInspectionJsonWriter.ToJson(snapshot);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var deDeJson = SceneInspectionJsonWriter.ToJson(snapshot);

            Assert.Equal(invariantJson, ptBrJson);
            Assert.Equal(invariantJson, deDeJson);
            Assert.Contains("-8.25", ptBrJson, StringComparison.Ordinal);
            Assert.Contains("\"+X\"", invariantJson, StringComparison.Ordinal);
            Assert.Contains("\"+Y\"", invariantJson, StringComparison.Ordinal);

            using var doc = JsonDocument.Parse(ptBrJson);
            var ids = doc.RootElement.GetProperty("entities").EnumerateArray()
                .Select(e => e.GetProperty("id").GetString())
                .ToArray();
            Assert.Equal(["alpha", "mid", "zeta"], ids);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void ArtifactPathValidationAndWriteToRunDirectory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"smoke-inspection-test-{Guid.NewGuid():N}");
        try
        {
            var expected = Path.Combine(tempRoot, "beacon-flight", "approach", "inspection", "inspection.json");
            Assert.Equal(expected, InspectionArtifactPaths.GetReportPath(tempRoot, "beacon-flight", "approach"));

            foreach (var bad in new[] { "", " ", ".", "..", "../escape", "a/b", "a\\b", "CON", "con.txt", "lead space", "trail ", "-dash", ".hidden" })
            {
                Assert.False(InspectionArtifactPaths.IsSafePathSegment(bad), $"Expected '{bad}' to be rejected.");
                Assert.Throws<ArgumentException>(() => InspectionArtifactPaths.GetReportPath(tempRoot, bad, "approach"));
                Assert.Throws<ArgumentException>(() => InspectionArtifactPaths.GetReportPath(tempRoot, "beacon-flight", bad));
            }

            var scene = new GameScene();
            var ship = scene.Add(Primitives.Cube(), new(0f, 2f, -8f));
            var snapshot = SceneInspector.Capture(scene, new SceneInspectionRequest
            {
                Scenario = "beacon-flight",
                Checkpoint = "approach",
                Bindings = [new("ship", ship)]
            });

            var writtenPath = SceneInspectionJsonWriter.WriteToRunDirectory(snapshot, tempRoot);
            Assert.Equal(expected, writtenPath);
            Assert.True(File.Exists(writtenPath));

            var bytes = File.ReadAllBytes(writtenPath);
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(bytes));
            Assert.Equal("inspection", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal("beacon-flight", doc.RootElement.GetProperty("scenario").GetString());
            Assert.Equal("approach", doc.RootElement.GetProperty("checkpoint").GetString());
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task BeaconFlightUsesOneCheckpointForSimulationInspectionAndSpatialRules()
    {
        var output = Environment.GetEnvironmentVariable("SMOKE_CHECKPOINT_RUN_DIR");
        var temporary = string.IsNullOrWhiteSpace(output);
        var tempRoot = temporary ? Path.Combine(Path.GetTempPath(), $"smoke-beacon-flight-{Guid.NewGuid():N}") : Path.GetFullPath(output!);
        if (!temporary)
            Assert.False(Directory.Exists(tempRoot), "Use a new checkpoint output directory.");
        var ct = TestContext.Current.CancellationToken;
        await using var session = await VisualBeaconFlightScene.ApproachAsync(ct);
        var game = session.Game;
        try
        {
            Assert.Equal(60, game.UpdateCalls);
            var bindings = new[]
            {
                new EntityBinding("ship", game.Ship),
                new EntityBinding("beacon", game.Beacon)
            };

            var viewport = new InspectionViewport(session.Window.FramebufferWidth, session.Window.FramebufferHeight);
            var request = new SceneInspectionRequest
            {
                Scenario = VisualBeaconFlightScene.ScenarioId,
                Checkpoint = VisualBeaconFlightScene.CheckpointApproach,
                FrameIndex = checked((long)session.FrameIndex),
                SimulationStep = checked((long)session.SimulationStep),
                PresentedFrameIndex = null,
                Bindings = bindings,
                EntityIds = ["ship", "beacon"],
                Camera = new InspectionCameraInput(VisualBeaconFlightScene.GameplayCamera, viewport)
            };

            // Restrict the report to gameplay entities.
            var snapshot = SceneInspector.Capture(game.World, request);
            Assert.Equal(InspectionStatus.Passed, snapshot.Status);
            Assert.Equal(0, game.DrawCallCount);
            Assert.Equal(10, snapshot.Counts.TotalEntities);
            Assert.Equal(2, snapshot.Counts.ReportedEntities);
            Assert.Equal(6, snapshot.Counts.TotalParts);
            Assert.Equal(["beacon", "ship"], snapshot.Entities.Select(e => e.Id).ToArray());

            var simulationPath = await session.ExportReportAsync(tempRoot, snapshot.Scenario, snapshot.Checkpoint, ct);
            var spatial = new SpatialValidation(snapshot, warningsAsErrors: true);
            spatial.Overlap("ship", "beacon");
            Assert.True(spatial.Passed);
            var spatialPath = spatial.WriteToRunDirectory(tempRoot);
            foreach (var path in new[] { simulationPath, spatialPath })
            {
                using var report = JsonDocument.Parse(File.ReadAllBytes(path));
                var data = report.RootElement;
                Assert.Equal(snapshot.Scenario, data.GetProperty("scenario").GetString());
                Assert.Equal(snapshot.Checkpoint, data.GetProperty("checkpoint").GetString());
                Assert.Equal(snapshot.FrameIndex, data.GetProperty("frameIndex").GetInt64());
                Assert.Equal(snapshot.SimulationStep, data.GetProperty("simulationStep").GetInt64());
                Assert.Equal("passed", data.GetProperty("status").GetString());
            }

            var marker = game.Beacon;
            var target = marker.Position;
            marker.Position = game.Ship.Position;
            var blocked = new SpatialValidation(SceneInspector.Capture(game.World, request), warningsAsErrors: true);
            blocked.Overlap("ship", "beacon");
            blocked.Overlap("beacon", "ship");
            Assert.False(blocked.Passed);
            Assert.Equal("SPATIAL_OVERLAP", Assert.Single(blocked.Issues).Code);
            var invalidPath = blocked.WriteToRunDirectory(Path.Combine(tempRoot, "negative-control"));
            using var failure = JsonDocument.Parse(File.ReadAllBytes(invalidPath));
            Assert.Equal("failed", failure.RootElement.GetProperty("status").GetString());
            Assert.Equal("SPATIAL_OVERLAP", failure.RootElement.GetProperty("issues")[0].GetProperty("code").GetString());
            marker.Position = target;
            var restored = new SpatialValidation(SceneInspector.Capture(game.World, request), warningsAsErrors: true);
            restored.Overlap("ship", "beacon");
            Assert.True(restored.Passed);

            var evaluation = EvaluateApproachFromSnapshot(snapshot);
            Assert.True(evaluation.ShipFound);
            Assert.True(evaluation.BeaconFound);
            Assert.InRange(MathF.Abs(evaluation.ShipZ - (-8f)), 0f, 1e-3f);
            Assert.InRange(MathF.Abs(evaluation.BeaconZ - (-12f)), 0f, 1e-3f);
            Assert.InRange(MathF.Abs(evaluation.DistanceToBeacon - 4f), 0f, 1e-3f);
            Assert.True(evaluation.ShipDrawEnabled);
            Assert.NotNull(evaluation.ShipBounds);
            Assert.Equal(FrustumIntersection.Inside, evaluation.ShipFrustum);
            Assert.Equal(FrustumIntersection.Inside, evaluation.BeaconFrustum);

            // Persist and verify JSON as an AI agent reads it.
            var reportPath = SceneInspectionJsonWriter.WriteToRunDirectory(snapshot, tempRoot);
            using var doc = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("inspection", root.GetProperty("kind").GetString());
            Assert.Equal("beacon-flight", root.GetProperty("scenario").GetString());
            Assert.Equal("approach", root.GetProperty("checkpoint").GetString());
            Assert.Equal(60, root.GetProperty("frameIndex").GetInt64());
            Assert.Equal(60, root.GetProperty("simulationStep").GetInt64());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("presentedFrameIndex").ValueKind);
            Assert.Equal("passed", root.GetProperty("status").GetString());
            Assert.Equal(0, root.GetProperty("issues").GetArrayLength());

            var entities = root.GetProperty("entities");
            Assert.Equal(2, entities.GetArrayLength());
            Assert.Equal("beacon", entities[0].GetProperty("id").GetString());
            Assert.InRange(MathF.Abs(entities[0].GetProperty("position")[2].GetSingle() - (-12f)), 0f, 1e-3f);
            Assert.Equal("ship", entities[1].GetProperty("id").GetString());
            Assert.InRange(MathF.Abs(entities[1].GetProperty("position")[2].GetSingle() - (-8f)), 0f, 1e-3f);

            // Filtered query by semantic id.
            var filtered = SceneInspector.CaptureEntity(game.World, "ship", request);
            Assert.Equal(InspectionStatus.Passed, filtered.Status);
            Assert.Equal(InspectionCaptureMode.Filtered, filtered.CaptureMode);
            Assert.Equal(10, filtered.Counts.TotalEntities);
            Assert.Equal(1, filtered.Counts.ReportedEntities);
            Assert.Single(filtered.Entities);
            Assert.Equal("ship", filtered.Entities[0].Id);
        }
        finally
        {
            if (temporary && Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SpatialRulesCheckContactsContainmentGroundAndClearance()
    {
        var scene = new GameScene();
        var snapshot = SceneInspector.Capture(scene, new SceneInspectionRequest { Scenario = "room", Checkpoint = "entry" });
        var checks = new SpatialValidation(snapshot);
        var body = new BoundingBox3(new(-1, 0, -1), new(1, 2, 1));
        checks.Spawn("player", body, "floor", new(new(-2, -1, -2), new(2, 0, 2)));
        checks.Spawn("player", body, "player", body);
        checks.Spawn("player", body, "plane", new(Vector3.One, Vector3.One));
        checks.Spawn("player", body, "lip", new(new(-1), new(.5f, .01f, .5f)), .02f);
        checks.Clearance("door", new(1, 2), new(.75f, 2), new(.25f, 0));
        using var world = new PhysicsWorld(Vector3.Zero);
        world.AddStaticBox(new(8, 1, 8), new(0, -.5f, 0));
        Assert.True(world.Raycast(Vector3.UnitY, -Vector3.UnitY, 2, CollisionLayer.WorldStatic, out var hit));
        checks.Ground("player", Vector3.Zero, hit.Position.Y, .001f, .001f);
        checks.Ground("slope", new(1, .5f, 0), .5f, 0, 0);
        Assert.Empty(checks.Issues);
        checks.Spawn("player", body, "post", new(new(-.1f, .5f, -.1f), new(.1f, 1, .1f)));
        checks.Ground("low", new(0, -.3f, 0), 0, .1f, .1f);
        checks.Ground("high", Vector3.UnitY, 0, .1f, .1f);
        checks.Clearance("door", new(1, 2), new(1, 2.1f), default);
        Assert.False(checks.Passed);
        Assert.Equal(["SPATIAL_CLEARANCE", "SPATIAL_EMBEDDED", "SPATIAL_GROUND_GAP", "SPATIAL_SPAWN_BLOCKED"],
            checks.Issues.Select(issue => issue.Code).ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => checks.Ground("bad", default, float.NaN, 0, 0));
        var unavailable = new SpatialValidation(snapshot);
        unavailable.Ground("floor", default, null, 0, 0, required: false);
        unavailable.Overlap("a", "b", excludeReason: "Nested visual parts");
        Assert.Equal(InspectionStatus.Skipped, unavailable.Status);
        unavailable.Ground("floor", default, null, 0, 0);
        Assert.False(unavailable.Passed);
    }

    [Fact]
    public void SpatialRoutesRequireProjectionAndACompleteNavigationPath()
    {
        var snapshot = SceneInspector.Capture(new GameScene(), new SceneInspectionRequest { Scenario = "islands", Checkpoint = "start" });
        var geometry = new NavMeshGeometryBuilder();
        geometry.AddBox(new(0, -.5f, 0), new(10, 1, 10), Quaternion.Identity);
        geometry.AddBox(new(20, -.5f, 0), new(10, 1, 10), Quaternion.Identity);
        var query = NavMeshWorld.BuildSolo(geometry, NavMeshBuildSettings.HumanoidDefault).CreateQuery();
        var checks = new SpatialValidation(snapshot);
        checks.Route("local", query, default, new(2, 0, 2), 1);
        Assert.Empty(checks.Issues);
        checks.Route("island", query, default, new(20, 0, 0), 1);
        Assert.Equal("SPATIAL_UNREACHABLE", Assert.Single(checks.Issues).Code);
        checks.Route("outside", query, default, new(10, 0, 0), 1);
        Assert.Contains(checks.Issues, i => i.Message.Contains("goal_projection", StringComparison.Ordinal));
        checks.Route("missing", null, default, Vector3.One, 1);
        Assert.Contains(checks.Issues, i => i.Code == "SPATIAL_INCONCLUSIVE");
        Assert.False(checks.Passed);
    }

    private readonly record struct SpatialSnapshotReadout(
        bool ShipFound,
        bool BeaconFound,
        float ShipZ,
        float BeaconZ,
        float DistanceToBeacon,
        bool ShipDrawEnabled,
        BoundingBox3? ShipBounds,
        FrustumIntersection ShipFrustum,
        FrustumIntersection BeaconFrustum);

    private static SpatialSnapshotReadout EvaluateApproachFromSnapshot(SceneInspectionSnapshot snapshot)
    {
        if (!snapshot.TryGetEntity("ship", out var ship) || ship is null || ship.Position is not { } shipPos)
            return default;
        if (!snapshot.TryGetEntity("beacon", out var beacon) || beacon is null || beacon.Position is not { } beaconPos)
            return default;

        return new SpatialSnapshotReadout(
            ShipFound: true,
            BeaconFound: true,
            ShipZ: shipPos.Z,
            BeaconZ: beaconPos.Z,
            DistanceToBeacon: Vector3.Distance(shipPos, beaconPos),
            ShipDrawEnabled: ship.Visibility.DrawEnabled,
            ShipBounds: ship.BoundsWorld,
            ShipFrustum: ship.Visibility.FrustumIntersection,
            BeaconFrustum: beacon.Visibility.FrustumIntersection);
    }

    [Fact]
    public void GameSceneReadSurfaceValidatesArgumentsAndPreservesDirtyQueue()
    {
        var scene = new GameScene();
        var other = new GameScene();
        var first = scene.Add(Primitives.Cube(), new(0f, 0f, 0f));
        scene.Attach(first, Primitives.Sphere(0.5f), new(0f, 1f, 0f));
        var second = scene.Add(Primitives.Cube(), new(2f, 0f, 0f));
        var foreign = other.Add(Primitives.Cube(), new(5f, 0f, 0f));

        Assert.False(default(Entity).IsValid);
        Assert.True(first.IsValid);
        var firstCopy = first;
        Assert.True(first == firstCopy);
        Assert.True(first != second);
        Assert.False(scene.Contains(default));
        Assert.False(scene.Contains(foreign));
        Assert.True(scene.Contains(first));

        Assert.Throws<ArgumentException>(() => scene.CopyEntities(new Entity[1]));
        Assert.Throws<ArgumentException>(() => scene.GetPartCount(default));
        Assert.Throws<ArgumentException>(() => scene.GetPartCount(foreign));
        Assert.Throws<ArgumentException>(() => scene.CopyParts(default, new EntityPart[1]));
        Assert.Throws<ArgumentException>(() => scene.CopyParts(foreign, new EntityPart[1]));
        Assert.Throws<ArgumentException>(() => scene.CopyParts(first, new EntityPart[1]));

        var renderer = new DirtyProbeRenderer();
        scene.Initialize(renderer);
        first.Position = new(4f, 0f, -2f);

        var snapshot = SceneInspector.Capture(scene, new SceneInspectionRequest
        {
            Bindings = [new("first", first), new("second", second)]
        });
        Assert.Equal(InspectionStatus.Passed, snapshot.Status);
        AssertVectorNear(new(4f, 0f, -2f), snapshot.GetRequiredEntity("first").Position!.Value);
        Assert.Empty(renderer.Updates);

        scene.Draw(renderer);
        Assert.Equal(2, renderer.Updates.Count);
    }

    private sealed class DirtyProbeRenderer : IViewportRenderer
    {
        private int _nextBatchId = 1;
        public List<(MeshBatchHandle Handle, int Index, ViewportMeshInstance Instance)> Updates { get; } = [];
        public string DeviceName => "DirtyProbe";
        public uint Width => 1280;
        public uint Height => 720;
        public ulong PresentedFrameCount => 0;
        public string MeshName => string.Empty;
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
        public void SetLocalLights(ReadOnlySpan<LocalLight> lights) { }
        public void SetMesh(MeshData mesh, ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) { }
        public void SetMeshInstances(ReadOnlySpan<ViewportMeshInstance> instances, Vector3 boundsMin, Vector3 boundsMax) { }
        public void SetMeshInstance(int index, ViewportMeshInstance instance) { }
        public void SetFollowCamera(Vector3 target, float yaw, float pitch, float distance) { }
        public void SetCamera(in Camera3D camera) { }
        public void ClearCustomCamera() { }
        public MeshBatchHandle AddMeshBatch(MeshData mesh, ReadOnlySpan<ViewportMeshInstance> poses,
            ReadOnlyMemory<RgbaTextureImage> images = default, ReadOnlyMemory<MeshTexture> textures = default) => new(_nextBatchId++);
        public void SetMeshBatchInstance(MeshBatchHandle batch, int index, ViewportMeshInstance instance) =>
            Updates.Add((batch, index, instance));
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
