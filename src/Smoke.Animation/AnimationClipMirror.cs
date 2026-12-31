using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Bakes a left-right mirrored copy of a clip, so one authored action (getting out of the driver door) also serves
/// the other side (getting out of the passenger door).
/// </summary>
/// <remarks>
/// Each frame is mirrored in model space across the model's X = 0 plane: a joint takes the mirrored model transform
/// of its counterpart on the other side (Left/Right, .L/.R, _L/_R in its name; centre joints take their own). Left
/// and right bones of a rig rarely have mirrored local axes, so each joint's rest frame is restored with a fixed
/// correction measured on the rest pose; the mirrored rest pose is therefore the rest pose itself, and skinning sees
/// ordinary joint rotations. Keys are baked at a fixed rate with linear interpolation. Loading-time only: it allocates.
/// </remarks>
public static class AnimationClipMirror
{
    public static AnimationClip Mirror(Skeleton skeleton, AnimationClip clip, float framesPerSecond = 30f)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(clip);
        if (clip.JointCount != skeleton.JointCount)
            throw new ArgumentException("The clip and the skeleton have different joint counts.", nameof(clip));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(framesPerSecond);

        var count = skeleton.JointCount;
        var counterpart = new int[count];
        for (var joint = 0; joint < count; joint++)
            counterpart[joint] = Counterpart(skeleton, joint);

        var pose = new JointTransform[count];
        var model = new Matrix4x4[count];
        var mirrored = new Matrix4x4[count];

        // Correction that turns the mirrored counterpart's rest frame into this joint's rest frame.
        SkeletonPose.ComputeModelTransforms(skeleton, skeleton.RestPose, model);
        var correction = new Matrix4x4[count];
        for (var joint = 0; joint < count; joint++)
        {
            Matrix4x4.Invert(Reflect(model[counterpart[joint]]), out var inverse);
            correction[joint] = model[joint] * inverse;
        }

        var frames = Math.Max(2, (int)MathF.Ceiling(clip.Duration * framesPerSecond) + 1);
        var times = new float[frames];
        var translations = new Vector4[count][];
        var rotations = new Vector4[count][];
        for (var joint = 0; joint < count; joint++)
        {
            translations[joint] = new Vector4[frames];
            rotations[joint] = new Vector4[frames];
        }

        for (var frame = 0; frame < frames; frame++)
        {
            var time = frame == frames - 1 ? clip.Duration : MathF.Min(frame / framesPerSecond, clip.Duration);
            if (frame > 0 && time <= times[frame - 1])
                time = times[frame - 1] + 1e-4f;
            times[frame] = time;

            SkeletonPose.CopyRestPose(skeleton, pose);
            clip.Sample(MathF.Min(time, clip.Duration), pose);
            SkeletonPose.ComputeModelTransforms(skeleton, pose, model);
            for (var joint = 0; joint < count; joint++)
                mirrored[joint] = correction[joint] * Reflect(model[counterpart[joint]]);

            for (var joint = 0; joint < count; joint++)
            {
                var parent = skeleton.Parents[joint];
                var parentModel = parent >= 0 ? mirrored[parent] : skeleton.GetRootParentTransform(joint);
                Matrix4x4.Invert(parentModel, out var inverseParent);
                var local = mirrored[joint] * inverseParent;
                Matrix4x4.Decompose(local, out _, out var rotation, out var translation);
                rotation = Quaternion.Normalize(rotation);
                var previous = frame > 0 ? rotations[joint][frame - 1] : Vector4.Zero;
                var value = new Vector4(rotation.X, rotation.Y, rotation.Z, rotation.W);
                if (Vector4.Dot(previous, value) < 0f)
                    value = -value; // Keep neighbouring keys on the same hemisphere so slerp takes the short way.
                rotations[joint][frame] = value;
                translations[joint][frame] = new Vector4(translation, 0f);
            }
        }

        var tracks = new AnimationTrack[count * 2];
        for (var joint = 0; joint < count; joint++)
        {
            tracks[joint * 2] = new AnimationTrack(joint, AnimationPath.Translation, AnimationInterpolation.Linear, times, translations[joint]);
            tracks[joint * 2 + 1] = new AnimationTrack(joint, AnimationPath.Rotation, AnimationInterpolation.Linear, times, rotations[joint]);
        }
        return new AnimationClip(clip.Name + "_Mirrored", count, tracks) { SkeletonLayout = skeleton.Layout };
    }

    /// <summary>The joint on the other side of the body with the same role, or <paramref name="joint"/> itself on the centre line.</summary>
    public static int Counterpart(Skeleton skeleton, int joint)
    {
        var name = skeleton.Names[joint];
        foreach (var (left, right) in SidePairs)
        {
            var other = Swap(name, left, right);
            if (other is not null && skeleton.IndexOf(other) is var index and >= 0)
                return index;
        }
        return joint;
    }

    private static readonly (string Left, string Right)[] SidePairs =
        [("Left", "Right"), (".L", ".R"), ("_L", "_R"), ("_l", "_r"), (".l", ".r")];

    private static string? Swap(string name, string left, string right)
    {
        if (name.Contains(left, StringComparison.Ordinal))
            return name.Replace(left, right, StringComparison.Ordinal);
        if (name.Contains(right, StringComparison.Ordinal))
            return name.Replace(right, left, StringComparison.Ordinal);
        return null;
    }

    private static readonly Matrix4x4 Reflection = Matrix4x4.CreateScale(-1f, 1f, 1f);

    private static Matrix4x4 Reflect(in Matrix4x4 transform) => Reflection * transform * Reflection;
}
