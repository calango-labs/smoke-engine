using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>Lifecycle phase of a pooled active ragdoll slot.</summary>
public enum ActiveRagdollState : byte
{
    Inactive = 0,
    PhysicalHitReaction = 1,
    StumbleToDeath = 2,
    FallingBrace = 3,
    SettledForGetUp = 4,
    BlendingToAnimation = 5,
    Limp = 6
}

/// <summary>Read-only snapshot describing the active ragdoll slot currently assigned to an entity.</summary>
public readonly record struct ActiveRagdollSlotView(
    int EntityId,
    ActiveRagdollState State,
    RagdollRig Rig,
    float BlendWeight,
    bool IsBracingForImpact,
    bool IsSettled,
    RagdollLyingOrientation LyingOrientation);

/// <summary>
/// Fixed-capacity pool of <see cref="RagdollRig"/> instances for scalable active-ragdoll combat
/// and trauma reactions without per-frame heap allocations.
/// </summary>
public sealed class RagdollReactionPool : IDisposable
{
    public const int DefaultCapacity = 6;
    public const int MinCapacity = 1;
    public const int MaxCapacity = 16;

    private readonly Slot[] _slots;
    private ulong _sequenceCounter;
    private bool _disposed;

    public RagdollReactionPool(PhysicsWorld world, int capacity = DefaultCapacity)
    {
        ArgumentNullException.ThrowIfNull(world);
        Capacity = Math.Clamp(capacity, MinCapacity, MaxCapacity);
        RagdollRig.Reserve(world, Capacity);
        _slots = new Slot[Capacity];
        for (var i = 0; i < Capacity; i++)
            _slots[i] = new Slot(new RagdollRig(world, (uint)(i + 1)));
    }

    public int Capacity { get; }

    public int ActiveCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _slots.Length; i++)
                if (_slots[i].State != ActiveRagdollState.Inactive)
                    count++;
            return count;
        }
    }

    /// <summary>Attempts to retrieve the current slot view for <paramref name="entityId"/>.</summary>
    public bool TryGetSlot(int entityId, out ActiveRagdollSlotView view)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.State != ActiveRagdollState.Inactive && slot.EntityId == entityId)
            {
                view = slot.ToView();
                return true;
            }
        }

        view = default;
        return false;
    }

    /// <summary>Releases any slot currently owned by <paramref name="entityId"/> back to the pool.</summary>
    public bool ReleaseEntity(int entityId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.State != ActiveRagdollState.Inactive && slot.EntityId == entityId)
            {
                Retire(slot);
                return true;
            }
        }
        return false;
    }

    /// <summary>Advances all active pooled ragdolls, reflexes, recovery blends, and state transitions.</summary>
    public void StepAll(float deltaSeconds, ReadOnlySpan<Quaternion> defaultTargetPose)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(deltaSeconds);
        if (defaultTargetPose.Length < RagdollRig.BoneCount)
            throw new ArgumentException($"Expected at least {RagdollRig.BoneCount} target rotations.", nameof(defaultTargetPose));

        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.State == ActiveRagdollState.Inactive)
                continue;

            var rig = slot.Rig;
            if (slot.State == ActiveRagdollState.Limp && rig.IsSettled && !rig.IsAwake)
                continue;
            slot.StateElapsed += deltaSeconds;

            if (rig.CurrentMotorMultiplier > 0f && (!slot.HasInitialPose || !slot.IsFatal))
            {
                var target = slot.HasInitialPose ? slot.AnimationTarget.AsSpan() : defaultTargetPose[..RagdollRig.BoneCount];
                if (slot.TargetDirty || !target.SequenceEqual(slot.AppliedTarget))
                {
                    rig.SetTargetPose(target, in slot.Profile);
                    target.CopyTo(slot.AppliedTarget);
                    slot.TargetDirty = false;
                }
            }

            rig.StepReflexes(deltaSeconds);

            if (slot.IsFatal)
            {
                if (rig.CurrentMotorMultiplier <= 0f)
                {
                    slot.State = ActiveRagdollState.Limp;
                    slot.BlendWeight = 1f;
                }
                continue;
            }

            if (rig.IsBracingForImpact && slot.State == ActiveRagdollState.PhysicalHitReaction)
            {
                slot.State = ActiveRagdollState.FallingBrace;
            }
            else if (slot.State is ActiveRagdollState.PhysicalHitReaction or ActiveRagdollState.FallingBrace)
            {
                if (!rig.IsBracingForImpact && slot.StateElapsed >= slot.ReactionDuration)
                {
                    slot.State = ActiveRagdollState.BlendingToAnimation;
                    slot.StateElapsed = 0f;
                }
            }
            else if (slot.State == ActiveRagdollState.BlendingToAnimation)
            {
                var t = slot.BlendBackDuration > 1e-4f
                    ? Math.Clamp(slot.StateElapsed / slot.BlendBackDuration, 0f, 1f)
                    : 1f;
                slot.BlendWeight = 1f - t;
                if (t >= 1f)
                {
                    Retire(slot);
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        for (var i = 0; i < _slots.Length; i++)
        {
            _slots[i].Rig.Dispose();
            _slots[i].State = ActiveRagdollState.Inactive;
        }
    }

    public ActiveRagdollSlotView TriggerHitReaction(
        int entityId,
        Vector3 rootPosition,
        Quaternion rootOrientation,
        RagdollBone bone,
        Vector3 impulse,
        Vector3 worldHitPoint,
        bool isFatal,
        in RagdollMotorProfile profile,
        ReadOnlySpan<RagdollBonePose> initialPose = default,
        uint absentBones = 0,
        RagdollShape? shape = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var slot = AcquireSlot(entityId, out var alreadyOwnedByEntity);
        if (!alreadyOwnedByEntity || (!initialPose.IsEmpty && slot.BlendWeight < 1f))
        {
            if (!slot.HasInitialPose && slot.Rig.IsIntact &&
                initialPose.IsEmpty && absentBones == 0 && slot.Rig.Shape == (shape ?? RagdollShape.Average))
            {
                slot.Rig.ResetToPose(rootPosition, rootOrientation);
            }
            else
            {
                Retire(slot);
                slot.Rig.Activate(rootPosition, rootOrientation, initialPose, absentBones, shape);
            }
            slot.HasInitialPose = !initialPose.IsEmpty;
        }
        if (slot.HasInitialPose && !initialPose.IsEmpty)
        {
            Span<Quaternion> targets = slot.AnimationTarget;
            for (var i = 0; i < targets.Length; i++)
                targets[i] = initialPose[i].Body.Orientation == default ? rootOrientation : initialPose[i].Body.Orientation;
            slot.Rig.SetTargetPose(targets, in profile);
        }

        slot.EntityId = entityId;
        slot.Profile = profile;
        slot.TargetDirty = true;
        slot.IsFatal = isFatal;
        slot.StateElapsed = 0f;
        slot.BlendWeight = 1f;
        slot.ReactionDuration = 0.45f;
        slot.BlendBackDuration = 0.25f;
        slot.SequenceNumber = ++_sequenceCounter;

        slot.Rig.ApplyHitImpulse(bone, impulse, worldHitPoint, stiffnessDrop: isFatal ? 0.85f : 0.75f, recoverySeconds: isFatal ? 0.80f : 0.45f);

        if (isFatal)
        {
            slot.State = ActiveRagdollState.StumbleToDeath;
            slot.Rig.BeginStumbleToDeath(fadeDurationSeconds: 0.65f);
        }
        else
        {
            slot.State = ActiveRagdollState.PhysicalHitReaction;
        }

        return slot.ToView();
    }

    public void SetAnimationTarget(int entityId, ReadOnlySpan<Quaternion> target)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var slot in _slots)
        {
            if (slot.State != ActiveRagdollState.Inactive && slot.EntityId == entityId && slot.HasInitialPose && !slot.IsFatal)
            {
                target[..RagdollRig.BoneCount].CopyTo(slot.AnimationTarget);
                return;
            }
        }
    }

    private static void Retire(Slot slot)
    {
        slot.Rig.Deactivate();
        slot.State = ActiveRagdollState.Inactive;
        slot.EntityId = 0;
        slot.BlendWeight = 0f;
    }

    private Slot AcquireSlot(int entityId, out bool alreadyOwnedByEntity)
    {
        Slot? firstInactive = null;
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.State != ActiveRagdollState.Inactive && slot.EntityId == entityId)
            {
                alreadyOwnedByEntity = true;
                return slot;
            }
            if (firstInactive is null && slot.State == ActiveRagdollState.Inactive)
                firstInactive = slot;
        }

        alreadyOwnedByEntity = false;
        if (firstInactive is not null)
            return firstInactive;

        var bestSlot = _slots[0];
        var bestPriority = GetEvictionPriority(bestSlot.State);
        for (var i = 1; i < _slots.Length; i++)
        {
            var candidate = _slots[i];
            var candidatePriority = GetEvictionPriority(candidate.State);
            if (candidatePriority > bestPriority ||
                (candidatePriority == bestPriority && candidate.SequenceNumber < bestSlot.SequenceNumber))
            {
                bestSlot = candidate;
                bestPriority = candidatePriority;
            }
        }

        return bestSlot;
    }

    private static int GetEvictionPriority(ActiveRagdollState state) => state switch
    {
        ActiveRagdollState.Inactive => 6,
        ActiveRagdollState.Limp => 5,
        ActiveRagdollState.SettledForGetUp => 4,
        ActiveRagdollState.BlendingToAnimation => 3,
        ActiveRagdollState.PhysicalHitReaction => 2,
        ActiveRagdollState.FallingBrace => 1,
        ActiveRagdollState.StumbleToDeath => 0,
        _ => 0
    };

    private sealed class Slot(RagdollRig rig)
    {
        public readonly RagdollRig Rig = rig;
        public readonly Quaternion[] AnimationTarget = new Quaternion[RagdollRig.BoneCount];
        public readonly Quaternion[] AppliedTarget = new Quaternion[RagdollRig.BoneCount];
        public int EntityId;
        public ActiveRagdollState State;
        public RagdollMotorProfile Profile;
        public float StateElapsed;
        public float BlendWeight;
        public float ReactionDuration;
        public float BlendBackDuration;
        public bool IsFatal;
        public bool HasInitialPose;
        public bool TargetDirty;
        public ulong SequenceNumber;

        public ActiveRagdollSlotView ToView() =>
            new(EntityId, State, Rig, BlendWeight, Rig.IsBracingForImpact, Rig.IsSettled, Rig.LyingOrientation);
    }
}
