using Smoke.Core;
using Smoke.World;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class PersistentEntityRegistryTests
{
    [Fact]
    public void TransferOverflowPreservesRecordHandleAndRegionMembership()
    {
        var registry = new PersistentEntityRegistry<int>(2);
        var id = registry.AllocateId();
        Assert.Equal(EntityRegistrationStatus.Registered,
            registry.TryRegister(id, 1, 1, uint.MaxValue, out var handle));
        Assert.True(registry.TryGetRecord(handle, out var before));

        Assert.Throws<OverflowException>(() => registry.TryTransfer(id, 2));

        Assert.True(registry.TryGetRecord(handle, out var after));
        Assert.Equal(before, after);
        Assert.True(registry.TryGetHandle(id, out var current));
        Assert.Equal(handle, current);
        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.RegionCount);
        Assert.Equal(0, registry.GetRegionEntityCount(2));
        Span<PersistentEntityId> members = stackalloc PersistentEntityId[1];
        Assert.Equal(1, registry.CopyRegionEntities(1, members));
        Assert.Equal(id, members[0]);
    }

    private readonly record struct SyntheticChunkKey(int X, int Z);

    [Fact]
    public void StableKeyProducesDeterministicAuthoredIdSeparateFromSequentialIds()
    {
        var idA1 = PersistentEntityId.FromStableKey("region-a/gate-01");
        var idA2 = PersistentEntityId.FromStableKey("region-a/gate-01");
        var idB = PersistentEntityId.FromStableKey("region-b/gate-01");

        Assert.True(idA1.IsValid);
        Assert.Equal(idA1, idA2);
        Assert.NotEqual(idA1, idB);
        Assert.NotEqual(PersistentEntityId.Invalid, idA1);

        var registry = new PersistentEntityRegistry<string>(capacity: 8, StringComparer.Ordinal);
        var runtimeId = registry.AllocateId();
        Assert.True(runtimeId.IsValid);
        Assert.NotEqual(idA1, runtimeId);
        Assert.True(runtimeId.Value < (1UL << 63));
        Assert.True(idA1.Value >= (1UL << 63));

        Assert.Throws<ArgumentException>(() => PersistentEntityId.FromStableKey(ReadOnlySpan<char>.Empty));
        Assert.Throws<ArgumentException>(() => PersistentEntityId.FromStableKey("   "));
    }

    [Fact]
    public void ResolvesLogicalRecordWithoutAnySceneObjectAndDistinguishesUnloadedFromPermanentlyRemoved()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 8, StringComparer.Ordinal);
        var entityId = PersistentEntityId.FromStableKey("sector-1/beacon");

        // Invalid ID is explicitly classified as Invalid.
        Assert.Equal(EntityResolutionStatus.Invalid, registry.Resolve(PersistentEntityId.Invalid, out _));

        // Valid ID before region loads is NotLoaded (not PermanentlyRemoved).
        Assert.Equal(EntityResolutionStatus.NotLoaded, registry.Resolve(entityId, out _));
        Assert.False(registry.IsAlive(entityId));
        Assert.False(registry.IsPermanentlyRemoved(entityId));

        // Register without creating any GameScene or visual object.
        Assert.Equal(
            EntityRegistrationStatus.Registered,
            registry.TryRegister(entityId, "sector-1", out var handle));
        Assert.True(handle.IsValid);

        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(entityId, out var record));
        Assert.Equal(entityId, record.Id);
        Assert.Equal(handle, record.Handle);
        Assert.Equal("sector-1", record.OriginRegion);
        Assert.Equal("sector-1", record.CurrentRegion);
        Assert.Equal(0u, record.TransferCount);
        Assert.True(registry.TryGetRecord(handle, out var byHandle));
        Assert.Equal(record, byHandle);

        // Temporary unload transitions back to NotLoaded (and invalidates the temporary handle).
        Assert.True(registry.Unload(entityId));
        Assert.Equal(EntityResolutionStatus.NotLoaded, registry.Resolve(entityId, out _));
        Assert.False(registry.IsAlive(handle));
        Assert.False(registry.TryGetRecord(handle, out _));

        // Reloading an unloaded entity succeeds with a new temporary handle.
        Assert.Equal(
            EntityRegistrationStatus.Registered,
            registry.TryRegister(entityId, "sector-1", out var reloadedHandle));
        Assert.NotEqual(handle, reloadedHandle);
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(entityId, out _));

        // Permanent removal tombstones the ID and blocks resurrection.
        Assert.True(registry.RemovePermanently(entityId));
        Assert.False(registry.RemovePermanently(entityId)); // idempotent
        Assert.Equal(EntityResolutionStatus.PermanentlyRemoved, registry.Resolve(entityId, out _));
        Assert.True(registry.IsPermanentlyRemoved(entityId));
        Assert.False(registry.IsAlive(reloadedHandle));

        Assert.Equal(
            EntityRegistrationStatus.PermanentlyRemoved,
            registry.TryRegister(entityId, "sector-1", out var blockedHandle));
        Assert.Equal(SlotHandle.Invalid, blockedHandle);
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public void PermanentRemovalOfUnloadedEntityBlocksFutureRegistration()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 4, StringComparer.Ordinal);
        var removedBeforeLoad = PersistentEntityId.FromStableKey("sector-9/crate-42");

        Assert.Equal(EntityResolutionStatus.NotLoaded, registry.Resolve(removedBeforeLoad));
        Assert.True(registry.RemovePermanently(removedBeforeLoad));
        Assert.Equal(EntityResolutionStatus.PermanentlyRemoved, registry.Resolve(removedBeforeLoad));
        Assert.Equal(1, registry.PermanentlyRemovedCount);

        Span<PersistentEntityId> tombstones = stackalloc PersistentEntityId[1];
        Assert.Equal(1, registry.CopyPermanentlyRemovedIds(tombstones));
        Assert.Equal(removedBeforeLoad, tombstones[0]);

        Assert.Equal(
            EntityRegistrationStatus.PermanentlyRemoved,
            registry.TryRegister(removedBeforeLoad, "sector-9", out var handle));
        Assert.Equal(SlotHandle.Invalid, handle);
    }

    [Fact]
    public void DuplicateRegistrationIsRejectedInSameAndOtherRegionsWithoutMutatingState()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 4, StringComparer.Ordinal);
        var id = PersistentEntityId.FromStableKey("region-a/courier");

        Assert.Equal(
            EntityRegistrationStatus.Registered,
            registry.TryRegister(id, "region-a", out var originalHandle));

        // Duplicate in same region is rejected.
        Assert.Equal(
            EntityRegistrationStatus.DuplicateInSameRegion,
            registry.TryRegister(id, "region-a", out var dupSameHandle));
        Assert.Equal(SlotHandle.Invalid, dupSameHandle);

        // Transfer to region-b, then attempt to register again from region-a (e.g. origin region reload).
        Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(id, "region-b"));
        Assert.Equal(
            EntityRegistrationStatus.DuplicateInOtherRegion,
            registry.TryRegister(id, "region-a", out var dupOtherHandle));
        Assert.Equal(SlotHandle.Invalid, dupOtherHandle);

        // Existing record, handle, and region ownership remain untouched.
        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(0, registry.GetRegionEntityCount("region-a"));
        Assert.Equal(1, registry.GetRegionEntityCount("region-b"));
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(id, out var record));
        Assert.Equal(originalHandle, record.Handle);
        Assert.Equal("region-a", record.OriginRegion);
        Assert.Equal("region-b", record.CurrentRegion);
        Assert.Equal(1u, record.TransferCount);
    }

    [Fact]
    public void TransferPreservesDurableIdAndTemporaryHandleWhileUpdatingRegionMembership()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 4, StringComparer.Ordinal);
        var id = registry.AllocateId();

        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, "region-a", out var handle));

        // Transfer to same region is a no-op.
        Assert.Equal(EntityTransferStatus.AlreadyInRegion, registry.TryTransfer(id, "region-a"));
        Assert.Equal(EntityTransferStatus.AlreadyInRegion, registry.TryTransfer(handle, "region-a"));

        // Transfer A -> B -> C preserves handle and increments TransferCount.
        Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(id, "region-b"));
        Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(handle, "region-c"));

        Assert.Equal(0, registry.GetRegionEntityCount("region-a"));
        Assert.Equal(0, registry.GetRegionEntityCount("region-b"));
        Assert.Equal(1, registry.GetRegionEntityCount("region-c"));

        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(id, out var record));
        Assert.Equal(handle, record.Handle);
        Assert.True(registry.IsAlive(handle));
        Assert.Equal("region-a", record.OriginRegion);
        Assert.Equal("region-c", record.CurrentRegion);
        Assert.Equal(2u, record.TransferCount);

        // Transfer of unloaded or tombstoned IDs reports distinct statuses.
        var unloadedId = registry.AllocateId();
        Assert.Equal(EntityTransferStatus.NotLoaded, registry.TryTransfer(unloadedId, "region-a"));
        Assert.True(registry.RemovePermanently(unloadedId));
        Assert.Equal(EntityTransferStatus.PermanentlyRemoved, registry.TryTransfer(unloadedId, "region-a"));
        Assert.Equal(EntityTransferStatus.InvalidId, registry.TryTransfer(PersistentEntityId.Invalid, "region-a"));
    }

    [Fact]
    public void SlotReuseInvalidatesStaleHandlesAndPreventsAliasing()
    {
        var registry = new PersistentEntityRegistry<int>(capacity: 1);
        var firstId = registry.AllocateId();
        var secondId = registry.AllocateId();

        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(firstId, 10, out var firstHandle));

        // Capacity is 1: registering a second entity fails cleanly.
        Assert.Equal(
            EntityRegistrationStatus.CapacityExceeded,
            registry.TryRegister(secondId, 10, out var failedHandle));
        Assert.Equal(SlotHandle.Invalid, failedHandle);

        // Unload first entity; second entity reuses slot index 0 with a higher generation.
        Assert.True(registry.Unload(firstHandle));
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(secondId, 20, out var secondHandle));

        Assert.Equal(firstHandle.Index, secondHandle.Index);
        Assert.NotEqual(firstHandle.Generation, secondHandle.Generation);

        // Stale handle cannot read, transfer, unload, or permanently remove the new occupant.
        Assert.False(registry.IsAlive(firstHandle));
        Assert.False(registry.TryGetRecord(firstHandle, out _));
        Assert.False(registry.TryGetId(firstHandle, out _));
        Assert.Equal(EntityTransferStatus.NotLoaded, registry.TryTransfer(firstHandle, 30));
        Assert.False(registry.Unload(firstHandle));
        Assert.False(registry.RemovePermanently(firstHandle));

        // New occupant remains intact.
        Assert.True(registry.IsAlive(secondHandle));
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(secondId, out var record));
        Assert.Equal(secondHandle, record.Handle);
        Assert.Equal(20, record.CurrentRegion);
    }

    [Fact]
    public void CrossRegionReferencesResolveWhenRegionsLoadInReverseOrderAndAcrossUnloadOrRemoval()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 16, StringComparer.Ordinal);

        var entityAId = PersistentEntityId.FromStableKey("region-a/switch");
        var entityBId = PersistentEntityId.FromStableKey("region-b/gate");

        // Region B loads FIRST, holding a cross-region reference to entityAId in Region A.
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(entityBId, "region-b", out var handleB));
        var targetRefHeldByB = entityAId;

        // While Region A is not yet loaded, B sees target as NotLoaded (not PermanentlyRemoved).
        Assert.Equal(EntityResolutionStatus.NotLoaded, registry.Resolve(targetRefHeldByB, out _));

        // Region A loads SECOND (reverse order relative to B's reference), holding a back-reference to B.
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(entityAId, "region-a", out var handleA));
        var targetRefHeldByA = entityBId;

        // Both cross-references now resolve to live logical records with no scene objects involved.
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(targetRefHeldByB, out var resolvedA));
        Assert.Equal(handleA, resolvedA.Handle);
        Assert.Equal("region-a", resolvedA.CurrentRegion);

        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(targetRefHeldByA, out var resolvedB));
        Assert.Equal(handleB, resolvedB.Handle);
        Assert.Equal("region-b", resolvedB.CurrentRegion);

        // Unload Region B: A's reference transitions to NotLoaded (not PermanentlyRemoved).
        Assert.Equal(1, registry.UnloadRegion("region-b"));
        Assert.Equal(EntityResolutionStatus.NotLoaded, registry.Resolve(targetRefHeldByA, out _));
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(entityAId, out _));

        // Reload Region B: A's durable reference resolves again to B's new temporary handle.
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(entityBId, "region-b", out var reloadedHandleB));
        Assert.NotEqual(handleB, reloadedHandleB);
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(targetRefHeldByA, out var reResolvedB));
        Assert.Equal(reloadedHandleB, reResolvedB.Handle);

        // Permanently remove B: A's reference now explicitly distinguishes PermanentlyRemoved from NotLoaded.
        Assert.True(registry.RemovePermanently(reloadedHandleB));
        Assert.Equal(EntityResolutionStatus.PermanentlyRemoved, registry.Resolve(targetRefHeldByA, out _));
    }

    [Fact]
    public void SupportsValueTypeRegionKeysAndDenseIterationWithZeroSteadyStateAllocations()
    {
        var registry = new PersistentEntityRegistry<SyntheticChunkKey>(capacity: 16);
        var chunkA = new SyntheticChunkKey(0, 0);
        var chunkB = new SyntheticChunkKey(1, 0);

        var id1 = registry.AllocateId();
        var id2 = registry.AllocateId();

        // Warm up region buckets and dictionary entries.
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id1, chunkA, out var h1));
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id2, chunkB, out var h2));
        Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(id1, chunkB));
        Assert.Equal(EntityTransferStatus.Transferred, registry.TryTransfer(id1, chunkA));
        Assert.True(registry.Unload(h1));
        Assert.True(registry.Unload(h2));

        // Measure steady-state register, resolve, transfer, dense iterate, region copy, and unload cycles.
        Span<PersistentEntityId> regionIds = stackalloc PersistentEntityId[4];
        var ok = true;
        var beforeBytes = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < 1_000; i++)
        {
            ok &= registry.TryRegister(id1, chunkA, out h1) == EntityRegistrationStatus.Registered;
            ok &= registry.TryRegister(id2, chunkB, out h2) == EntityRegistrationStatus.Registered;
            ok &= registry.Resolve(id1, out _) == EntityResolutionStatus.Alive;
            ok &= registry.TryTransfer(id1, chunkB) == EntityTransferStatus.Transferred;

            var activeSlots = registry.ActiveSlots;
            for (var s = 0; s < activeSlots.Length; s++)
                ok &= registry.TryGetRecordBySlotIndex(activeSlots[s], out _);

            ok &= registry.CopyRegionEntities(chunkB, regionIds) == 2;
            ok &= registry.UnloadRegion(chunkB) == 2;
        }

        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
        Assert.True(ok);
        Assert.Equal(0L, allocatedBytes);
    }

    [Fact]
    public void AdvanceNextIdAndClearPreserveMonotonicityAndInvalidatePriorHandles()
    {
        var registry = new PersistentEntityRegistry<string>(capacity: 4, StringComparer.Ordinal);
        registry.AdvanceNextId(100UL);
        Assert.Equal(100UL, registry.NextSequentialId);

        var id = registry.AllocateId();
        Assert.Equal(100UL, id.Value);
        Assert.Equal(EntityRegistrationStatus.Registered, registry.TryRegister(id, "r1", out var handle));

        // Register a pre-existing transferred record using the 5-argument overload.
        var restoredId = new PersistentEntityId(101UL);
        Assert.Equal(
            EntityRegistrationStatus.Registered,
            registry.TryRegister(restoredId, originRegion: "r0", currentRegion: "r1", transferCount: 3u, out _));
        Assert.Equal(EntityResolutionStatus.Alive, registry.Resolve(restoredId, out var restored));
        Assert.Equal("r0", restored.OriginRegion);
        Assert.Equal("r1", restored.CurrentRegion);
        Assert.Equal(3u, restored.TransferCount);

        // AllocateId skips active ID 101.
        var next = registry.AllocateId();
        Assert.Equal(102UL, next.Value);

        // Clear removes everything and invalidates old handles.
        registry.Clear();
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, registry.PermanentlyRemovedCount);
        Assert.Equal(0, registry.RegionCount);
        Assert.False(registry.IsAlive(handle));
        Assert.Equal(EntityResolutionStatus.NotLoaded, registry.Resolve(id));
    }
}
