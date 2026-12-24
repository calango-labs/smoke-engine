namespace Smoke.Animation;

/// <summary>Humanoid landmarks, independent of the joint order in a skin.</summary>
public enum HumanoidBone
{
    Hips,
    Spine,
    Spine1,
    Chest,
    Neck,
    Head,
    LeftShoulder,
    RightShoulder,
    LeftUpperArm,
    RightUpperArm,
    LeftLowerArm,
    RightLowerArm,
    LeftHand,
    RightHand,
    LeftUpperLeg,
    RightUpperLeg,
    LeftLowerLeg,
    RightLowerLeg,
    LeftFoot,
    RightFoot,
    LeftToe,
    RightToe,
    LeftIndex1,
    LeftIndex2,
    LeftIndex3,
    LeftMiddle1,
    LeftMiddle2,
    LeftMiddle3,
    LeftRing1,
    LeftRing2,
    LeftRing3,
    LeftPinky1,
    LeftPinky2,
    LeftPinky3,
    LeftThumb1,
    LeftThumb2,
    LeftThumb3,
    RightIndex1,
    RightIndex2,
    RightIndex3,
    RightMiddle1,
    RightMiddle2,
    RightMiddle3,
    RightRing1,
    RightRing2,
    RightRing3,
    RightPinky1,
    RightPinky2,
    RightPinky3,
    RightThumb1,
    RightThumb2,
    RightThumb3,
}

/// <summary>Ordered alternate joint names per landmark. Exact canonical names take precedence.</summary>
public sealed class HumanoidRigProfile
{
    private readonly Dictionary<HumanoidBone, string[]> _aliases = new();

    public HumanoidRigProfile(IReadOnlyDictionary<HumanoidBone, string[]> aliases)
    {
        ArgumentNullException.ThrowIfNull(aliases);
        foreach (var (bone, names) in aliases)
        {
            if (!Enum.IsDefined(bone) || names is null || Array.Exists(names, string.IsNullOrWhiteSpace))
                throw new ArgumentException("Expected a valid landmark and nonempty joint names.", nameof(aliases));
            _aliases.Add(bone, [.. names]);
        }
    }

    internal ReadOnlySpan<string> Aliases(HumanoidBone bone) => _aliases.GetValueOrDefault(bone);
}

/// <summary>Palette indices resolved once per skeleton. Unmapped landmarks return -1.</summary>
public sealed class HumanoidRig
{
    private static string CanonicalName(HumanoidBone bone) => bone switch
    {
        HumanoidBone.Hips => "Hips",
        HumanoidBone.Spine => "Spine",
        HumanoidBone.Spine1 => "Spine1",
        HumanoidBone.Chest => "Chest",
        HumanoidBone.Neck => "Neck",
        HumanoidBone.Head => "Head",
        HumanoidBone.LeftShoulder => "Shoulder.L",
        HumanoidBone.RightShoulder => "Shoulder.R",
        HumanoidBone.LeftUpperArm => "UpperArm.L",
        HumanoidBone.RightUpperArm => "UpperArm.R",
        HumanoidBone.LeftLowerArm => "LowerArm.L",
        HumanoidBone.RightLowerArm => "LowerArm.R",
        HumanoidBone.LeftHand => "Hand.L",
        HumanoidBone.RightHand => "Hand.R",
        HumanoidBone.LeftUpperLeg => "UpperLeg.L",
        HumanoidBone.RightUpperLeg => "UpperLeg.R",
        HumanoidBone.LeftLowerLeg => "LowerLeg.L",
        HumanoidBone.RightLowerLeg => "LowerLeg.R",
        HumanoidBone.LeftFoot => "Foot.L",
        HumanoidBone.RightFoot => "Foot.R",
        HumanoidBone.LeftToe => "Toe.L",
        HumanoidBone.RightToe => "Toe.R",
        HumanoidBone.LeftIndex1 => "Index1.L",
        HumanoidBone.LeftIndex2 => "Index2.L",
        HumanoidBone.LeftIndex3 => "Index3.L",
        HumanoidBone.LeftMiddle1 => "Middle1.L",
        HumanoidBone.LeftMiddle2 => "Middle2.L",
        HumanoidBone.LeftMiddle3 => "Middle3.L",
        HumanoidBone.LeftRing1 => "Ring1.L",
        HumanoidBone.LeftRing2 => "Ring2.L",
        HumanoidBone.LeftRing3 => "Ring3.L",
        HumanoidBone.LeftPinky1 => "Pinky1.L",
        HumanoidBone.LeftPinky2 => "Pinky2.L",
        HumanoidBone.LeftPinky3 => "Pinky3.L",
        HumanoidBone.LeftThumb1 => "Thumb1.L",
        HumanoidBone.LeftThumb2 => "Thumb2.L",
        HumanoidBone.LeftThumb3 => "Thumb3.L",
        HumanoidBone.RightIndex1 => "Index1.R",
        HumanoidBone.RightIndex2 => "Index2.R",
        HumanoidBone.RightIndex3 => "Index3.R",
        HumanoidBone.RightMiddle1 => "Middle1.R",
        HumanoidBone.RightMiddle2 => "Middle2.R",
        HumanoidBone.RightMiddle3 => "Middle3.R",
        HumanoidBone.RightRing1 => "Ring1.R",
        HumanoidBone.RightRing2 => "Ring2.R",
        HumanoidBone.RightRing3 => "Ring3.R",
        HumanoidBone.RightPinky1 => "Pinky1.R",
        HumanoidBone.RightPinky2 => "Pinky2.R",
        HumanoidBone.RightPinky3 => "Pinky3.R",
        HumanoidBone.RightThumb1 => "Thumb1.R",
        HumanoidBone.RightThumb2 => "Thumb2.R",
        HumanoidBone.RightThumb3 => "Thumb3.R",
        _ => throw new ArgumentOutOfRangeException(nameof(bone))
    };

    private readonly int[] _indices = new int[AllBones.Length];

    internal HumanoidRig(Skeleton skeleton, HumanoidRigProfile? profile)
    {
        for (var i = 0; i < _indices.Length; i++)
        {
            _indices[i] = skeleton.IndexOf(CanonicalName((HumanoidBone)i));
            if (_indices[i] >= 0 || profile is null)
                continue;
            foreach (var alias in profile.Aliases((HumanoidBone)i))
            {
                _indices[i] = skeleton.IndexOf(alias);
                if (_indices[i] >= 0)
                    break;
            }
        }
    }

    public int this[HumanoidBone bone] => _indices[(int)bone];

    private static readonly HumanoidBone[] AllBones = Enum.GetValues<HumanoidBone>();
    internal static ReadOnlySpan<HumanoidBone> Bones => AllBones;
}
