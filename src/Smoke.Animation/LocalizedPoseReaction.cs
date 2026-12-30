using System.Numerics;

namespace Smoke.Animation;

/// <summary>Parameters describing a transient localized pose reaction (e.g., directional flinch or limb kick).</summary>
public readonly record struct LocalizedPoseReactionSpec(
    int PrimaryJoint,
    Vector3 ModelRotationAxis,
    float PeakAngleRadians,
    float AttackSeconds,
    float ReleaseSeconds,
    float Weight = 1f,
    BoneMask? Mask = null,
    int AncestorDepth = 0,
    float AncestorFalloff = 0.5f,
    Vector3 LocalTranslationKick = default);

/// <summary>
/// Opt-in, allocation-free (after construction) procedural localized pose reaction layer.
/// Applies weighted, smoothly enveloped model-space rotational and local translational reactions
/// to a single joint, an ancestor chain, or a <see cref="BoneMask"/> without replacing the underlying
/// locomotion/action clip or disturbing root motion.
/// </summary>
public sealed class LocalizedPoseReaction
{
    private struct ReactionSlot
    {
        public bool Active;
        public LocalizedPoseReactionSpec Spec;
        public Vector3 UnitAxis;
        public float Elapsed;
        public float CurrentEnvelope;
        public ulong Sequence;
    }

    private readonly ReactionSlot[] _slots;
    private ulong _sequenceCounter;

    public LocalizedPoseReaction(int maxConcurrentReactions = 4)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentReactions);
        _slots = new ReactionSlot[maxConcurrentReactions];
    }

    public int Capacity => _slots.Length;

    public int ActiveCount
    {
        get
        {
            var count = 0;
            for (var i = 0; i < _slots.Length; i++)
                if (_slots[i].Active)
                    count++;
            return count;
        }
    }

    /// <summary>Triggers a localized reaction, reusing a free slot or replacing the weakest/oldest slot.</summary>
    public bool Trigger(in LocalizedPoseReactionSpec spec)
    {
        if (spec.Mask is null && spec.PrimaryJoint < 0)
            throw new ArgumentOutOfRangeException(nameof(spec), "PrimaryJoint must be non-negative when Mask is null.");
        if (!float.IsFinite(spec.PeakAngleRadians) ||
            !float.IsFinite(spec.AttackSeconds) || spec.AttackSeconds < 0f ||
            !float.IsFinite(spec.ReleaseSeconds) || spec.ReleaseSeconds <= 0f ||
            !float.IsFinite(spec.Weight) || spec.Weight < 0f || spec.Weight > 1f ||
            !float.IsFinite(spec.AncestorFalloff) || spec.AncestorFalloff < 0f || spec.AncestorFalloff > 1f ||
            spec.AncestorDepth < 0 ||
            !IsFinite(spec.ModelRotationAxis) || !IsFinite(spec.LocalTranslationKick))
        {
            throw new ArgumentOutOfRangeException(nameof(spec), "Reaction parameters must be finite and within valid bounds.");
        }

        if (spec.Weight <= 0f)
            return false;

        var axisLenSq = spec.ModelRotationAxis.LengthSquared();
        var unitAxis = axisLenSq > 1e-12f ? spec.ModelRotationAxis / MathF.Sqrt(axisLenSq) : Vector3.Zero;
        if (unitAxis == Vector3.Zero && spec.LocalTranslationKick == Vector3.Zero)
            return false;

        var targetSlot = SelectSlot();
        var initialEnvelope = spec.AttackSeconds <= 1e-6f ? 1f : 0f;
        _slots[targetSlot] = new ReactionSlot
        {
            Active = true,
            Spec = spec,
            UnitAxis = unitAxis,
            Elapsed = 0f,
            CurrentEnvelope = initialEnvelope,
            Sequence = ++_sequenceCounter
        };
        return true;
    }

    /// <summary>Advances all active reaction envelopes by <paramref name="deltaSeconds"/>.</summary>
    public void Step(float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds), "Delta time must be finite and non-negative.");
        if (deltaSeconds == 0f)
            return;

        for (var i = 0; i < _slots.Length; i++)
        {
            ref var slot = ref _slots[i];
            if (!slot.Active)
                continue;

            slot.Elapsed += deltaSeconds;
            var total = slot.Spec.AttackSeconds + slot.Spec.ReleaseSeconds;
            if (slot.Elapsed >= total)
            {
                slot = default;
                continue;
            }

            if (slot.Spec.AttackSeconds > 1e-6f && slot.Elapsed < slot.Spec.AttackSeconds)
            {
                slot.CurrentEnvelope = SmoothStep(slot.Elapsed / slot.Spec.AttackSeconds);
            }
            else
            {
                var releaseElapsed = slot.Elapsed - slot.Spec.AttackSeconds;
                var t = Math.Clamp(releaseElapsed / slot.Spec.ReleaseSeconds, 0f, 1f);
                slot.CurrentEnvelope = 1f - SmoothStep(t);
            }
        }
    }

    /// <summary>Immediately stops all active reactions and clears state.</summary>
    public void Reset() => Array.Clear(_slots);

    /// <summary>
    /// Applies all active localized reactions onto <paramref name="localPose"/> using caller-owned
    /// <paramref name="modelScratch"/>. Zero-weight or inactive reactions leave <paramref name="localPose"/> untouched.
    /// </summary>
    public void Apply(
        Skeleton skeleton,
        Span<JointTransform> localPose,
        Span<Matrix4x4> modelScratch,
        bool preserveRootJoints = true)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (localPose.Length != skeleton.JointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} local pose entries.", nameof(localPose));
        if (modelScratch.Length != skeleton.JointCount)
            throw new ArgumentException($"Expected {skeleton.JointCount} model scratch entries.", nameof(modelScratch));

        var hasActive = false;
        for (var i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].Active && _slots[i].CurrentEnvelope * _slots[i].Spec.Weight > 0f)
            {
                hasActive = true;
                break;
            }
        }
        if (!hasActive)
            return;

        SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelScratch);
        var parents = skeleton.Parents;
        var order = skeleton.EvaluationOrder;

        for (var s = 0; s < _slots.Length; s++)
        {
            ref readonly var slot = ref _slots[s];
            if (!slot.Active)
                continue;

            var baseWeight = slot.CurrentEnvelope * slot.Spec.Weight;
            if (baseWeight <= 0f)
                continue;

            var mask = slot.Spec.Mask;
            if (mask is not null && mask.JointCount != skeleton.JointCount)
                throw new ArgumentException($"BoneMask has {mask.JointCount} joints, expected {skeleton.JointCount}.", nameof(skeleton));

            var anyModified = false;
            if (mask is not null)
            {
                var weights = mask.Weights;
                for (var oi = 0; oi < order.Length; oi++)
                {
                    var joint = order[oi];
                    var w = weights[joint] * baseWeight;
                    if (w <= 0f)
                        continue;
                    if (preserveRootJoints && parents[joint] < 0)
                        continue;

                    ApplyToJoint(skeleton, localPose, modelScratch, joint, slot.UnitAxis,
                        slot.Spec.PeakAngleRadians * w, slot.Spec.LocalTranslationKick * w);
                    anyModified = true;
                }
            }
            else if ((uint)slot.Spec.PrimaryJoint < (uint)skeleton.JointCount)
            {
                var joint = slot.Spec.PrimaryJoint;
                var falloff = 1f;
                for (var depth = 0; depth <= slot.Spec.AncestorDepth && joint >= 0; depth++)
                {
                    var w = baseWeight * falloff;
                    if (w > 0f && (!preserveRootJoints || parents[joint] >= 0))
                    {
                        ApplyToJoint(skeleton, localPose, modelScratch, joint, slot.UnitAxis,
                            slot.Spec.PeakAngleRadians * w, slot.Spec.LocalTranslationKick * w);
                        anyModified = true;
                    }
                    joint = parents[joint];
                    falloff *= slot.Spec.AncestorFalloff;
                }
            }

            if (anyModified)
                SkeletonPose.ComputeModelTransforms(skeleton, localPose, modelScratch);
        }
    }

    private static void ApplyToJoint(
        Skeleton skeleton,
        Span<JointTransform> localPose,
        ReadOnlySpan<Matrix4x4> modelScratch,
        int joint,
        Vector3 unitAxis,
        float angleRadians,
        Vector3 translationDelta)
    {
        if (unitAxis != Vector3.Zero && MathF.Abs(angleRadians) > 1e-6f)
        {
            var modelDelta = Quaternion.CreateFromAxisAngle(unitAxis, angleRadians);
            PoseEdit.RotateInModelSpace(skeleton, localPose, modelScratch, joint, modelDelta);
        }

        if (translationDelta != Vector3.Zero)
        {
            var current = localPose[joint];
            localPose[joint] = current with { Translation = current.Translation + translationDelta };
        }
    }

    private int SelectSlot()
    {
        var best = 0;
        var bestWeight = float.PositiveInfinity;
        var bestSeq = ulong.MaxValue;

        for (var i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].Active)
                return i;

            var eff = _slots[i].CurrentEnvelope * _slots[i].Spec.Weight;
            if (eff < bestWeight || (eff == bestWeight && _slots[i].Sequence < bestSeq))
            {
                best = i;
                bestWeight = eff;
                bestSeq = _slots[i].Sequence;
            }
        }

        return best;
    }

    private static float SmoothStep(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
