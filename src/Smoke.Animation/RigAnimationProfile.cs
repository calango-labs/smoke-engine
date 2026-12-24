namespace Smoke.Animation;

public readonly record struct RigClipBinding(int Id, string Name);
public readonly record struct RigSocketBinding(string Name, int Joint);

/// <summary>Resolves catalog slots once against a skeleton. Missing clips leave an empty slot for the caller's fallback.</summary>
public sealed class RigAnimationProfile
{
    private readonly AnimationClip?[] _clips;

    public RigAnimationProfile(Skeleton skeleton, int clipCount, ReadOnlySpan<RigClipBinding> bindings,
        Func<string, AnimationClip?> resolve, ReadOnlySpan<RigSocketBinding> sockets, Action<string> report)
    {
        Skeleton = skeleton;
        _clips = new AnimationClip?[clipCount];
        var seen = new bool[clipCount];
        foreach (ref readonly var binding in bindings)
        {
            if ((uint)binding.Id >= (uint)clipCount || seen[binding.Id])
                throw new ArgumentException($"Invalid or duplicate clip slot {binding.Id}.", nameof(bindings));
            seen[binding.Id] = true;
            var clip = resolve(binding.Name);
            if (clip is null || clip.Duration <= 1e-4f || clip.JointCount != skeleton.JointCount)
                report($"Clip '{binding.Name}' is missing, empty or incompatible with the rig. Slot {binding.Id} is unbound.");
            else
                _clips[binding.Id] = clip;
        }
        foreach (ref readonly var socket in sockets)
        {
            if ((uint)socket.Joint >= (uint)skeleton.JointCount)
                report($"Socket or joint '{socket.Name}' is missing from the rig.");
        }
    }

    public Skeleton Skeleton { get; }
    public AnimationClip? this[int id] => _clips[id];

}
