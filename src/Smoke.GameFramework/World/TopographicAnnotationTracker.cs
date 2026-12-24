using Smoke.Extensions;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.World;

/// <summary>Category of an organic or manually placed marker on the topographic world map.</summary>
public enum TopographicAnnotationKind : byte
{
    None = 0,
    ManualSearchSite = 1,
    ManualDangerZone = 2,
    QuickDropPack = 3,
    ObservedNest = 4,
    ObservedPredatorTrack = 5,
    ObservedSoaringBirds = 6,
    ObservedFieldClue = 7,
    RadioDistressSignal = 8
}

/// <summary>Compact, allocation-free annotation entry displayed on a topographic map.</summary>
public struct TopographicAnnotation
{
    public uint AnnotationId;
    public Vector2 WorldXZ;
    public Vector2 HeadingOrTrailXZ;
    public TopographicAnnotationKind Kind;
    public byte Confidence01Byte;
    public ushort TagCode;
    public float RecordedAtSimTimeSeconds;
    public bool IsManual;
    public bool Active;

    public readonly float Confidence01 => Confidence01Byte / 255f;
}

[InlineArray(TopographicAnnotationTracker.MaxAnnotations)]
internal struct TopographicAnnotationBuffer
{
    private TopographicAnnotation _slot;
}

/// <summary>
/// Fixed-capacity, allocation-free registry of manual and organically discovered map annotations.
/// </summary>
public struct TopographicAnnotationTracker
{
    public const int MaxAnnotations = 48;

    private TopographicAnnotationBuffer _entries;

    public int ActiveCount { get; private set; }
    public uint Revision { get; private set; }
    public uint NextAnnotationId { get; private set; }

    public bool TryAddOrUpdate(
        TopographicAnnotationKind kind,
        Vector2 worldXZ,
        float simTimeSeconds,
        float deduplicateRadiusMeters = 18f,
        Vector2 headingOrTrailXZ = default,
        ushort tagCode = 0,
        bool isManual = false,
        float confidence01 = 1f) =>
        TryAddOrUpdate(
            kind,
            worldXZ,
            simTimeSeconds,
            out _,
            deduplicateRadiusMeters,
            headingOrTrailXZ,
            tagCode,
            isManual,
            confidence01);

    public bool TryAddOrUpdate(
        TopographicAnnotationKind kind,
        Vector2 worldXZ,
        float simTimeSeconds,
        out uint annotationId,
        float deduplicateRadiusMeters = 18f,
        Vector2 headingOrTrailXZ = default,
        ushort tagCode = 0,
        bool isManual = false,
        float confidence01 = 1f)
    {
        if (kind == TopographicAnnotationKind.None)
            throw new ArgumentOutOfRangeException(nameof(kind), "Annotation kind cannot be None.");
        ArgumentOutOfRangeException.ThrowIfNotFinite(worldXZ);
        ArgumentOutOfRangeException.ThrowIfNotFinite(headingOrTrailXZ);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(simTimeSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deduplicateRadiusMeters);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(confidence01);

        var dedupeSq = deduplicateRadiusMeters * deduplicateRadiusMeters;
        var confidenceByte = (byte)Math.Clamp((int)MathF.Round(confidence01 * 255f), 0, 255);
        var entries = (Span<TopographicAnnotation>)_entries;

        var freeSlot = -1;
        var oldestOrganicSlot = -1;
        var oldestOrganicTime = float.PositiveInfinity;

        for (var i = 0; i < MaxAnnotations; i++)
        {
            ref var entry = ref entries[i];
            if (!entry.Active)
            {
                if (freeSlot < 0)
                    freeSlot = i;
                continue;
            }

            if (entry.Kind == kind &&
                entry.IsManual == isManual &&
                Vector2.DistanceSquared(entry.WorldXZ, worldXZ) <= dedupeSq)
            {
                var changed =
                    Vector2.DistanceSquared(entry.WorldXZ, worldXZ) > 0.25f ||
                    Vector2.DistanceSquared(entry.HeadingOrTrailXZ, headingOrTrailXZ) > 0.01f ||
                    entry.TagCode != tagCode ||
                    Math.Abs(entry.Confidence01Byte - confidenceByte) >= 4;

                entry.WorldXZ = worldXZ;
                entry.HeadingOrTrailXZ = headingOrTrailXZ;
                entry.TagCode = tagCode;
                entry.Confidence01Byte = Math.Max(entry.Confidence01Byte, confidenceByte);
                entry.RecordedAtSimTimeSeconds = MathF.Max(entry.RecordedAtSimTimeSeconds, simTimeSeconds);

                if (changed)
                    Revision++;

                annotationId = entry.AnnotationId;
                return true;
            }

            if (!entry.IsManual && entry.RecordedAtSimTimeSeconds < oldestOrganicTime)
            {
                oldestOrganicTime = entry.RecordedAtSimTimeSeconds;
                oldestOrganicSlot = i;
            }
        }

        var targetSlot = freeSlot >= 0 ? freeSlot : (!isManual ? oldestOrganicSlot : -1);
        if (targetSlot < 0)
        {
            annotationId = 0;
            return false;
        }

        var replacing = entries[targetSlot].Active;
        if (NextAnnotationId == 0)
            NextAnnotationId = 1;
        annotationId = NextAnnotationId++;

        entries[targetSlot] = new TopographicAnnotation
        {
            AnnotationId = annotationId,
            WorldXZ = worldXZ,
            HeadingOrTrailXZ = headingOrTrailXZ,
            Kind = kind,
            Confidence01Byte = confidenceByte,
            TagCode = tagCode,
            RecordedAtSimTimeSeconds = simTimeSeconds,
            IsManual = isManual,
            Active = true
        };

        if (!replacing)
            ActiveCount++;
        Revision++;
        return true;
    }

    public void SetQuickDropCoordinate(Vector2 worldXZ, float simTimeSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(worldXZ);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(simTimeSeconds);

        var entries = (Span<TopographicAnnotation>)_entries;
        for (var i = 0; i < MaxAnnotations; i++)
        {
            if (entries[i].Active && entries[i].Kind == TopographicAnnotationKind.QuickDropPack)
            {
                if (Vector2.DistanceSquared(entries[i].WorldXZ, worldXZ) > 0.04f)
                {
                    entries[i].WorldXZ = worldXZ;
                    entries[i].RecordedAtSimTimeSeconds = simTimeSeconds;
                    Revision++;
                }
                return;
            }
        }

        _ = TryAddOrUpdate(
            TopographicAnnotationKind.QuickDropPack,
            worldXZ,
            simTimeSeconds,
            deduplicateRadiusMeters: 0f,
            isManual: false,
            confidence01: 1f);
    }

    public bool ClearQuickDropCoordinate() => ClearByKind(TopographicAnnotationKind.QuickDropPack) > 0;

    /// <summary>
    /// Removes an existing manual marker near <paramref name="worldXZ"/> if present, or adds a new one.
    /// Returns <see langword="true"/> when a marker was added, <see langword="false"/> when removed or full.
    /// </summary>
    public bool ToggleManualMarker(
        Vector2 worldXZ,
        TopographicAnnotationKind kind,
        float selectionRadiusMeters,
        float simTimeSeconds)
    {
        if (kind is not (TopographicAnnotationKind.ManualSearchSite or TopographicAnnotationKind.ManualDangerZone))
        {
            throw new ArgumentOutOfRangeException(
                nameof(kind),
                "Manual toggle markers must use ManualSearchSite or ManualDangerZone.");
        }
        ArgumentOutOfRangeException.ThrowIfNotFinite(worldXZ);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(selectionRadiusMeters);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(simTimeSeconds);

        if (TryRemoveNear(worldXZ, selectionRadiusMeters, manualOnly: true))
            return false;

        return TryAddOrUpdate(
            kind,
            worldXZ,
            simTimeSeconds,
            deduplicateRadiusMeters: 1f,
            isManual: true,
            confidence01: 1f);
    }

    public bool TryRemoveNear(Vector2 worldXZ, float selectionRadiusMeters, bool manualOnly = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(worldXZ);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(selectionRadiusMeters);

        var radiusSq = selectionRadiusMeters * selectionRadiusMeters;
        var entries = (Span<TopographicAnnotation>)_entries;
        var bestSlot = -1;
        var bestDistSq = float.PositiveInfinity;

        for (var i = 0; i < MaxAnnotations; i++)
        {
            ref readonly var entry = ref entries[i];
            if (!entry.Active || (manualOnly && !entry.IsManual))
                continue;

            var distSq = Vector2.DistanceSquared(entry.WorldXZ, worldXZ);
            if (distSq <= radiusSq && distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestSlot = i;
            }
        }

        if (bestSlot < 0)
            return false;

        entries[bestSlot] = default;
        ActiveCount--;
        Revision++;
        return true;
    }

    public bool TryRemoveById(uint annotationId)
    {
        if (annotationId == 0)
            return false;

        var entries = (Span<TopographicAnnotation>)_entries;
        for (var i = 0; i < MaxAnnotations; i++)
        {
            if (entries[i].Active && entries[i].AnnotationId == annotationId)
            {
                entries[i] = default;
                ActiveCount--;
                Revision++;
                return true;
            }
        }

        return false;
    }

    public int ClearByKind(TopographicAnnotationKind kind)
    {
        if (kind == TopographicAnnotationKind.None)
            return 0;

        var removed = 0;
        var entries = (Span<TopographicAnnotation>)_entries;
        for (var i = 0; i < MaxAnnotations; i++)
        {
            if (entries[i].Active && entries[i].Kind == kind)
            {
                entries[i] = default;
                removed++;
            }
        }

        if (removed > 0)
        {
            ActiveCount = Math.Max(0, ActiveCount - removed);
            Revision++;
        }

        return removed;
    }

    public void Clear()
    {
        ((Span<TopographicAnnotation>)_entries).Clear();
        ActiveCount = 0;
        NextAnnotationId = 1;
        Revision++;
    }

    public readonly int CopyActive(Span<TopographicAnnotation> destination)
    {
        var entries = (ReadOnlySpan<TopographicAnnotation>)_entries;
        var written = 0;
        for (var i = 0; i < MaxAnnotations && written < destination.Length; i++)
        {
            if (entries[i].Active)
                destination[written++] = entries[i];
        }

        return written;
    }

    public void Restore(ReadOnlySpan<TopographicAnnotation> entries, uint nextAnnotationId = 0)
    {
        var buffer = (Span<TopographicAnnotation>)_entries;
        buffer.Clear();

        var active = 0;
        uint maxId = 0;
        var limit = Math.Min(entries.Length, MaxAnnotations);
        for (var i = 0; i < limit; i++)
        {
            var entry = entries[i];
            if (!entry.Active || entry.Kind == TopographicAnnotationKind.None)
                continue;

            if (entry.AnnotationId == 0)
                entry.AnnotationId = maxId + 1;
            maxId = Math.Max(maxId, entry.AnnotationId);
            buffer[active++] = entry;
        }

        ActiveCount = active;
        NextAnnotationId = Math.Max(nextAnnotationId, maxId + 1);
        Revision++;
    }
}
