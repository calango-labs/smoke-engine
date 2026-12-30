using System.Numerics;

namespace Smoke.World;

/// <summary>Stable identifier of a 3D environment volume. <see cref="Exterior"/> (<c>0</c>) represents open exterior space.</summary>
public readonly record struct EnvironmentVolumeId(int Value)
{
    public static EnvironmentVolumeId Exterior => new(0);
    public bool IsExterior => Value == 0;
}

/// <summary>Stable identifier of a mutable passage connecting two 3D environment volumes.</summary>
public readonly record struct EnvironmentPassageId(int Value)
{
    public static EnvironmentPassageId Invalid => default;
    public bool IsValid => Value > 0;
}

/// <summary>Axis-aligned 3D environment volume with overlap priority and optional region ownership.</summary>
public readonly record struct EnvironmentVolume3D(
    EnvironmentVolumeId Id,
    Vector3 Center,
    Vector3 Size,
    float ReachBelow = 0f,
    int Priority = 0,
    int RegionTag = 0);

/// <summary>Mutable passage connecting two volumes with consumer-opaque state flags and transmission coefficients.</summary>
public readonly record struct EnvironmentPassage3D(
    EnvironmentPassageId Id,
    EnvironmentVolumeId VolumeA,
    EnvironmentVolumeId VolumeB,
    Vector3 PortalPosition,
    ulong StateFlags = 0,
    int RegionTag = 0);

/// <summary>Result of a connectivity query between two 3D environment volumes under a consumer channel rule.</summary>
public readonly record struct EnvironmentConnectivityResult(
    bool IsConnected,
    float BestTransmission,
    int HopCount,
    ulong TopologyVersion);

/// <summary>
/// Opt-in 3D environment volume and mutable passage graph.
/// Resolves 3D points against overlapping volumes with deterministic priority and explicit exterior fallback,
/// evaluates cyclic connectivity using consumer-defined per-channel passage transmission rules (so vision,
/// sound, and navigation remain independent), and invalidates cached results when passages change or regions
/// are removed without rebuilding the entire world.
/// Owned by a single simulation thread.
/// </summary>
public sealed class EnvironmentGraph3D
{
    private readonly Dictionary<int, EnvironmentVolume3D> _volumes = [];
    private readonly Dictionary<int, EnvironmentPassage3D> _passages = [];
    private readonly Dictionary<int, List<int>> _adjacency = [];
    private readonly Dictionary<(int From, int To, int ChannelKey, int MaxHops), EnvironmentConnectivityResult> _cache = [];

    private readonly Dictionary<int, int> _fewestHops = [];
    private readonly PriorityQueue<(int VolId, int Hops), (float Cost, int Hops)> _open = new();

    private int _nextVolumeId = 1;
    private int _nextPassageId = 1;

    public EnvironmentGraph3D()
    {
        _adjacency[EnvironmentVolumeId.Exterior.Value] = [];
    }

    public ulong TopologyVersion { get; private set; } = 1;
    public int VolumeCount => _volumes.Count;
    public int PassageCount => _passages.Count;
    public int CacheHits { get; private set; }
    public int CacheMisses { get; private set; }

    public EnvironmentVolumeId AddVolume(
        Vector3 center,
        Vector3 size,
        float reachBelow = 0f,
        int priority = 0,
        int regionTag = 0)
    {
        var id = new EnvironmentVolumeId(_nextVolumeId++);
        _volumes.Add(id.Value, new EnvironmentVolume3D(id, center, size, reachBelow, priority, regionTag));
        _adjacency[id.Value] = [];
        InvalidateTopology();
        return id;
    }

    public bool RemoveVolume(EnvironmentVolumeId volumeId)
    {
        if (volumeId.IsExterior || !_volumes.Remove(volumeId.Value))
            return false;

        if (_adjacency.TryGetValue(volumeId.Value, out var incident))
        {
            var copy = incident.ToArray();
            for (var i = 0; i < copy.Length; i++)
                RemovePassageCore(copy[i]);
            _adjacency.Remove(volumeId.Value);
        }

        InvalidateTopology();
        return true;
    }

    public EnvironmentPassageId AddPassage(
        EnvironmentVolumeId volumeA,
        EnvironmentVolumeId volumeB,
        Vector3 portalPosition,
        ulong stateFlags = 0,
        int regionTag = 0)
    {
        if (volumeA == volumeB)
            throw new ArgumentException("A passage must connect two distinct volumes.");
        if (!VolumeExists(volumeA) || !VolumeExists(volumeB))
            throw new ArgumentException("Both passage endpoints must exist (or be Exterior).");

        var id = new EnvironmentPassageId(_nextPassageId++);
        var passage = new EnvironmentPassage3D(id, volumeA, volumeB, portalPosition, stateFlags, regionTag);
        _passages.Add(id.Value, passage);
        _adjacency[volumeA.Value].Add(id.Value);
        _adjacency[volumeB.Value].Add(id.Value);
        InvalidateTopology();
        return id;
    }

    public bool RemovePassage(EnvironmentPassageId passageId)
    {
        if (!passageId.IsValid || !RemovePassageCore(passageId.Value))
            return false;

        InvalidateTopology();
        return true;
    }

    public bool SetPassageState(EnvironmentPassageId passageId, ulong stateFlags)
    {
        if (!passageId.IsValid || !_passages.TryGetValue(passageId.Value, out var passage))
            return false;

        if (passage.StateFlags != stateFlags)
        {
            _passages[passageId.Value] = passage with { StateFlags = stateFlags };
            InvalidateTopology();
        }

        return true;
    }

    public bool TryGetPassage(EnvironmentPassageId passageId, out EnvironmentPassage3D passage) =>
        _passages.TryGetValue(passageId.Value, out passage);

    /// <summary>
    /// Removes all volumes and passages owned by <paramref name="regionTag"/> without rebuilding the rest of the graph.
    /// Returns the number of removed volumes.
    /// </summary>
    public int RemoveRegion(int regionTag)
    {
        List<int>? volumesToRemove = null;
        foreach (var (id, vol) in _volumes)
        {
            if (vol.RegionTag == regionTag)
                (volumesToRemove ??= []).Add(id);
        }

        List<int>? passagesToRemove = null;
        foreach (var (id, passage) in _passages)
        {
            if (passage.RegionTag == regionTag)
                (passagesToRemove ??= []).Add(id);
        }

        if (volumesToRemove is null && passagesToRemove is null)
            return 0;

        if (passagesToRemove is not null)
        {
            for (var i = 0; i < passagesToRemove.Count; i++)
                RemovePassageCore(passagesToRemove[i]);
        }

        var removedVolumes = 0;
        if (volumesToRemove is not null)
        {
            for (var i = 0; i < volumesToRemove.Count; i++)
            {
                var vid = volumesToRemove[i];
                if (_volumes.Remove(vid))
                {
                    removedVolumes++;
                    if (_adjacency.TryGetValue(vid, out var incident))
                    {
                        var copy = incident.ToArray();
                        for (var j = 0; j < copy.Length; j++)
                            RemovePassageCore(copy[j]);
                        _adjacency.Remove(vid);
                    }
                }
            }
        }

        InvalidateTopology();
        return removedVolumes;
    }

    /// <summary>
    /// Resolves which 3D volume contains <paramref name="worldPoint"/> using <see cref="WorldVolume.Contains"/>.
    /// Overlapping volumes are resolved deterministically by highest <c>Priority</c>, tie-breaking by lowest <c>Id</c>.
    /// Points outside all volumes resolve to <see cref="EnvironmentVolumeId.Exterior"/>.
    /// </summary>
    public EnvironmentVolumeId LocateVolume(Vector3 worldPoint)
    {
        var found = false;
        var bestId = EnvironmentVolumeId.Exterior;
        var bestPriority = int.MinValue;

        foreach (var (_, vol) in _volumes)
        {
            if (!WorldVolume.Contains(vol.Center, vol.Size, worldPoint, vol.ReachBelow))
                continue;

            if (!found ||
                vol.Priority > bestPriority ||
                (vol.Priority == bestPriority && vol.Id.Value < bestId.Value))
            {
                found = true;
                bestId = vol.Id;
                bestPriority = vol.Priority;
            }
        }

        return bestId;
    }

    /// <summary>
    /// Evaluates best transmission factor in <c>[0, 1]</c> between <paramref name="from"/> and <paramref name="to"/>
    /// across potentially cyclic passages using a consumer-supplied per-channel rule
    /// <paramref name="evaluatePassageTransmission"/> (returning <c>0</c> if blocked, up to <c>1</c> if fully open).
    /// Results are cached per <c>(from, to, channelKey, maxHops)</c> and automatically invalidated on topology changes.
    /// </summary>
    public EnvironmentConnectivityResult QueryConnectivity(
        EnvironmentVolumeId from,
        EnvironmentVolumeId to,
        int channelKey,
        Func<EnvironmentPassage3D, float> evaluatePassageTransmission,
        int maxHops = 16)
    {
        ArgumentNullException.ThrowIfNull(evaluatePassageTransmission);
        ArgumentOutOfRangeException.ThrowIfNegative(maxHops);

        if (!VolumeExists(from) || !VolumeExists(to))
            return new EnvironmentConnectivityResult(false, 0f, -1, TopologyVersion);

        if (from == to)
            return new EnvironmentConnectivityResult(true, 1f, 0, TopologyVersion);

        maxHops = Math.Min(maxHops, _volumes.Count); // A simple path may also visit the exterior.
        var cacheKey = (from.Value, to.Value, channelKey, maxHops);
        if (_cache.TryGetValue(cacheKey, out var cached) && cached.TopologyVersion == TopologyVersion)
        {
            CacheHits++;
            return cached;
        }

        CacheMisses++;

        // Best-first search maximizing multiplicative transmission across cyclic graph (bounded by maxHops).
        _fewestHops.Clear();
        _open.Clear();
        _open.Enqueue((from.Value, 0), (-1f, 0));
        var result = new EnvironmentConnectivityResult(false, 0f, -1, TopologyVersion);

        while (_open.TryDequeue(out var state, out var priority))
        {
            // Earlier visits are at least as strong. A shorter route may still reach farther.
            if (_fewestHops.TryGetValue(state.VolId, out var hops) && hops <= state.Hops)
                continue;
            _fewestHops[state.VolId] = state.Hops;
            var curTrans = -priority.Cost;

            if (state.VolId == to.Value)
            {
                result = new EnvironmentConnectivityResult(true, curTrans, state.Hops, TopologyVersion);
                break;
            }

            if (state.Hops >= maxHops)
                continue;

            if (!_adjacency.TryGetValue(state.VolId, out var passageIds))
                continue;

            for (var i = 0; i < passageIds.Count; i++)
            {
                var passage = _passages[passageIds[i]];
                var factor = evaluatePassageTransmission(passage);
                if (!float.IsFinite(factor) || factor <= 0f)
                    continue;

                var clamped = Math.Clamp(factor, 0f, 1f);
                var nextVol = passage.VolumeA.Value == state.VolId ? passage.VolumeB.Value : passage.VolumeA.Value;
                var nextTrans = curTrans * clamped;
                var nextHops = state.Hops + 1;

                if (nextTrans > 0 && (!_fewestHops.TryGetValue(nextVol, out var previous) || nextHops < previous))
                    _open.Enqueue((nextVol, nextHops), (-nextTrans, nextHops));
            }
        }

        _cache[cacheKey] = result;
        return result;
    }

    private bool VolumeExists(EnvironmentVolumeId id) => id.IsExterior || _volumes.ContainsKey(id.Value);

    private bool RemovePassageCore(int passageId)
    {
        if (!_passages.Remove(passageId, out var passage))
            return false;

        if (_adjacency.TryGetValue(passage.VolumeA.Value, out var listA))
            listA.Remove(passageId);
        if (_adjacency.TryGetValue(passage.VolumeB.Value, out var listB))
            listB.Remove(passageId);
        return true;
    }

    private void InvalidateTopology()
    {
        TopologyVersion++;
        _cache.Clear();
    }
}
