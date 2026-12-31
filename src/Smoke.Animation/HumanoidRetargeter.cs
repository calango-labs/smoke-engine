using static Smoke.Animation.HumanoidBone;
using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Animation;

/// <summary>
/// Retargets humanoid clips between skeletons with different bone names, bind poses and proportions. Rotations move
/// as world-space deltas from each bone's rest orientation, so rigs whose local bone axes differ still agree, and the
/// hips translation scales with the hips height. Rigs that face opposite ways are turned half a turn about Y first.
/// Resolves source and target landmarks independently through each skeleton’s humanoid profile.
/// </summary>
public static class HumanoidRetargeter
{
    /// <summary>The required trunk joints, retargeted by world-space rotation delta.</summary>
    private static readonly HumanoidBone[] CentralJoints = [Hips, Spine, Chest, Head];

    /// <summary>
    /// Limb segments, retargeted by rest-relative rotation with residual direction correction: joint, child joint that
    /// the segment points at, and the fallback target pair whose rest positions give the segment's rest direction when
    /// the target lacks a hand or foot joint.
    /// </summary>
    private static readonly (HumanoidBone Joint, HumanoidBone Child, HumanoidBone FallbackFrom, HumanoidBone FallbackTo)[] SideJoints =
    [
        (LeftUpperArm, LeftLowerArm, LeftUpperArm, LeftLowerArm),
        (RightUpperArm, RightLowerArm, RightUpperArm, RightLowerArm),
        (LeftLowerArm, LeftHand, LeftUpperArm, LeftLowerArm),
        (RightLowerArm, RightHand, RightUpperArm, RightLowerArm),
        (LeftUpperLeg, LeftLowerLeg, LeftUpperLeg, LeftLowerLeg),
        (RightUpperLeg, RightLowerLeg, RightUpperLeg, RightLowerLeg),
        (LeftLowerLeg, LeftFoot, LeftUpperLeg, LeftLowerLeg),
        (RightLowerLeg, RightFoot, RightUpperLeg, RightLowerLeg),
    ];

    /// <summary>
    /// Optional intermediate trunk and extremity joints that follow the source's world-space rotation delta when both
    /// rigs have them: without this a foot tilts with its shin and a hand with its forearm instead of staying level.
    /// </summary>
    private static readonly HumanoidBone[] ExtremityJoints =
    [
        Spine1, Neck,
        LeftShoulder, RightShoulder,
        LeftHand, RightHand,
        LeftFoot, RightFoot,
        LeftToe, RightToe,
        LeftIndex1, LeftIndex2, LeftIndex3,
        LeftMiddle1, LeftMiddle2, LeftMiddle3,
        LeftRing1, LeftRing2, LeftRing3,
        LeftPinky1, LeftPinky2, LeftPinky3,
        LeftThumb1, LeftThumb2, LeftThumb3,
        RightIndex1, RightIndex2, RightIndex3,
        RightMiddle1, RightMiddle2, RightMiddle3,
        RightRing1, RightRing2, RightRing3,
        RightPinky1, RightPinky2, RightPinky3,
        RightThumb1, RightThumb2, RightThumb3
    ];

    private static int RequireSource(Skeleton source, HumanoidBone bone)
    {
        var joint = source.Humanoid[bone];
        return joint >= 0 ? joint : throw new ArgumentException($"The source skeleton has no joint for '{bone}'.");
    }

    private static int RequireTarget(Skeleton target, HumanoidBone bone)
    {
        var joint = target.Humanoid[bone];
        return joint >= 0 ? joint : throw new ArgumentException($"The target skeleton has no joint for '{bone}'.");
    }

    /// <summary>Pairs each target joint with its source joint for the pack's bone names.</summary>
    public static (int Target, int Source)[] CreateJointMap(Skeleton source, Skeleton target) =>
        [.. CreateLimbMap(source, target).Select(joint => (joint.Target, joint.Source))];

    /// <summary>Pairs supported humanoid landmarks present on both rigs, including partial skeletons.</summary>
    public static (int Target, int Source)[] CreateBindJointMap(Skeleton source, Skeleton target)
    {
        var pairs = new List<(int Target, int Source)>();
        foreach (var name in HumanoidRig.Bones)
        {
            var from = source.Humanoid[name];
            var to = target.Humanoid[name];
            if (from >= 0 && to >= 0)
                pairs.Add((to, from));
        }
        return [.. pairs];
    }

    private readonly record struct MappedJoint(int Target, int Source, int SourceChild, Vector3 AimDirection);

    private static MappedJoint[] CreateLimbMap(Skeleton source, Skeleton target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        var map = new List<MappedJoint>();
        foreach (var name in CentralJoints)
            map.Add(new(RequireTarget(target, name), RequireSource(source, name), -1, Vector3.Zero));

        foreach (var name in ExtremityJoints)
        {
            var extremity = target.Humanoid[name];
            var origin = source.Humanoid[name];
            if (extremity >= 0 && origin >= 0)
                map.Add(new(extremity, origin, -1, Vector3.Zero));
        }

        var targetModel = RestModel(target);
        foreach (var (jointName, childName, fallbackFrom, fallbackTo) in SideJoints)
        {
            var targetJoint = RequireTarget(target, jointName);
            var targetChild = target.Humanoid[childName];
            int from, to;
            if (targetChild >= 0)
            {
                from = targetJoint;
                to = targetChild;
            }
            else
            {
                from = RequireTarget(target, fallbackFrom);
                to = RequireTarget(target, fallbackTo);
            }
            var direction = Vector3.Normalize(targetModel[to].Translation - targetModel[from].Translation);
            map.Add(new(targetJoint, RequireSource(source, jointName),
                RequireSource(source, childName), direction));
        }
        return [.. map];
    }

    private static readonly Quaternion HalfTurn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);

    /// <summary>
    /// True when the two rigs face opposite ways, judged by the sign of the left thigh's world X: a person's left side
    /// sits on the opposite X when they face the other way along Z, so the source must be turned half a turn about Y.
    /// </summary>
    public static bool FacesOpposite(Skeleton source, Skeleton target)
    {
        var sourceLeft = source.Humanoid[LeftUpperLeg];
        var targetLeft = target.Humanoid[LeftUpperLeg];
        if (sourceLeft < 0 || targetLeft < 0)
            return false;
        return MathF.Sign(RestModel(source)[sourceLeft].Translation.X) != MathF.Sign(RestModel(target)[targetLeft].Translation.X);
    }

    /// <summary>Ratio of the target's hips height to the source's, used to scale hips travel and stride.</summary>
    public static float HeightRatio(Skeleton source, Skeleton target)
    {
        var sourceHips = source.Humanoid[Hips];
        var targetHips = target.Humanoid[Hips];
        if (sourceHips < 0 || targetHips < 0)
            throw new ArgumentException("Both skeletons need a hips joint.");
        var sourceHeight = RestModel(source)[sourceHips].Translation.Y;
        var targetHeight = RestModel(target)[targetHips].Translation.Y;
        if (sourceHeight <= 1e-6f || targetHeight <= 1e-6f)
            throw new ArgumentException("Both rigs must stand with the hips above the origin.");
        return targetHeight / sourceHeight;
    }

    // Import only. Unanimated extras (including target-owned sockets) keep the destination rest pose.
    private static AnimationClip? TryMapTracks(Skeleton source, AnimationClip clip, Skeleton target)
    {
        if (ReferenceEquals(source, target))
            return clip;
        Span<int> map = stackalloc int[source.JointCount];
        map.Fill(-1);
        var direct = source.JointCount == target.JointCount;
        var count = 0;
        foreach (var track in clip.Tracks)
        {
            if (IsStaticSocket(source, track))
                continue;
            count++;
            for (var j = track.Joint; j >= 0 && map[j] < 0; j = source.Parents[j])
            {
                var index = target.IndexOf(source.Names[j]);
                if (index < 0 || source.Names.LastIndexOf(source.Names[j]) != source.Names.IndexOf(source.Names[j]) ||
                    target.Names.LastIndexOf(source.Names[j]) != index)
                    return null;
                var parent = source.Parents[j];
                var otherParent = target.Parents[index];
                if ((parent < 0) != (otherParent < 0) ||
                    (parent >= 0 && source.Names[parent] != target.Names[otherParent]) ||
                    (parent < 0 && source.GetRootParentTransform(j) != target.GetRootParentTransform(index)))
                    return null;
                var a = source.RestPose[j];
                var b = target.RestPose[index];
                var delta = Quaternion.Normalize(a.Rotation * Quaternion.Inverse(b.Rotation));
                if (Vector3.DistanceSquared(a.Translation, b.Translation) > 1e-10f ||
                    Vector3.DistanceSquared(a.Scale, b.Scale) > 1e-10f ||
                    new Vector3(delta.X, delta.Y, delta.Z).LengthSquared() > 7.6e-9f)
                    return null;
                map[j] = index;
                direct &= index == j;
            }
        }
        if (direct && count == clip.Tracks.Length)
            return clip.WithLayout(target.Layout);
        var tracks = new AnimationTrack[count];
        var i = 0;
        foreach (var track in clip.Tracks)
        {
            if (IsStaticSocket(source, track))
                continue;
            var joint = map[track.Joint];
            tracks[i++] = joint == track.Joint ? track :
                AnimationTrack.FromNormalizedKeys(joint, track.Path, track.Interpolation, track.Times, track.Values);
        }
        return new AnimationClip(clip.Name, target.JointCount, tracks) { SkeletonLayout = target.Layout };
    }

    private static bool IsStaticSocket(Skeleton source, AnimationTrack track)
    {
        if (!source.Names[track.Joint].StartsWith("Socket_", StringComparison.Ordinal))
            return false;
        var rest = source.RestPose[track.Joint];
        foreach (var value in track.Values)
        {
            var xyz = new Vector3(value.X, value.Y, value.Z);
            if (track.Path == AnimationPath.Rotation)
            {
                var delta = Quaternion.Normalize(new Quaternion(xyz, value.W) * Quaternion.Inverse(rest.Rotation));
                if (new Vector3(delta.X, delta.Y, delta.Z).LengthSquared() > 7.6e-9f)
                    return false;
            }
            else if (Vector3.DistanceSquared(xyz, track.Path == AnimationPath.Scale ? rest.Scale : rest.Translation) > 1e-10f)
                return false;
        }
        return true;
    }

    /// <summary>Preserves equivalent tracks, otherwise bakes onto the target at the requested sample rate.</summary>
    public static AnimationClip Retarget(Skeleton source, AnimationClip clip, Skeleton target, float sampleRate = 30f,
        ReadOnlySpan<string> directionOnlyJoints = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(target);
        if (clip.JointCount != source.JointCount)
            throw new ArgumentException("The clip does not belong to the source skeleton.", nameof(clip));
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(sampleRate);
        if (TryMapTracks(source, clip, target) is { } mappedClip)
            return mappedClip;
        var map = CreateLimbMap(source, target);
        foreach (var name in directionOnlyJoints)
        {
            var index = target.IndexOf(name);
            if (!Array.Exists(map, entry => entry.Target == index && entry.SourceChild >= 0))
                throw new InvalidDataException($"Unknown direction-only limb '{name}'.");
        }
        var hipsTarget = RequireTarget(target, Hips);
        var hipsSource = RequireSource(source, Hips);
        var ratio = HeightRatio(source, target);
        var flip = FacesOpposite(source, target);
        Vector3 Direction(Vector3 value) => flip ? Vector3.Transform(value, HalfTurn) : value;
        Quaternion Turn(Quaternion value) => flip ? HalfTurn * value * Quaternion.Conjugate(HalfTurn) : value;
        // A static pose has a single sample at zero. Duplicating it creates invalid key times.
        var frames = clip.Duration == 0f ? 0 : Math.Max(1, (int)MathF.Round(clip.Duration * sampleRate));
        var times = new float[frames + 1];
        for (var frame = 1; frame <= frames; frame++)
            times[frame] = clip.Duration * frame / frames;

        var sourceRest = RestModel(source);
        var sourceRestRotation = new Quaternion[source.JointCount];
        for (var joint = 0; joint < source.JointCount; joint++)
            sourceRestRotation[joint] = Turn(Rotation(sourceRest[joint]));
        var targetRest = RestModel(target);

        var rotations = new Vector4[map.Length][];
        for (var index = 0; index < map.Length; index++)
            rotations[index] = new Vector4[times.Length];
        var hipsTranslation = new Vector4[times.Length];

        var sourceLocal = new JointTransform[source.JointCount];
        var sourceModel = new Matrix4x4[source.JointCount];
        var targetLocal = new JointTransform[target.JointCount];
        var targetModel = new Matrix4x4[target.JointCount];
        var mapped = new int[target.JointCount];
        Array.Fill(mapped, -1);
        for (var index = 0; index < map.Length; index++)
            mapped[map[index].Target] = index;
        var restWorldHips = targetRest[hipsTarget].Translation;
        var sourceRestHips = sourceRest[hipsSource].Translation;

        for (var frame = 0; frame < times.Length; frame++)
        {
            SkeletonPose.CopyRestPose(source, sourceLocal);
            clip.Sample(times[frame], sourceLocal);
            SkeletonPose.ComputeModelTransforms(source, sourceLocal, sourceModel);
            target.RestPose.CopyTo(targetLocal);

            foreach (var joint in target.EvaluationOrder)
            {
                var parent = target.Parents[joint];
                var parentMatrix = parent < 0 ? target.GetRootParentTransform(joint) : targetModel[parent];
                var local = targetLocal[joint];
                var entry = mapped[joint] >= 0 ? map[mapped[joint]] : default;
                if (mapped[joint] >= 0)
                {
                    var sourceJoint = entry.Source;
                    var parentRotation = Rotation(parentMatrix);
                    Quaternion world;
                    if (entry.SourceChild < 0)
                    {
                        var delta = Turn(Rotation(sourceModel[sourceJoint])) * Quaternion.Inverse(sourceRestRotation[sourceJoint]);
                        world = delta * Rotation(targetRest[joint]);
                    }
                    else
                    {
                        // Preserve axial rotation. Only correct the remaining direction error between rest bases.
                        var restRotation = Rotation(targetRest[joint]);
                        var axis = Vector3.Transform(entry.AimDirection, Quaternion.Inverse(restRotation));
                        var delta = Turn(Rotation(sourceModel[sourceJoint])) * Quaternion.Inverse(sourceRestRotation[sourceJoint]);
                        // Explicit import constraints can reserve axial alignment for the live contact solve.
                        var current = directionOnlyJoints.Contains(target.Names[joint])
                            ? parentRotation * local.Rotation
                            : Quaternion.Normalize(delta * restRotation);
                        var wanted = Direction(sourceModel[entry.SourceChild].Translation - sourceModel[sourceJoint].Translation);
                        wanted = wanted.LengthSquared() < 1e-12f ? Vector3.Transform(axis, current) : Vector3.Normalize(wanted);
                        world = ShortestArc(Vector3.Transform(axis, current), wanted) * current;
                    }
                    local = local with { Rotation = Quaternion.Normalize(Quaternion.Inverse(parentRotation) * world) };
                    if (joint == hipsTarget)
                    {
                        var travel = Direction(sourceModel[sourceJoint].Translation - sourceRestHips) * ratio;
                        local = local with
                        {
                            Translation = Matrix4x4.Invert(parentMatrix, out var inverse)
                                ? Vector3.Transform(restWorldHips + travel, inverse)
                                : local.Translation
                        };
                    }
                    targetLocal[joint] = local;
                }
                targetModel[joint] = local.ToMatrix() * parentMatrix;
            }

            for (var index = 0; index < map.Length; index++)
            {
                var rotation = targetLocal[map[index].Target].Rotation;
                rotations[index][frame] = new Vector4(rotation.X, rotation.Y, rotation.Z, rotation.W);
            }
            var hips = targetLocal[hipsTarget].Translation;
            hipsTranslation[frame] = new Vector4(hips, 0f);
        }

        var tracks = new List<AnimationTrack>();
        for (var index = 0; index < map.Length; index++)
        {
            MakeContinuous(rotations[index]);
            tracks.Add(new AnimationTrack(map[index].Target, AnimationPath.Rotation, AnimationInterpolation.Linear, times, rotations[index]));
        }
        tracks.Add(new AnimationTrack(hipsTarget, AnimationPath.Translation, AnimationInterpolation.Linear, times, hipsTranslation));
        return new AnimationClip(clip.Name, target.JointCount, [.. tracks]) { SkeletonLayout = target.Layout };
    }

    /// <summary>
    /// Estimates the ground covered by one loop of an in-place locomotion clip, in the target's units, from the
    /// horizontal speed of whichever foot is planted (lower) between consecutive frames.
    /// </summary>
    public static float EstimateStrideLength(Skeleton source, AnimationClip clip, Skeleton target, float sampleRate = 30f)
    {
        var leftFoot = source.Humanoid[LeftFoot];
        var rightFoot = source.Humanoid[RightFoot];
        if (leftFoot < 0 || rightFoot < 0)
            throw new ArgumentException("The source needs both foot joints.");
        var frames = Math.Max(2, (int)MathF.Round(clip.Duration * sampleRate));
        var local = new JointTransform[source.JointCount];
        var model = new Matrix4x4[source.JointCount];
        var step = clip.Duration / frames;
        var previous = default((Vector3 Left, Vector3 Right));
        var travel = 0f;
        var samples = 0;
        for (var frame = 0; frame <= frames; frame++)
        {
            SkeletonPose.CopyRestPose(source, local);
            clip.Sample(clip.Duration * frame / frames, local);
            SkeletonPose.ComputeModelTransforms(source, local, model);
            var current = (Left: model[leftFoot].Translation, Right: model[rightFoot].Translation);
            if (frame > 0)
            {
                var leftPlanted = previous.Left.Y + current.Left.Y <= previous.Right.Y + current.Right.Y;
                var from = leftPlanted ? previous.Left : previous.Right;
                var to = leftPlanted ? current.Left : current.Right;
                travel += new Vector2(to.X - from.X, to.Z - from.Z).Length();
                samples++;
            }
            previous = current;
        }
        // Mean planted-foot speed times the loop duration is the distance one loop covers in the source's units.
        var sourceStride = samples == 0 || step <= 0f ? 0f : travel / (samples * step) * clip.Duration;
        return sourceStride * HeightRatio(source, target);
    }

    private static Matrix4x4[] RestModel(Skeleton skeleton)
    {
        var model = new Matrix4x4[skeleton.JointCount];
        SkeletonPose.ComputeModelTransforms(skeleton, skeleton.RestPose, model);
        return model;
    }

    private static Quaternion Rotation(Matrix4x4 model)
    {
        // Scale is uniform or axis-aligned in the rigs this targets, so normalizing the basis recovers the rotation.
        var x = Vector3.Normalize(new Vector3(model.M11, model.M12, model.M13));
        var y = Vector3.Normalize(new Vector3(model.M21, model.M22, model.M23));
        var z = Vector3.Normalize(new Vector3(model.M31, model.M32, model.M33));
        var basis = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(basis));
    }

    private static Quaternion ShortestArc(Vector3 from, Vector3 to)
    {
        var dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (dot > 0.999999f)
            return Quaternion.Identity;
        var axis = dot < -0.999999f ? Vector3.Cross(from, MathF.Abs(from.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY) : Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(Vector3.Normalize(axis) * MathF.Sqrt((1f - dot) / 2f), MathF.Sqrt((1f + dot) / 2f)));
    }

    /// <summary>Flips quaternion signs so consecutive keys take the short arc under linear interpolation.</summary>
    private static void MakeContinuous(Vector4[] keys)
    {
        for (var index = 1; index < keys.Length; index++)
            if (Vector4.Dot(keys[index - 1], keys[index]) < 0f)
                keys[index] = -keys[index];
    }
}
