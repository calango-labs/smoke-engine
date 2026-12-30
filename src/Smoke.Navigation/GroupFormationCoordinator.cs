using System.Numerics;

namespace Smoke.Navigation;

/// <summary>Stable identifier for a member managed by <see cref="GroupFormationCoordinator"/>.</summary>
public readonly record struct GroupMemberId(long Value)
{
    public static GroupMemberId Invalid => default;
    public bool IsValid => Value != 0;
}

/// <summary>Relative formation slot offset in the reference frame (+X right, +Y up, +Z forward).</summary>
public readonly record struct FormationSlotOffset(
    Vector3 LocalOffset,
    bool IsExclusive = true,
    int Priority = 0);

/// <summary>Assigned world target for a group member after evaluating reachability and exclusivity.</summary>
public readonly record struct GroupSlotAssignment(
    GroupMemberId MemberId,
    int SlotIndex,
    Vector3 WorldTarget,
    bool IsReachable);

/// <summary>
/// Evaluates whether a desired world slot position is reachable from <paramref name="referencePosition"/>
/// and optionally projects it to a valid nearby walkable position.
/// </summary>
public delegate bool TryResolveFormationTarget(
    Vector3 referencePosition,
    Vector3 desiredWorldPosition,
    out Vector3 resolvedWorldPosition);

/// <summary>
/// Opt-in, allocation-conscious 3D group formation coordinator that assigns stable, exclusive relative
/// targets around a moving reference frame, handles member entry/exit and blocked/narrow-corridor slots,
/// caches per-step slot reachability queries under a work budget, and integrates with <see cref="LocalAvoidanceSolver"/>.
/// Owned by a single simulation thread.
/// </summary>
public sealed class GroupFormationCoordinator
{
    private struct MemberEntry
    {
        public GroupMemberId Id;
        public Vector3 CurrentPosition;
        public Vector3 CurrentVelocity;
        public float Radius;
        public float MaxSpeed;
        public int AssignedSlot;
        public Vector3 ResolvedTarget;
        public bool IsReachable;
    }

    private struct SlotCacheEntry
    {
        public Vector3 DesiredWorld;
        public Vector3 ResolvedWorld;
        public bool Evaluated;
        public bool Reachable;
        public int AssignedMemberIndex;
    }

    private readonly List<MemberEntry> _members = [];
    private readonly Dictionary<long, int> _idToIndex = [];
    private FormationSlotOffset[] _slots;
    private SlotCacheEntry[] _slotCache;
    private AvoidanceAgent[] _avoidanceScratch = [];
    private Vector3 _referencePosition;
    private Vector3 _referenceForward = Vector3.UnitZ;
    private int _queryCursor;

    public GroupFormationCoordinator(ReadOnlySpan<FormationSlotOffset> slots)
    {
        if (slots.IsEmpty)
            throw new ArgumentException("At least one formation slot must be defined.", nameof(slots));

        _slots = slots.ToArray();
        _slotCache = new SlotCacheEntry[_slots.Length];
    }

    public int MemberCount => _members.Count;
    public int SlotCount => _slots.Length;
    public Vector3 ReferencePosition => _referencePosition;
    public Vector3 ReferenceForward => _referenceForward;

    /// <summary>Number of reachability queries issued during the most recent <see cref="UpdateAssignments"/> call.</summary>
    public int LastStepQueryCount { get; private set; }

    /// <summary>Cumulative reachability queries issued across all updates.</summary>
    public long TotalQueryCount { get; private set; }

    public void SetReference(Vector3 position, Vector3 forward)
    {
        var flatForward = new Vector3(forward.X, 0f, forward.Z);
        var lenSq = flatForward.LengthSquared();
        _referencePosition = position;
        _referenceForward = lenSq > 1e-8f ? flatForward / MathF.Sqrt(lenSq) : Vector3.UnitZ;
    }

    public void SetSlots(ReadOnlySpan<FormationSlotOffset> slots)
    {
        if (slots.IsEmpty)
            throw new ArgumentException("At least one formation slot must be defined.", nameof(slots));

        _slots = slots.ToArray();
        _slotCache = new SlotCacheEntry[_slots.Length];
        _queryCursor = 0;

        for (var i = 0; i < _members.Count; i++)
        {
            var m = _members[i];
            if (m.AssignedSlot >= _slots.Length)
            {
                m.AssignedSlot = -1;
                _members[i] = m;
            }
        }
    }

    public bool AddMember(GroupMemberId id, Vector3 initialPosition, float radius = 0.4f, float maxSpeed = 4f)
    {
        if (!id.IsValid || _idToIndex.ContainsKey(id.Value))
            return false;

        _idToIndex.Add(id.Value, _members.Count);
        _members.Add(new MemberEntry
        {
            Id = id,
            CurrentPosition = initialPosition,
            CurrentVelocity = Vector3.Zero,
            Radius = radius,
            MaxSpeed = maxSpeed,
            AssignedSlot = -1,
            ResolvedTarget = initialPosition,
            IsReachable = false
        });
        return true;
    }

    public bool RemoveMember(GroupMemberId id)
    {
        if (!id.IsValid || !_idToIndex.Remove(id.Value, out var index))
            return false;

        var last = _members.Count - 1;
        if (index != last)
        {
            var moved = _members[last];
            _members[index] = moved;
            _idToIndex[moved.Id.Value] = index;
        }

        _members.RemoveAt(last);
        return true;
    }

    public bool UpdateMemberKinematics(GroupMemberId id, Vector3 position, Vector3 velocity)
    {
        if (!id.IsValid || !_idToIndex.TryGetValue(id.Value, out var index))
            return false;

        var m = _members[index];
        m.CurrentPosition = position;
        m.CurrentVelocity = velocity;
        _members[index] = m;
        return true;
    }

    /// <summary>
    /// Updates relative slot targets for all members while preserving stable assignments, enforcing slot
    /// exclusivity, handling blocked/unreachable slots, and bounding reachability queries per step.
    /// </summary>
    public void UpdateAssignments(
        TryResolveFormationTarget? tryResolveTarget = null,
        Func<GroupMemberId, int, Vector3, float>? scoreSlot = null,
        int maxQueriesPerStep = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxQueriesPerStep);

        LastStepQueryCount = 0;
        var slotCount = _slots.Length;
        var memberCount = _members.Count;
        if (memberCount == 0)
            return;

        // Build orthonormal horizontal basis from reference forward.
        var forward = _referenceForward;
        var right = new Vector3(forward.Z, 0f, -forward.X);

        // 1. Compute desired world positions and reset occupancy for this step.
        for (var s = 0; s < slotCount; s++)
        {
            var local = _slots[s].LocalOffset;
            var desired = _referencePosition + right * local.X + Vector3.UnitY * local.Y + forward * local.Z;
            _slotCache[s].DesiredWorld = desired;
            _slotCache[s].AssignedMemberIndex = -1;

            if (tryResolveTarget is null)
            {
                _slotCache[s].ResolvedWorld = desired;
                _slotCache[s].Reachable = true;
                _slotCache[s].Evaluated = true;
            }
            else
            {
                _slotCache[s].Evaluated = false;
            }
        }

        // Helper to evaluate a slot at most once per step under the query budget.
        bool EnsureSlotEvaluated(int slotIndex)
        {
            ref var cache = ref _slotCache[slotIndex];
            if (cache.Evaluated)
                return cache.Reachable;

            if (tryResolveTarget is null)
            {
                cache.ResolvedWorld = cache.DesiredWorld;
                cache.Reachable = true;
                cache.Evaluated = true;
                return true;
            }

            if (LastStepQueryCount >= maxQueriesPerStep)
            {
                // Budget reached: reuse prior reachability/resolved position rather than exceeding work limit.
                return cache.Reachable;
            }

            LastStepQueryCount++;
            TotalQueryCount++;
            var ok = tryResolveTarget(_referencePosition, cache.DesiredWorld, out var resolved);
            cache.Evaluated = true;
            cache.Reachable = ok;
            cache.ResolvedWorld = ok ? resolved : cache.DesiredWorld;
            return ok;
        }

        // Rotate scarce queries before stable assignments can consume the entire budget.
        if (tryResolveTarget is not null && maxQueriesPerStep < slotCount)
        {
            for (var offset = 0; offset < maxQueriesPerStep; offset++)
                EnsureSlotEvaluated((_queryCursor + offset) % slotCount);
        }

        // 2. Preserve existing stable assignments first whenever the slot is still reachable and uncontested.
        for (var i = 0; i < memberCount; i++)
        {
            var m = _members[i];
            if ((uint)m.AssignedSlot < (uint)slotCount)
            {
                var slotIdx = m.AssignedSlot;
                if (EnsureSlotEvaluated(slotIdx) &&
                    (!_slots[slotIdx].IsExclusive || _slotCache[slotIdx].AssignedMemberIndex < 0))
                {
                    if (_slots[slotIdx].IsExclusive)
                        _slotCache[slotIdx].AssignedMemberIndex = i;

                    m.ResolvedTarget = _slotCache[slotIdx].ResolvedWorld;
                    m.IsReachable = true;
                    _members[i] = m;
                    continue;
                }
            }

            // Slot lost, blocked, or unassigned -> clear for reassignment below.
            m.AssignedSlot = -1;
            m.IsReachable = false;
            _members[i] = m;
        }

        // 3. Assign remaining members to best available reachable slot without violating exclusivity.
        // Evaluate slots in round-robin cursor order if budget is tight.
        for (var i = 0; i < memberCount; i++)
        {
            var m = _members[i];
            if (m.AssignedSlot >= 0)
                continue;

            var bestSlot = -1;
            var bestScore = float.PositiveInfinity;

            for (var offset = 0; offset < slotCount; offset++)
            {
                var s = (_queryCursor + offset) % slotCount;
                if (_slots[s].IsExclusive && _slotCache[s].AssignedMemberIndex >= 0)
                    continue;

                if (!EnsureSlotEvaluated(s))
                    continue;

                var worldPos = _slotCache[s].ResolvedWorld;
                var score = scoreSlot is not null
                    ? scoreSlot(m.Id, s, worldPos)
                    : Vector3.DistanceSquared(m.CurrentPosition, worldPos) - _slots[s].Priority * 0.25f;

                if (float.IsFinite(score) && score < bestScore)
                {
                    bestScore = score;
                    bestSlot = s;
                }
            }

            if (bestSlot >= 0)
            {
                if (_slots[bestSlot].IsExclusive)
                    _slotCache[bestSlot].AssignedMemberIndex = i;

                m.AssignedSlot = bestSlot;
                m.ResolvedTarget = _slotCache[bestSlot].ResolvedWorld;
                m.IsReachable = true;
            }
            else
            {
                // No reachable slot available: hold fallback at reference position without claiming any exclusive slot.
                m.AssignedSlot = -1;
                m.ResolvedTarget = _referencePosition;
                m.IsReachable = false;
            }

            _members[i] = m;
        }

        _queryCursor = (_queryCursor + 1) % slotCount;
    }

    public bool TryGetAssignment(GroupMemberId id, out GroupSlotAssignment assignment)
    {
        if (id.IsValid && _idToIndex.TryGetValue(id.Value, out var index))
        {
            var m = _members[index];
            assignment = new GroupSlotAssignment(m.Id, m.AssignedSlot, m.ResolvedTarget, m.IsReachable);
            return true;
        }

        assignment = default;
        return false;
    }

    public int CopyAssignments(Span<GroupSlotAssignment> destination)
    {
        if (destination.Length < _members.Count)
            throw new ArgumentException("Destination span is too small for group assignments.", nameof(destination));

        for (var i = 0; i < _members.Count; i++)
        {
            var m = _members[i];
            destination[i] = new GroupSlotAssignment(m.Id, m.AssignedSlot, m.ResolvedTarget, m.IsReachable);
        }

        return _members.Count;
    }

    /// <summary>
    /// Computes local-avoidance-steered velocities for all group members toward their assigned targets
    /// reusing a single pre-allocated <see cref="AvoidanceAgent"/> buffer (zero steady-state allocations).
    /// </summary>
    public int ComputeSteeredVelocities(
        in AvoidanceSettings avoidanceSettings,
        Span<Vector3> outVelocities,
        float arrivalRadius = 0.25f)
    {
        var count = _members.Count;
        if (outVelocities.Length < count)
            throw new ArgumentException("Output velocity span is too small for group members.", nameof(outVelocities));

        if (count == 0)
            return 0;

        if (_avoidanceScratch.Length < count)
            _avoidanceScratch = new AvoidanceAgent[count];

        for (var i = 0; i < count; i++)
        {
            var m = _members[i];
            _avoidanceScratch[i] = new AvoidanceAgent(m.CurrentPosition, m.CurrentVelocity, m.Radius, m.MaxSpeed);
        }

        var neighbors = _avoidanceScratch.AsSpan(0, count);
        var arrivalRadiusSq = arrivalRadius * arrivalRadius;

        for (var i = 0; i < count; i++)
        {
            var m = _members[i];
            var toTarget = m.ResolvedTarget - m.CurrentPosition;
            var distSq = toTarget.LengthSquared();
            var preferred = distSq <= arrivalRadiusSq
                ? Vector3.Zero
                : Vector3.Normalize(toTarget) * MathF.Min(m.MaxSpeed, MathF.Sqrt(distSq) * 2f);

            outVelocities[i] = LocalAvoidanceSolver.ComputeVelocity(
                in _avoidanceScratch[i],
                preferred,
                neighbors,
                in avoidanceSettings,
                selfIndex: i);
        }

        return count;
    }
}
