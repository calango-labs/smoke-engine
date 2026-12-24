namespace Smoke.Animation;

public enum AnimationDetailLevel : byte { Full, Medium, Throttled }

/// <summary>Distance thresholds and sampling intervals for CPU animation LOD.</summary>
public readonly record struct AnimationLodPolicy
{
    public static AnimationLodPolicy Default { get; } = new(8f, 14f, 0.75f, 2, 4);

    public AnimationLodPolicy(float nearDistance, float farDistance, float hysteresis = 0.75f, int middleInterval = 2, int farInterval = 4)
    {
        if (!float.IsFinite(nearDistance) || nearDistance <= 0f)
            throw new ArgumentOutOfRangeException(nameof(nearDistance));
        if (!float.IsFinite(farDistance) || farDistance <= nearDistance)
            throw new ArgumentOutOfRangeException(nameof(farDistance));
        if (!float.IsFinite(hysteresis) || hysteresis < 0f || hysteresis >= (farDistance - nearDistance) * 0.5f || hysteresis >= nearDistance)
            throw new ArgumentOutOfRangeException(nameof(hysteresis));
        if (middleInterval < 1)
            throw new ArgumentOutOfRangeException(nameof(middleInterval));
        if (farInterval < middleInterval)
            throw new ArgumentOutOfRangeException(nameof(farInterval));

        NearDistance = nearDistance;
        FarDistance = farDistance;
        Hysteresis = hysteresis;
        MiddleInterval = middleInterval;
        FarInterval = farInterval;
    }

    public float NearDistance { get; }
    public float FarDistance { get; }
    public float Hysteresis { get; }
    public int MiddleInterval { get; }
    public int FarInterval { get; }
}

/// <summary>Tracks which character and sample cadence own one cached joint palette slot.</summary>
public struct AnimationCadenceLod
{
    private int _owner;
    private int _interval;
    private ulong _lastSample;
    private bool _visible;

    /// <summary>Whether the slot samples its pose less often than once per present.</summary>
    public readonly bool Reduced => _interval > 1;

    /// <summary>Current frame cadence interval (1, MiddleInterval, or FarInterval).</summary>
    public readonly int Interval => _interval;
    public AnimationDetailLevel Level { get; private set; }

    /// <summary>Chooses when to replace the palette using <see cref="AnimationLodPolicy.Default"/>.</summary>
    public bool ShouldSample(int owner, ulong presented, float distanceSquared, bool restarted) =>
        ShouldSample(owner, presented, distanceSquared, restarted, AnimationLodPolicy.Default);

    /// <summary>Chooses when to replace the palette without changing the character's locomotion clock.</summary>
    public bool ShouldSample(int owner, ulong presented, float distanceSquared, bool restarted, in AnimationLodPolicy policy)
        => ShouldSample(owner, presented, distanceSquared, restarted, visible: true, important: false, policy.FarInterval, in policy);

    public bool ShouldSample(int owner, ulong presented, float distanceSquared, bool restarted,
        bool visible, bool important, int offscreenInterval, in AnimationLodPolicy policy)
    {
        var previous = !restarted && _owner == owner && _visible == visible ? _interval : 0;
        var level = important ? AnimationDetailLevel.Full : !visible ? AnimationDetailLevel.Throttled :
            SelectLevel(distanceSquared, previous, Level, in policy);
        var interval = level switch
        {
            AnimationDetailLevel.Full => 1,
            AnimationDetailLevel.Medium => policy.MiddleInterval,
            _ => visible ? policy.FarInterval : offscreenInterval
        };
        if (interval == previous &&
            Level == level &&
            (_lastSample == presented || (presented + (ulong)owner) % (ulong)interval != 0))
            return false;

        _owner = owner;
        _interval = interval;
        _lastSample = presented;
        _visible = visible;
        Level = level;
        return true;
    }

    private static AnimationDetailLevel SelectLevel(float distanceSquared, int previous, AnimationDetailLevel previousLevel,
        in AnimationLodPolicy policy)
    {
        var near = previous switch
        {
            0 => policy.NearDistance,
            _ when previousLevel == AnimationDetailLevel.Full => policy.NearDistance + policy.Hysteresis,
            _ => policy.NearDistance - policy.Hysteresis
        };
        if (distanceSquared <= near * near)
            return AnimationDetailLevel.Full;

        var far = previous switch
        {
            0 => policy.FarDistance,
            _ when previousLevel == AnimationDetailLevel.Throttled => policy.FarDistance - policy.Hysteresis,
            _ => policy.FarDistance + policy.Hysteresis
        };
        return distanceSquared <= far * far ? AnimationDetailLevel.Medium : AnimationDetailLevel.Throttled;
    }
}
