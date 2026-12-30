using Smoke.Hosting;
using Smoke.Inventory;
using Smoke.Mathematics;
using Smoke.Persistence;
using Smoke.Simulation;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class EquipmentAndUpgradesTests
{
    private const int AttrOutput = 1;
    private const int AttrEfficiency = 2;

    private static EquipmentCatalog BuildSyntheticToolCatalog()
    {
        // Generic 3D field tool with a base mount slot, a core slot, and a sub-slot provided by the rail-adapter part.
        EquipmentSlotDefinition[] slots =
        [
            new("core", Category: 1, SocketName: "socket_core", Matrix4x4.CreateTranslation(0, 1, 0)),
            new("mount", Category: 2, SocketName: "socket_mount", Matrix4x4.CreateTranslation(2, 0, 0)),
            new("aux", Category: 3, SocketName: "socket_aux", Matrix4x4.CreateTranslation(0, 0, 1), ParentSlotId: "mount", ProvidedByPartId: "rail-adapter"),
            new("unmounted-module", Category: 4, SocketName: null, Matrix4x4.Identity)
        ];

        EquipmentPartDefinition[] parts =
        [
            new("core-alpha", category: 1, [new(AttrOutput, AttributeModifierOperation.Additive, 10.0)]),
            new("core-beta", category: 1, [new(AttrOutput, AttributeModifierOperation.AdditivePercent, 0.5)], mutuallyExclusivePartIds: ["heavy-emitter"]),
            new("rail-adapter", category: 2, [new(AttrEfficiency, AttributeModifierOperation.Additive, 5.0)], providedSlotIds: ["aux"]),
            new("heavy-emitter", category: 2, [new(AttrOutput, AttributeModifierOperation.Additive, 25.0)], mutuallyExclusivePartIds: ["core-beta"]),
            new("aux-lens", category: 3, [new(AttrOutput, AttributeModifierOperation.Multiplicative, 1.2)], localTransform: Matrix4x4.CreateTranslation(0, 0, 0.5f)),
            new("internal-chip", category: 4, [new(AttrEfficiency, AttributeModifierOperation.Additive, 2.0)], requiredPartIds: ["core-alpha"])
        ];

        return new EquipmentCatalog(slots, parts);
    }

    [Fact]
    public void CatalogRejectsCyclesMissingReferencesAndExcessiveDepth()
    {
        // Cycle in parent slots.
        Assert.Throws<ArgumentException>(() => new EquipmentCatalog(
            [
                new("a", 1, null, Matrix4x4.Identity, ParentSlotId: "b"),
                new("b", 1, null, Matrix4x4.Identity, ParentSlotId: "a")
            ],
            []));

        // Missing prerequisite part.
        Assert.Throws<ArgumentException>(() => new EquipmentCatalog(
            [new("s", 1, null, Matrix4x4.Identity)],
            [new("p", 1, [], requiredPartIds: ["missing"])]));

        // Excessive depth (> maxAttachmentDepth=1).
        Assert.Throws<ArgumentException>(() => new EquipmentCatalog(
            [
                new("s0", 1, null, Matrix4x4.Identity),
                new("s1", 1, null, Matrix4x4.Identity, ParentSlotId: "s0"),
                new("s2", 1, null, Matrix4x4.Identity, ParentSlotId: "s1")
            ],
            [],
            maxAttachmentDepth: 1));
    }

    [Fact]
    public void ModularEquipmentHandlesPreviewTransactionsSubSlotsChainedTransformsAndTwoIndependentInstances()
    {
        var catalog = BuildSyntheticToolCatalog();
        AttributeDefinition[] baseAttrs =
        [
            new(AttrOutput, BaseValue: 100.0, MinValue: 0.0, MaxValue: 500.0),
            new(AttrEfficiency, BaseValue: 10.0, MinValue: 0.0, MaxValue: 100.0)
        ];

        var instA = new ModularEquipmentAssembly(catalog, baseAttrs);
        var instB = new ModularEquipmentAssembly(catalog, baseAttrs);
        var stash = new EquipmentStash(capacity: 3);
        stash.TryAdd("core-alpha");
        stash.TryAdd("rail-adapter");
        stash.TryAdd("aux-lens");

        // Sub-slot 'aux' unavailable until 'rail-adapter' is installed in 'mount'.
        Assert.False(instA.IsSlotAvailable("aux"));
        Assert.False(instA.PreviewInstall("aux", "aux-lens").IsValid);

        // Non-mutating preview of core-alpha: base 100 + 10 = 110.
        var prevCore = instA.PreviewInstall("core", "core-alpha");
        Assert.True(prevCore.IsValid);
        Assert.Equal(110.0, prevCore.ResultingAttributes[AttrOutput], precision: 6);
        Assert.Equal(100.0, instA.EvaluateAttribute(AttrOutput), precision: 6); // unchanged before commit!

        Assert.True(instA.TryCommitInstall(prevCore, stash));
        Assert.Equal(110.0, instA.EvaluateAttribute(AttrOutput), precision: 6);
        Assert.Equal(100.0, instB.EvaluateAttribute(AttrOutput), precision: 6); // instB completely independent!

        // Stale preview rejected after revision change.
        Assert.False(instA.TryCommitInstall(prevCore, stash));

        // Install rail-adapter -> unlocks aux -> install aux-lens: (100 + 10) * 1.2 = 132.
        Assert.True(instA.TryCommitInstall(instA.PreviewInstall("mount", "rail-adapter"), stash));
        Assert.True(instA.IsSlotAvailable("aux"));
        var prevAux = instA.PreviewInstall("aux", "aux-lens");
        Assert.True(prevAux.IsValid);
        Assert.Equal(132.0, prevAux.ResultingAttributes[AttrOutput], precision: 6);
        Assert.True(instA.TryCommitInstall(prevAux, stash));
        Assert.Equal(132.0, instA.EvaluateAttribute(AttrOutput), precision: 6);
        Assert.Equal(0, stash.TotalItems);

        // Removing 'mount' while 'aux' is occupied fails under RejectIfDependentsPresent.
        Assert.False(instA.TryRemove("mount", stash, DependentRemovalPolicy.RejectIfDependentsPresent));

        // Under CascadeToStash with a full stash (capacity 1, need 2 slots), entire transaction fails with zero mutation!
        var tinyStash = new EquipmentStash(capacity: 1);
        Assert.False(instA.TryRemove("mount", tinyStash, DependentRemovalPolicy.CascadeToStash));
        Assert.Equal(0, tinyStash.TotalItems);
        Assert.True(instA.TryGetInstalledPart("mount", out _));
        Assert.True(instA.TryGetInstalledPart("aux", out _));

        // Chained 3D attachment transforms with parent rotation (90 deg around Y) and uniform scale (2x).
        var parentWorld = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateRotationY(MathF.PI * 0.5f) * Matrix4x4.CreateTranslation(10, 0, 0);
        var resolved = new ResolvedAttachmentTransform[4];
        int count = instA.ResolveWorldTransforms(in parentWorld, resolved);
        Assert.Equal(3, count);

        // Find aux-lens: local (0,0,0.5) -> aux socket (0,0,1) -> mount socket (2,0,0) = (2, 0, 1.5) in parent local.
        // Scaled 2x => (4, 0, 3); rotated +90 deg Y => (3, 0, -4); translated +(10,0,0) => (13, 0, -4).
        var auxWorld = resolved.ToArray().Single(r => r.SlotId == "aux").WorldMatrix.Translation;
        Assert.InRange(auxWorld.X, 12.99f, 13.01f);
        Assert.InRange(auxWorld.Y, -0.01f, 0.01f);
        Assert.InRange(auxWorld.Z, -4.01f, -3.99f);

        // Cascade removal to stash with sufficient capacity returns both parts and restores output to 110 exactly (zero drift).
        Assert.True(instA.TryRemove("mount", stash, DependentRemovalPolicy.CascadeToStash));
        Assert.Equal(1, stash.GetCount("rail-adapter"));
        Assert.Equal(1, stash.GetCount("aux-lens"));
        Assert.Equal(110.0, instA.EvaluateAttribute(AttrOutput), precision: 6);
    }

    [Fact]
    public void PermanentUpgradesValidateDagCombineWithRemovablePartsAndPersistInCheckpoints()
    {
        // Reject cycle in upgrade graph.
        Assert.Throws<ArgumentException>(() => new UpgradeGraph([
            new("u1", 1, [10], [], prerequisiteNodeIds: ["u2"]),
            new("u2", 1, [10], [], prerequisiteNodeIds: ["u1"])
        ]));

        var catalog = BuildSyntheticToolCatalog();
        AttributeDefinition[] baseAttrs = [new(AttrOutput, 100.0), new(AttrEfficiency, 10.0)];
        var assembly = new ModularEquipmentAssembly(catalog, baseAttrs);
        var graph = new UpgradeGraph([
            new("tier-1", maxLevel: 2, levelCosts: [50, 100], perLevelModifiers: [new(AttrOutput, AttributeModifierOperation.Additive, 20.0)]),
            new("tier-2", maxLevel: 1, levelCosts: [150], perLevelModifiers: [new(AttrOutput, AttributeModifierOperation.AdditivePercent, 0.25)], prerequisiteNodeIds: ["tier-1"])
        ]);
        var upgrades = new EquipmentUpgradeTracker(graph);

        int balance = 200;
        // Prerequisite tier-1 not yet unlocked -> tier-2 preview fails.
        Assert.False(upgrades.PreviewUpgrade("tier-2", balance, assembly).IsValid);

        // Preview and commit tier-1 level 1 (cost 50 -> balance 150, output 120).
        var p1 = upgrades.PreviewUpgrade("tier-1", balance, assembly);
        Assert.True(p1.IsValid);
        Assert.Equal(120.0, p1.ResultingAttributes[AttrOutput], precision: 6);
        Assert.True(upgrades.TryCommitUpgrade(p1, ref balance, assembly));
        Assert.Equal(150, balance);
        Assert.Equal(120.0, assembly.EvaluateAttribute(AttrOutput), precision: 6);

        // Repeated commit with same preview is rejected (stale revision) without deducting balance.
        Assert.False(upgrades.TryCommitUpgrade(p1, ref balance, assembly));
        Assert.Equal(150, balance);

        // Install removable part core-alpha (+10) -> 130, then remove it -> permanent upgrade (+20) remains (120)!
        Assert.True(assembly.TryCommitInstall(assembly.PreviewInstall("core", "core-alpha")));
        Assert.Equal(130.0, assembly.EvaluateAttribute(AttrOutput), precision: 6);
        Assert.True(assembly.TryRemove("core"));
        Assert.Equal(120.0, assembly.EvaluateAttribute(AttrOutput), precision: 6);

        // Checkpoint round-trip preserves both installed parts and permanent upgrades!
        Assert.True(assembly.TryCommitInstall(assembly.PreviewInstall("core", "core-alpha")));
        var stageCatalog = new StageCatalog([new StageDefinition("hub", [new("spawn", Vector3.Zero, Quaternion.Identity)])], []);
        var cp = new CheckpointCoordinator(stageCatalog, "hub", "spawn");
        cp.RegisterParticipant(assembly);
        cp.RegisterParticipant(upgrades);
        byte[] saved = cp.CaptureBytes();

        // Restore into fresh instances.
        var assembly2 = new ModularEquipmentAssembly(catalog, baseAttrs);
        var upgrades2 = new EquipmentUpgradeTracker(graph);
        var cp2 = new CheckpointCoordinator(stageCatalog, "hub", "spawn");
        cp2.RegisterParticipant(assembly2);
        cp2.RegisterParticipant(upgrades2);
        cp2.RestoreBytes(saved);
        upgrades2.ApplyToAssembly(assembly2);

        Assert.Equal(1, upgrades2.GetLevel("tier-1"));
        Assert.True(assembly2.TryGetInstalledPart("core", out var restoredPart) && restoredPart == "core-alpha");
        Assert.Equal(130.0, assembly2.EvaluateAttribute(AttrOutput), precision: 6);
    }

    [Fact]
    public void EquipmentInspectionHeadlessLifecycleClampsCameraAndReleasesResources()
    {
        var inspection = new EquipmentInspectionController();
        inspection.FrameBounds(new BoundingBox3(new(-1, -1, -1), new(1, 1, 1)));
        inspection.Orbit(0.5f, 10f); // pitch clamped
        Assert.Equal(EquipmentInspectionController.DefaultMaxPitch, inspection.Pitch);
        inspection.Zoom(-1000f);
        Assert.Equal(inspection.MinDistance, inspection.Distance);
        inspection.Zoom(1000f);
        Assert.Equal(inspection.MaxDistance, inspection.Distance);
        Assert.False(inspection.HasExclusiveResources);
    }

    [Fact]
    public void EquipmentInspectionHandlesMultiSlotPreviewSwitchingExactVisibilityRestorationValidationAndRendererOwnership()
    {
        var renderer1 = new SceneResidencyControllerTests.TrackingRenderer();
        var renderer2 = new SceneResidencyControllerTests.TrackingRenderer();
        var inspection = new EquipmentInspectionController();

        // Occupy coincident MeshBatchHandle(1) on renderer2.
        var foreignScene = new GameScene();
        foreignScene.Add(Primitives.Cube(), new(5f, 0f, 0f));
        foreignScene.InitializeAdditive(renderer2);
        Assert.Single(renderer2.LiveBatches);

        Entity slotA = default;
        Entity slotB = default;
        inspection.Open(renderer1, new BoundingBox3(new(-1, -1, -1), new(1, 1, 1)), scene =>
        {
            slotA = scene.Add(Primitives.Cube(), new(-1f, 0f, 0f));
            slotB = scene.Add(Primitives.Cube(), new(1f, 0f, 0f));
            slotA.Visible = false;
            slotB.Visible = false;
            return new Dictionary<string, Entity>(StringComparer.Ordinal)
            {
                ["slot-a"] = slotA,
                ["slot-b"] = slotB
            };
        });
        Assert.True(inspection.IsOpen);
        Assert.True(inspection.HasExclusiveResources);
        Assert.Single(renderer1.LiveBatches);

        // 1. Two-slot switch: preview A then B must restore A to hidden; cancel must hide B.
        Assert.True(inspection.BeginPartPreview("slot-a", "part-a1"));
        Assert.True(slotA.Visible);
        Assert.False(slotB.Visible);

        Assert.True(inspection.BeginPartPreview("slot-b", "part-b1"));
        Assert.False(slotA.Visible);
        Assert.True(slotB.Visible);
        Assert.Equal("slot-b", inspection.PreviewSlotId);
        Assert.Equal("part-b1", inspection.PreviewPartId);

        // 2. Invalid partId / slotId must return false WITHOUT mutating active preview on slot-b.
        Assert.False(inspection.BeginPartPreview("slot-a", ""));
        Assert.False(inspection.BeginPartPreview("slot-a", "   "));
        Assert.False(inspection.BeginPartPreview("missing-slot", "part-x"));
        Assert.False(inspection.BeginPartPreview("", "part-x"));
        Assert.Equal("slot-b", inspection.PreviewSlotId);
        Assert.Equal("part-b1", inspection.PreviewPartId);
        Assert.False(slotA.Visible);
        Assert.True(slotB.Visible);

        // 3. Same-slot switch preserves original pre-preview visibility (false) on cancel.
        Assert.True(inspection.BeginPartPreview("slot-b", "part-b2"));
        Assert.Equal("slot-b", inspection.PreviewSlotId);
        Assert.Equal("part-b2", inspection.PreviewPartId);
        Assert.True(slotB.Visible);
        inspection.CancelPartPreview();
        Assert.False(slotA.Visible);
        Assert.False(slotB.Visible);
        Assert.Null(inspection.PreviewSlotId);
        Assert.Null(inspection.PreviewPartId);

        // 4. Already-confirmed part on slot-a stays visible if previewed again and cancelled, or switched away from.
        Assert.True(inspection.BeginPartPreview("slot-a", "part-a1"));
        inspection.ConfirmPartPreview();
        Assert.True(slotA.Visible);

        Assert.True(inspection.BeginPartPreview("slot-a", "part-a2"));
        Assert.True(slotA.Visible);
        inspection.CancelPartPreview();
        Assert.True(slotA.Visible); // exact previous visibility restored!

        Assert.True(inspection.BeginPartPreview("slot-a", "part-a3"));
        Assert.True(inspection.BeginPartPreview("slot-b", "part-b1"));
        Assert.True(slotA.Visible); // slot-a restored to confirmed visible!
        Assert.True(slotB.Visible);
        inspection.CancelPartPreview();
        Assert.True(slotA.Visible);
        Assert.False(slotB.Visible);

        // 5. Close(wrongRenderer) rejects before mutating state and never discards renderer2's coincident handle.
        Assert.Throws<InvalidOperationException>(() => inspection.Close(renderer2));
        Assert.True(inspection.IsOpen);
        Assert.True(inspection.HasExclusiveResources);
        Assert.Single(renderer1.LiveBatches);
        Assert.Single(renderer2.LiveBatches);

        // 6. Close() without renderer argument releases via owning renderer1.
        inspection.Close();
        Assert.False(inspection.IsOpen);
        Assert.False(inspection.HasExclusiveResources);
        Assert.Empty(renderer1.LiveBatches);
        Assert.Single(renderer2.LiveBatches);
        int closesAfterFirst = inspection.CloseCount;

        // 7. Double close is a safe no-op.
        inspection.Close();
        Assert.Equal(closesAfterFirst, inspection.CloseCount);

        // 8. Repeated open/close cycles across both renderers leave 0 leaked batches.
        for (int i = 0; i < 10; i++)
        {
            var r = (i % 2 == 0) ? renderer1 : renderer2;
            inspection.Open(r, new BoundingBox3(new(-1, -1, -1), new(1, 1, 1)), s =>
            {
                var e = s.Add(Primitives.Cube(), Vector3.Zero);
                return new Dictionary<string, Entity> { ["slot-a"] = e };
            });
            inspection.Close();
        }
        Assert.Empty(renderer1.LiveBatches);
        Assert.Single(renderer2.LiveBatches); // only foreignScene remains!
        foreignScene.ReleaseRendererResources(renderer2);
        Assert.Empty(renderer2.LiveBatches);
    }

    [Fact]
    public void ModularEquipmentReadStateRejectsDuplicatesAndIncompatibleAssembliesAndRollsBackCheckpoint()
    {
        var catalog = BuildSyntheticToolCatalog();
        AttributeDefinition[] baseAttrs =
        [
            new(AttrOutput, BaseValue: 100.0, MinValue: 0.0, MaxValue: 500.0),
            new(AttrEfficiency, BaseValue: 10.0, MinValue: 0.0, MaxValue: 100.0)
        ];

        var assembly = new ModularEquipmentAssembly(catalog, baseAttrs);
        Assert.True(assembly.TryCommitInstall(assembly.PreviewInstall("core", "core-alpha")));
        uint initialRev = assembly.Revision;
        double initialOutput = assembly.EvaluateAttribute(AttrOutput);

        static byte[] EncodePairs(params (string Slot, string Part)[] pairs)
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(pairs.Length);
                foreach (var (s, p) in pairs)
                {
                    bw.Write(s);
                    bw.Write(p);
                }
            }
            return ms.ToArray();
        }

        void AssertReadRejected(params (string Slot, string Part)[] pairs)
        {
            byte[] payload = EncodePairs(pairs);
            using var ms = new MemoryStream(payload);
            using var br = new BinaryReader(ms);
            Assert.Throws<InvalidDataException>(() => assembly.ReadState(br, 1));
            Assert.Equal(1, assembly.InstalledCount);
            Assert.True(assembly.TryGetInstalledPart("core", out var p) && p == "core-alpha");
            Assert.Equal(initialRev, assembly.Revision);
            Assert.Equal(initialOutput, assembly.EvaluateAttribute(AttrOutput), precision: 6);
        }

        // 1. Duplicate slot key rejected before mutation.
        AssertReadRejected(("core", "core-alpha"), ("core", "core-beta"));
        // 2. Known slot + known part with mismatched category rejected.
        AssertReadRejected(("core", "rail-adapter"));
        // 3. Known mutually exclusive parts (core-beta + heavy-emitter) rejected.
        AssertReadRejected(("core", "core-beta"), ("mount", "heavy-emitter"));
        // 4. Known part missing required dependency (internal-chip requires core-alpha) rejected.
        AssertReadRejected(("unmounted-module", "internal-chip"));
        // 5. Known sub-slot occupied without provider part (aux without rail-adapter in mount) rejected.
        AssertReadRejected(("aux", "aux-lens"));
        AssertReadRejected(("mount", "heavy-emitter"), ("aux", "aux-lens"));

        // 6. Valid assembly serialized in arbitrary/reverse order (sub-slot before parent, dependent before required) succeeds!
        byte[] validReversePayload = EncodePairs(
            ("aux", "aux-lens"),
            ("unmounted-module", "internal-chip"),
            ("mount", "rail-adapter"),
            ("core", "core-alpha"));
        using (var ms = new MemoryStream(validReversePayload))
        using (var br = new BinaryReader(ms))
            assembly.ReadState(br, 1);

        Assert.Equal(4, assembly.InstalledCount);
        Assert.Equal(132.0, assembly.EvaluateAttribute(AttrOutput), precision: 6);
        Assert.Equal(17.0, assembly.EvaluateAttribute(AttrEfficiency), precision: 6);

        // 7. Checkpoint restore with invalid equipment combination rolls back ALL participants!
        var stageCatalog = new StageCatalog([
            new StageDefinition("hub", [new("spawn", Vector3.Zero, Quaternion.Identity)]),
            new StageDefinition("east", [new("gate", new(5, 0, 0), Quaternion.Identity)])
        ], []);

        var badRawParticipant = new RawSectionParticipant(
            "equipment.assembly",
            EncodePairs(("core", "core-beta"), ("mount", "heavy-emitter")));
        var siblingWriter = new RawSectionParticipant("sibling.state", BitConverter.GetBytes(777));

        var cpWriter = new CheckpointCoordinator(stageCatalog, "east", "gate");
        cpWriter.RegisterParticipant(siblingWriter);
        cpWriter.RegisterParticipant(badRawParticipant);
        byte[] poisonedCheckpoint = cpWriter.CaptureBytes();

        var liveSibling = new RawSectionParticipant("sibling.state", BitConverter.GetBytes(123));
        var cpReader = new CheckpointCoordinator(stageCatalog, "hub", "spawn");
        cpReader.RegisterParticipant(liveSibling);
        cpReader.RegisterParticipant(assembly);

        Assert.Throws<InvalidDataException>(() => cpReader.RestoreBytes(poisonedCheckpoint));
        Assert.Equal("hub", cpReader.StageId);
        Assert.Equal(123, BitConverter.ToInt32(liveSibling.Payload));
        Assert.Equal(4, assembly.InstalledCount);
        Assert.Equal(132.0, assembly.EvaluateAttribute(AttrOutput), precision: 6);
    }

    private sealed class RawSectionParticipant(string sectionId, byte[] initialPayload) : ISaveParticipant
    {
        public string SectionId { get; } = sectionId;
        public uint SchemaVersion => 1;
        public byte[] Payload { get; private set; } = initialPayload;

        public void WriteState(BinaryWriter writer) => writer.Write(Payload);

        public void ReadState(BinaryReader reader, uint schemaVersion)
        {
            Payload = reader.ReadBytes((int)(reader.BaseStream.Length - reader.BaseStream.Position));
        }
    }
}
