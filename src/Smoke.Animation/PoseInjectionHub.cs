using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>Named injection sites inspired by UE5 AnimNext/UAF Injection Sites.</summary>
public enum PoseInjectionSite : byte
{
    BaseLocomotion = 0,
    FullBodyAction = 1,
    UpperBodyAction = 2,
    HandOverlay = 3,
    Additive = 4
}

/// <summary>Self-contained authored action specification injected into <see cref="PoseInjectionHub"/>.</summary>
public readonly record struct PoseActionSpec(
    string Name,
    AnimationClip Clip,
    PoseInjectionSite Site,
    BoneMask? Mask = null,
    float BlendInSeconds = 0.12f,
    float BlendOutSeconds = 0.16f,
    int Priority = 0,
    bool Interruptible = true,
    bool Loops = false,
    AnimationEventTrack? Events = null,
    MotionWarpWindow? WarpWindow = null);

/// <summary>Event emitted once per crossed marker during <see cref="PoseInjectionHub.StepAndApply"/>.</summary>
public readonly record struct PoseActionEvent(
    PoseInjectionSite Site,
    string ActionName,
    string EventName,
    float EventTimeSeconds);

/// <summary>
/// Composable, allocation-free action injection hub inspired by Unreal Engine 5 AnimNext Injection Sites.
/// Manages priority, interruption, non-duplicated events, per-site Dead Blending, and optional root Motion Warping
/// without requiring gameplay actions to edit the character rig monolith.
/// </summary>
public sealed class PoseInjectionHub
{
    public const int SiteCount = 5;

    private struct SiteSlot
    {
        public bool Active;
        public bool Exiting;
        public PoseActionSpec Spec;
        public float Elapsed;
        public float ActiveElapsed;
        public float PreviousElapsed;
        public float StartWeight;
        public float ExitElapsed;
        public float ExitDuration;
        public bool HasWarpTarget;
        public MotionWarpTarget WarpTarget;
    }

    private readonly SiteSlot[] _slots = new SiteSlot[SiteCount];
    private readonly PoseDeadBlender[] _deadBlenders = new PoseDeadBlender[SiteCount];
    private readonly JointTransform[] _actionPose;
    private readonly JointTransform[] _blendPose;

    public PoseInjectionHub(int jointCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(jointCount);
        JointCount = jointCount;
        _actionPose = new JointTransform[jointCount];
        _blendPose = new JointTransform[jointCount];
        for (var i = 0; i < SiteCount; i++)
            _deadBlenders[i] = new PoseDeadBlender(jointCount);
    }

    public int JointCount { get; }

    public bool IsSiteActive(PoseInjectionSite site) => _slots[ValidateSite(site)].Active;

    public string? ActiveActionName(PoseInjectionSite site)
    {
        var idx = ValidateSite(site);
        return _slots[idx].Active ? _slots[idx].Spec.Name : null;
    }

    public float ActiveActionPhase(PoseInjectionSite site)
    {
        ref readonly var s = ref _slots[ValidateSite(site)];
        if (!s.Active || s.Spec.Clip.Duration <= 1e-4f)
            return 0f;
        return Math.Clamp(s.Elapsed / s.Spec.Clip.Duration, 0f, 1f);
    }

    public void Reset()
    {
        for (var i = 0; i < SiteCount; i++)
        {
            _slots[i] = default;
            _deadBlenders[i].Reset();
        }
    }

    /// <summary>Attempts to inject an authored action into its target site, respecting priority and interruption policy.</summary>
    public bool TryInject(in PoseActionSpec spec, MotionWarpTarget? warpTarget = null, float initialElapsedSeconds = 0f)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.Name);
        ArgumentNullException.ThrowIfNull(spec.Clip);
        var idx = ValidateSite(spec.Site);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(spec.BlendInSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(spec.BlendOutSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(initialElapsedSeconds);
        if (spec.Mask is not null && spec.Mask.JointCount != JointCount)
            throw new ArgumentException($"Action '{spec.Name}' mask has {spec.Mask.JointCount} joints, expected {JointCount}.");

        ref var slot = ref _slots[idx];
        if (slot.Active && !slot.Exiting && !slot.Spec.Interruptible && spec.Priority <= slot.Spec.Priority)
            return false;
        if (slot.Active && !slot.Exiting && spec.Priority < slot.Spec.Priority)
            return false;

        var startWeight = ComputeSlotWeight(in slot);
        if (slot.Active)
            _deadBlenders[idx].Begin(spec.BlendInSeconds);

        var clampedElapsed = spec.Clip.Duration > 1e-4f ? Math.Clamp(initialElapsedSeconds, 0f, spec.Clip.Duration) : 0f;
        slot = new SiteSlot
        {
            Active = true,
            Exiting = false,
            Spec = spec,
            Elapsed = clampedElapsed,
            PreviousElapsed = clampedElapsed,
            StartWeight = startWeight,
            HasWarpTarget = warpTarget.HasValue,
            WarpTarget = warpTarget.GetValueOrDefault()
        };
        return true;
    }

    /// <summary>Cancels an active action on <paramref name="site"/> with smooth blend-out.</summary>
    public void Cancel(PoseInjectionSite site, float blendOutSeconds = -1f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(blendOutSeconds);
        var idx = ValidateSite(site);
        ref var slot = ref _slots[idx];
        if (!slot.Active || slot.Exiting)
            return;

        var fade = blendOutSeconds >= 0f ? blendOutSeconds : MathF.Max(0f, slot.Spec.BlendOutSeconds);
        if (fade <= 1e-4f)
        {
            slot = default;
            _deadBlenders[idx].Reset();
            return;
        }
        slot.Exiting = true;
        slot.ExitElapsed = 0f;
        slot.ExitDuration = fade;
    }

    /// <summary>
    /// Advances active injection sites, collects non-duplicated events, computes optional root warp deltas,
    /// and composites each site into <paramref name="pose"/> in deterministic site order. Zero allocations.
    /// </summary>
    public int StepAndApply(
        Skeleton skeleton,
        float deltaSeconds,
        Vector3 characterWorldPosition,
        float characterWorldYawRadians,
        Span<JointTransform> pose,
        Span<PoseActionEvent> triggeredEvents,
        out Vector3 rootWarpDelta,
        out float yawWarpDelta)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        if (skeleton.JointCount != JointCount || pose.Length != JointCount)
            throw new ArgumentException($"Skeleton and pose must have {JointCount} joints.");
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);

        var eventCount = 0;
        rootWarpDelta = Vector3.Zero;
        yawWarpDelta = 0f;

        for (var i = 0; i < SiteCount; i++)
        {
            ref var slot = ref _slots[i];
            if (!slot.Active)
                continue;

            var clip = slot.Spec.Clip;
            var duration = clip.Duration;
            if (duration <= 1e-4f)
            {
                slot = default;
                _deadBlenders[i].Reset();
                continue;
            }

            var prev = slot.Elapsed;
            var wasExiting = slot.Exiting;
            var wrapCount = 0.0;
            slot.PreviousElapsed = prev;
            if (!wasExiting)
            {
                slot.ActiveElapsed += deltaSeconds;
                if (slot.Spec.Loops)
                {
                    if (deltaSeconds > 0f)
                    {
                        var total = (double)prev + deltaSeconds;
                        double dDuration = duration;
                        if (total >= dDuration)
                        {
                            var remDouble = total % dDuration;
                            wrapCount = Math.Round((total - remDouble) / dDuration);
                            var rem = (float)remDouble;
                            slot.Elapsed = rem >= duration ? MathF.BitDecrement(duration) : rem;
                        }
                        else
                        {
                            var next = (float)total;
                            slot.Elapsed = next >= duration ? MathF.BitDecrement(duration) : next;
                        }
                    }
                }
                else
                {
                    var total = (double)prev + deltaSeconds;
                    slot.Elapsed = total >= duration ? duration : (float)total;
                    if (slot.Elapsed >= duration && slot.Spec.BlendOutSeconds > 1e-4f)
                    {
                        slot.Exiting = true;
                        slot.ExitElapsed = 0f;
                        slot.ExitDuration = slot.Spec.BlendOutSeconds;
                    }
                }
            }
            else
            {
                slot.ExitElapsed += deltaSeconds;
                if (slot.ExitElapsed >= slot.ExitDuration)
                {
                    slot = default;
                    _deadBlenders[i].Reset();
                    continue;
                }
            }

            // Collect events exactly once per crossed time marker while not already exiting.
            if (!wasExiting && deltaSeconds > 0f && slot.Spec.Events is { } eventTrack && eventCount < triggeredEvents.Length)
            {
                eventCount += eventTrack.EmitTriggered(
                    prev,
                    slot.Elapsed,
                    duration,
                    wrapCount,
                    slot.Spec.Site,
                    slot.Spec.Name,
                    triggeredEvents.Slice(eventCount));
            }

            // Compute optional Motion Warp delta for the active phase window (including final step reaching duration).
            if (!wasExiting && slot.HasWarpTarget && slot.Spec.WarpWindow is { } window)
            {
                var prevPhase = Math.Clamp(prev / duration, 0f, 1f);
                var curPhase = Math.Clamp(slot.Elapsed / duration, 0f, 1f);
                if (MotionWarper.ComputeStepDelta(characterWorldPosition + rootWarpDelta,
                        characterWorldYawRadians + yawWarpDelta, prevPhase, curPhase,
                        in window, in slot.WarpTarget, out var stepPos, out var stepYaw))
                {
                    rootWarpDelta += stepPos;
                    yawWarpDelta += stepYaw;
                }
            }

            // Compute smooth blend weight using monotonic active time so looping clips never re-fade on wrap
            // and replacements preserve the outgoing slot's current weight while Dead Blending A -> B.
            var weight = ComputeSlotWeight(in slot);
            if (!slot.Spec.Loops && !slot.Exiting && slot.Elapsed >= duration && slot.Spec.BlendOutSeconds <= 1e-4f)
            {
                slot = default;
                _deadBlenders[i].Reset();
                continue;
            }

            if (slot.Spec.Site == PoseInjectionSite.Additive)
            {
                // Sample additive clip over rest pose so non-animated joints contribute zero delta.
                skeleton.RestPose.CopyTo(_actionPose);
                clip.Sample(Math.Clamp(slot.Elapsed, 0f, duration), _actionPose);
                _deadBlenders[i].Apply(_actionPose, deltaSeconds);
                _deadBlenders[i].Observe(_actionPose, deltaSeconds);
                if (slot.Spec.Mask is { } additiveMask)
                {
                    PoseBlend.AddAdditive(pose, _actionPose, skeleton.RestPose, weight, _blendPose);
                    PoseBlend.BlendMasked(pose, _blendPose, additiveMask, 1f, pose);
                }
                else
                {
                    PoseBlend.AddAdditive(pose, _actionPose, skeleton.RestPose, weight, pose);
                }
            }
            else
            {
                pose.CopyTo(_actionPose);
                clip.Sample(Math.Clamp(slot.Elapsed, 0f, duration), _actionPose);
                _deadBlenders[i].Apply(_actionPose, deltaSeconds);
                _deadBlenders[i].Observe(_actionPose, deltaSeconds);
                if (slot.Spec.Mask is { } mask)
                    PoseBlend.BlendMasked(pose, _actionPose, mask, weight, pose);
                else
                    PoseBlend.Lerp(pose, _actionPose, weight, pose);
            }
        }

        return eventCount;
    }

    private static int ValidateSite(PoseInjectionSite site)
    {
        var idx = (int)site;
        if ((uint)idx >= SiteCount)
            throw new ArgumentOutOfRangeException(nameof(site), "Invalid injection site.");
        return idx;
    }

    private static float ComputeSlotWeight(in SiteSlot slot)
    {
        if (!slot.Active)
            return 0f;
        var weight = 1f;
        if (slot.Spec.BlendInSeconds > 1e-4f && slot.ActiveElapsed < slot.Spec.BlendInSeconds)
            weight = float.Lerp(slot.StartWeight, 1f, SmoothStep01(slot.ActiveElapsed / slot.Spec.BlendInSeconds));
        if (slot.Exiting && slot.ExitDuration > 1e-4f)
            weight = MathF.Min(weight, 1f - SmoothStep01(slot.ExitElapsed / slot.ExitDuration));
        return weight;
    }

    private static float SmoothStep01(float x)
    {
        var t = Math.Clamp(x, 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
