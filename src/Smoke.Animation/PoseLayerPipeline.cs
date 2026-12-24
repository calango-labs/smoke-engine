using Smoke.Extensions;

namespace Smoke.Animation;

/// <summary>Ordered evaluation stages for layered pose composition.</summary>
public enum PoseLayerStage : byte
{
    Base = 0,
    UpperBody = 1,
    BodyAction = 2,
    FootPlacement = 3,
    AimAndWeapon = 4,
    Secondary = 5
}

/// <summary>Named pose layer slot with explicit stage, priority, and optional joint mask (<c>null</c> = full body).</summary>
public readonly record struct PoseLayerSlot(
    string Name,
    PoseLayerStage Stage,
    int Priority,
    BoneMask? Mask);

/// <summary>
/// Load-time compiled pose layer schedule that rejects ambiguous joint writers at the same stage and priority,
/// precomputes the final owner per joint, and applies masked or full-body layers with zero allocations.
/// </summary>
public sealed class PoseLayerPipeline
{
    private readonly PoseLayerSlot[] _orderedSlots;
    private readonly int[] _finalOwnerByJoint;

    private PoseLayerPipeline(int jointCount, PoseLayerSlot[] orderedSlots, int[] finalOwnerByJoint)
    {
        JointCount = jointCount;
        _orderedSlots = orderedSlots;
        _finalOwnerByJoint = finalOwnerByJoint;
    }

    public int JointCount { get; }
    public ReadOnlySpan<PoseLayerSlot> OrderedSlots => _orderedSlots;

    public static PoseLayerPipeline Compile(Skeleton skeleton, ReadOnlySpan<PoseLayerSlot> slots)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (slots.IsEmpty)
            throw new ArgumentException("At least one pose layer slot is required.", nameof(slots));

        var jointCount = skeleton.JointCount;
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in slots)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(slot.Name, nameof(slots));
            if (!Enum.IsDefined(slot.Stage))
                throw new ArgumentOutOfRangeException(nameof(slots), $"Invalid pose layer stage '{slot.Stage}'.");
            if (slot.Mask is not null && slot.Mask.JointCount != jointCount)
                throw new ArgumentException($"Layer '{slot.Name}' mask has {slot.Mask.JointCount} joints, expected {jointCount}.", nameof(slots));
            if (!seenNames.Add(slot.Name))
                throw new ArgumentException($"Duplicate pose layer slot name '{slot.Name}'.", nameof(slots));
        }

        var ordered = slots.ToArray();
        Array.Sort(ordered, static (a, b) =>
        {
            var stageCmp = a.Stage.CompareTo(b.Stage);
            return stageCmp != 0 ? stageCmp : a.Priority.CompareTo(b.Priority);
        });

        for (var i = 0; i < ordered.Length - 1; i++)
        {
            var a = ordered[i];
            for (var j = i + 1; j < ordered.Length; j++)
            {
                var b = ordered[j];
                if (a.Stage != b.Stage || a.Priority != b.Priority)
                    break;
                if (MasksOverlap(a.Mask, b.Mask, jointCount))
                {
                    throw new InvalidOperationException(
                        $"Pose layer conflict between '{a.Name}' and '{b.Name}' at stage {a.Stage}, priority {a.Priority}.");
                }
            }
        }

        var owners = new int[jointCount];
        Array.Fill(owners, -1);
        for (var slotIndex = 0; slotIndex < ordered.Length; slotIndex++)
        {
            var mask = ordered[slotIndex].Mask;
            for (var joint = 0; joint < jointCount; joint++)
            {
                if (mask is null || mask.Weights[joint] > 0f)
                    owners[joint] = slotIndex;
            }
        }

        return new PoseLayerPipeline(jointCount, ordered, owners);
    }

    public string? FinalOwnerForJoint(int jointIndex)
    {
        if ((uint)jointIndex >= (uint)JointCount)
            throw new ArgumentOutOfRangeException(nameof(jointIndex));
        var owner = _finalOwnerByJoint[jointIndex];
        return owner >= 0 ? _orderedSlots[owner].Name : null;
    }

    public bool TryFindSlotIndex(string name, out int slotIndex)
    {
        for (var i = 0; i < _orderedSlots.Length; i++)
        {
            if (string.Equals(_orderedSlots[i].Name, name, StringComparison.Ordinal))
            {
                slotIndex = i;
                return true;
            }
        }
        slotIndex = -1;
        return false;
    }

    public void ApplyLayer(int slotIndex, ReadOnlySpan<JointTransform> layerPose, float weight, Span<JointTransform> targetPose)
    {
        if ((uint)slotIndex >= (uint)_orderedSlots.Length)
            throw new ArgumentOutOfRangeException(nameof(slotIndex));
        if (layerPose.Length != JointCount || targetPose.Length != JointCount)
            throw new ArgumentException($"Both poses require {JointCount} joints.");
        ArgumentOutOfRangeException.ThrowIfNotNormalized(weight);

        if (weight <= 0f)
            return;

        if (_orderedSlots[slotIndex].Mask is { } mask)
            PoseBlend.BlendMasked(targetPose, layerPose, mask, weight, targetPose);
        else
            PoseBlend.Lerp(targetPose, layerPose, weight, targetPose);
    }

    private static bool MasksOverlap(BoneMask? a, BoneMask? b, int jointCount)
    {
        if (a is null || b is null)
            return true;
        var wa = a.Weights;
        var wb = b.Weights;
        for (var j = 0; j < jointCount; j++)
        {
            if (wa[j] > 0f && wb[j] > 0f)
                return true;
        }
        return false;
    }
}
