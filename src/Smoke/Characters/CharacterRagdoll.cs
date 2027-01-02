using Smoke.Animation;
using Smoke.Assets;
using Smoke.Extensions;
using Smoke.Physics;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>
/// Hands the pose of an <see cref="AnimatedCharacter"/> to a <see cref="RagdollRig"/> and draws the simulated body. The size and mass of the body
/// come from the skeleton and the mesh. Create one per model while loading. Any number of characters and threads can share it.
/// </summary>
/// <remarks>A game with its own animation passes the joint matrices and the matrix of the character instead of an <see cref="AnimatedCharacter"/>.</remarks>
/// <example>
/// <code>
/// ragdoll.Activate(rig, character, velocity);
/// rig.BeginStumbleToDeath();
/// // In every later step, in place of character.Advance:
/// physics.Step(deltaTime);
/// rig.StepReflexes(deltaTime);
/// ragdoll.Apply(rig, character);
/// character.Commit();
/// </code>
/// </example>
public sealed class CharacterRagdoll
{
    private readonly RagdollPoseBinder _binder;
    private readonly Matrix4x4[] _bodyToJoint = new Matrix4x4[RagdollRig.BoneCount];
    private readonly Skeleton _skeleton;
    private readonly float _scale;
    private readonly float _hipHeight;

    /// <summary>Changes the measured body, in metres and in the order of <see cref="RagdollBone"/>, for example to ignore a wide skirt.</summary>
    public delegate void Adjustment(Span<RagdollSegment> segments);

    /// <param name="model">A humanoid that stands up and looks along +Z in its rest pose. Its rig profile names the joints.</param>
    /// <param name="scale">The <see cref="Smoke.Hosting.Entity.Scale"/> of the characters. A character of another size needs its own ragdoll.</param>
    /// <param name="mass">The total mass in kilograms. By default it follows from the volume of the body.</param>
    /// <param name="adjust">Changes the measured body.</param>
    /// <exception cref="ArgumentException">The skeleton lacks a joint of the trunk or limbs.</exception>
    public CharacterRagdoll(SkinnedModelAsset model, float scale = 1f, float? mass = null, Adjustment? adjust = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(scale);
        _skeleton = model.Skeleton;
        _scale = scale;
        var joints = FindJoints(model);
        _binder = new(_skeleton, joints);

        var rest = new Matrix4x4[_skeleton.JointCount];
        SkeletonPose.ComputeModelTransforms(_skeleton, _skeleton.RestPose, rest);
        var segments = Measure(model, joints, rest);
        foreach (ref var segment in segments.AsSpan())
            segment = new(segment.Joint * scale, segment.End * scale, segment.HalfWidth * scale, segment.HalfDepth * scale) { FootLength = segment.FootLength * scale };
        adjust?.Invoke(segments);
        Shape = new(segments, mass);
        _hipHeight = rest[joints[0]].Translation.Y * scale;

        Span<Matrix4x4> frames = stackalloc Matrix4x4[RagdollRig.BoneCount];
        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = Shape.GetBoneFrame((RagdollBone)i);
            frames[i].Translation /= scale;
        }
        _binder.CalibrateBodyFrames(_skeleton, frames, rest, _bodyToJoint);
    }

    /// <summary>The measured body.</summary>
    public RagdollShape Shape { get; }

    /// <summary>Starts to simulate the character from the pose it shows, without a jump. Its joints keep that pose until the rig gets another target.</summary>
    /// <param name="rig">A rig of the same physics world as the ground.</param>
    /// <param name="character">A character that shows the model of this ragdoll.</param>
    /// <param name="velocity">The velocity of the whole body in metres per second.</param>
    public void Activate(RagdollRig rig, AnimatedCharacter character, Vector3 velocity)
    {
        ArgumentNullException.ThrowIfNull(character);
        Activate(rig, character.ModelTransforms, character.World, velocity);
    }

    /// <summary>Starts to simulate a character that is not an <see cref="AnimatedCharacter"/>.</summary>
    /// <param name="rig">A rig of the same physics world as the ground.</param>
    /// <param name="modelTransforms">The model-space matrix of each joint, as <see cref="SkeletonPose.ComputeModelTransforms"/> writes them.</param>
    /// <param name="world">The matrix that draws the character, with the scale given to the constructor.</param>
    /// <param name="velocity">The velocity of the whole body in metres per second.</param>
    public void Activate(RagdollRig rig, ReadOnlySpan<Matrix4x4> modelTransforms, in Matrix4x4 world, Vector3 velocity)
    {
        ArgumentNullException.ThrowIfNull(rig);
        Span<RagdollBonePose> pose = stackalloc RagdollBonePose[RagdollRig.BoneCount];
        ReadPose(modelTransforms, world, velocity, pose);
        rig.Activate(world.Translation, Quaternion.Identity, pose, shape: Shape);
    }

    /// <summary>Reads the pose that the character shows, for <see cref="RagdollReactionPool.TriggerHitReaction"/>. Pass it <see cref="Shape"/> too.</summary>
    public void ReadPose(AnimatedCharacter character, Vector3 velocity, Span<RagdollBonePose> destination)
    {
        ArgumentNullException.ThrowIfNull(character);
        ReadPose(character.ModelTransforms, character.World, velocity, destination);
    }

    /// <summary>Reads the pose of a character that is not an <see cref="AnimatedCharacter"/>. The parameters are those of <see cref="Activate(RagdollRig, ReadOnlySpan{Matrix4x4}, in Matrix4x4, Vector3)"/>.</summary>
    public void ReadPose(ReadOnlySpan<Matrix4x4> modelTransforms, in Matrix4x4 world, Vector3 velocity, Span<RagdollBonePose> destination)
    {
        RequirePose(modelTransforms.Length, world);
        ArgumentOutOfRangeException.ThrowIfNotFinite(velocity);
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Length, RagdollRig.BoneCount, nameof(destination));
        Span<RagdollWorldPose> bodies = stackalloc RagdollWorldPose[RagdollRig.BoneCount];
        _binder.ReadWorldBodyPoses(modelTransforms, world, _bodyToJoint, bodies);
        for (var i = 0; i < bodies.Length; i++)
        {
            var joint = Vector3.Transform(modelTransforms[_binder.GetJointForBodySlot(i)].Translation, world);
            destination[i] = new(new(bodies[i].Position, bodies[i].Orientation, velocity, Vector3.Zero), joint);
        }
    }

    /// <summary>
    /// Puts the simulated body in <see cref="AnimatedCharacter.LocalPose"/> and moves the character along with its hips.
    /// <see cref="AnimatedCharacter.Commit"/> draws it. Does not allocate.
    /// </summary>
    /// <param name="rig">An active rig.</param>
    /// <param name="character">The character given to <see cref="Activate"/>.</param>
    /// <param name="weight">Zero keeps the animated pose and one shows the simulated one. Lower it over time to stand up again.</param>
    public void Apply(RagdollRig rig, AnimatedCharacter character, float weight = 1f)
    {
        ArgumentNullException.ThrowIfNull(character);
        var model = character.ModelTransforms;
        if (!Blend(rig, character.LocalPose, model, character.World, weight))
            return;
        // The culling box stays around a body that falls or flies away.
        if (weight == 1f)
            character.MoveUnderPose(Vector3.Transform(model[_binder.GetJointForBodySlot(0)].Translation, character.World) - new Vector3(0f, _hipHeight, 0f));
        RagdollPoseBinder.ExtractLocalPoseFromModelTransforms(_skeleton, model, character.LocalPose);
    }

    /// <summary>
    /// Puts the simulated body in the pose of a character that is not an <see cref="AnimatedCharacter"/>. The character stays where it is, so its culling
    /// box must cover a body that falls or flies away. Does not allocate.
    /// </summary>
    /// <param name="rig">An active rig.</param>
    /// <param name="localPose">The animated pose, which receives the result.</param>
    /// <param name="modelTransforms">The model-space matrices of that pose, which receive the result too.</param>
    /// <param name="world">The matrix that draws the character, with the scale given to the constructor.</param>
    /// <param name="weight">Zero keeps the animated pose and one shows the simulated one.</param>
    public void Apply(RagdollRig rig, Span<JointTransform> localPose, Span<Matrix4x4> modelTransforms, in Matrix4x4 world, float weight = 1f)
    {
        if (Blend(rig, localPose, modelTransforms, world, weight))
            RagdollPoseBinder.ExtractLocalPoseFromModelTransforms(_skeleton, modelTransforms, localPose);
    }

    private bool Blend(RagdollRig rig, ReadOnlySpan<JointTransform> localPose, Span<Matrix4x4> modelTransforms, in Matrix4x4 world, float weight)
    {
        ArgumentNullException.ThrowIfNull(rig);
        RequirePose(modelTransforms.Length, world);
        ArgumentOutOfRangeException.ThrowIfNotEqual(localPose.Length, _skeleton.JointCount);
        ArgumentOutOfRangeException.ThrowIfNotNormalized(weight);
        if (weight == 0f || rig.GetBoneBodyId(RagdollBone.Pelvis) == default)
            return false;
        Span<RagdollWorldPose> bodies = stackalloc RagdollWorldPose[RagdollRig.BoneCount];
        for (var i = 0; i < bodies.Length; i++)
        {
            var state = rig.GetBoneState((RagdollBone)i);
            bodies[i] = new(state.Position, state.Orientation);
        }
        _binder.BlendWorldBodyPoses(_skeleton, localPose, modelTransforms, world, _bodyToJoint, bodies, weight);
        return true;
    }

    private void RequirePose(int jointCount, in Matrix4x4 world)
    {
        if (jointCount != _skeleton.JointCount)
            throw new ArgumentException($"The character has another skeleton than the ragdoll: {jointCount} joints instead of {_skeleton.JointCount}.");
        var scale = new Vector3(new Vector3(world.M11, world.M12, world.M13).Length(), new Vector3(world.M21, world.M22, world.M23).Length(),
            new Vector3(world.M31, world.M32, world.M33).Length());
        if (Vector3.Distance(scale, new(_scale)) > 1e-3f * _scale)
            throw new ArgumentException($"The character has a scale of {scale}, but its ragdoll was made for {_scale}.");
    }

    /// <summary>The skeleton joint that moves with each part.</summary>
    private static int[] FindJoints(SkinnedModelAsset model)
    {
        return
        [
            Find(model, HumanoidBone.Hips), Find(model, HumanoidBone.Spine1, HumanoidBone.Chest, HumanoidBone.Spine), Find(model, HumanoidBone.Neck, HumanoidBone.Head),
            Find(model, HumanoidBone.LeftUpperArm), Find(model, HumanoidBone.LeftLowerArm), Find(model, HumanoidBone.RightUpperArm), Find(model, HumanoidBone.RightLowerArm),
            Find(model, HumanoidBone.LeftUpperLeg), Find(model, HumanoidBone.LeftLowerLeg), Find(model, HumanoidBone.RightUpperLeg), Find(model, HumanoidBone.RightLowerLeg)
        ];
    }

    private static int Find(SkinnedModelAsset model, params ReadOnlySpan<HumanoidBone> candidates)
    {
        foreach (var bone in candidates)
            if (model.Skeleton.Humanoid[bone] is >= 0 and var joint)
                return joint;
        throw new ArgumentException($"Model '{model.Mesh.Mesh.Name}' has no {candidates[0]} joint. Load it with a HumanoidRigProfile that names it.", nameof(model));
    }

    /// <summary>Takes the lengths from the joints and the thickness from the vertices that each part moves, in model units.</summary>
    private RagdollSegment[] Measure(SkinnedModelAsset model, int[] joints, Matrix4x4[] rest)
    {
        if (rest[joints[(int)RagdollBone.LeftUpperArm]].Translation.X <= rest[joints[(int)RagdollBone.RightUpperArm]].Translation.X)
            throw new ArgumentException($"The left arm of model '{model.Mesh.Mesh.Name}' must be on the +X side, so that it looks along +Z.", nameof(model));
        var vertices = CollectVertices(model, rest);
        Vector3 At(RagdollBone bone) => rest[joints[(int)bone]].Translation;
        var (hips, chest, neck) = (At(RagdollBone.Pelvis), At(RagdollBone.Chest), At(RagdollBone.Head));
        var segments = new RagdollSegment[RagdollRig.BoneCount];

        // The pelvis reaches from the hip joints to the lower spine.
        var bottom = MathF.Min(hips.Y, (At(RagdollBone.LeftThigh).Y + At(RagdollBone.RightThigh).Y) * 0.5f);
        segments[0] = Trunk(RagdollBone.Pelvis, hips with { Y = bottom }, chest.Y);
        segments[1] = Trunk(RagdollBone.Chest, chest, neck.Y);
        var top = Reach(vertices[(int)RagdollBone.Head], neck, Vector3.UnitY, (neck.Y - hips.Y) * 0.6f);
        segments[2] = Limb(RagdollBone.Head, neck, neck + Vector3.UnitY * top);
        for (var side = 0; side < 2; side++)
        {
            var upperArm = side == 0 ? RagdollBone.LeftUpperArm : RagdollBone.RightUpperArm;
            var thigh = side == 0 ? RagdollBone.LeftThigh : RagdollBone.RightThigh;
            var hand = rest[Find(model, side == 0 ? HumanoidBone.LeftHand : HumanoidBone.RightHand)].Translation;
            var foot = rest[Find(model, side == 0 ? HumanoidBone.LeftFoot : HumanoidBone.RightFoot)].Translation;
            segments[(int)upperArm] = Limb(upperArm, At(upperArm), At(upperArm + 1));
            // The fingertips are soft.
            segments[(int)upperArm + 1] = Limb(upperArm + 1, At(upperArm + 1), Extend(upperArm + 1, At(upperArm + 1), hand, 0.8f));
            segments[(int)thigh] = Limb(thigh, At(thigh), At(thigh + 1));
            var toes = vertices[(int)thigh + 1].FindAll(point => point.Y < foot.Y);
            segments[(int)thigh + 1] = Limb(thigh + 1, At(thigh + 1), Extend(thigh + 1, At(thigh + 1), foot, 1f)) with
            {
                FootLength = MathF.Max(0f, Reach(toes, foot, Vector3.UnitZ, 0.4f * Vector3.Distance(At(thigh + 1), foot)))
            };
        }
        return segments;

        // Moves the wrist or ankle toward the end of the hand or foot.
        Vector3 Extend(RagdollBone bone, Vector3 joint, Vector3 end, float share)
        {
            var length = Vector3.Distance(joint, end);
            var axis = (end - joint) / length;
            var reach = Reach(vertices[(int)bone], joint, axis, length * 1.1f);
            return joint + axis * (length + MathF.Max(0f, reach - length) * share);
        }

        RagdollSegment Trunk(RagdollBone bone, Vector3 from, float end)
        {
            var average = RagdollShape.Average.Segments[(int)bone];
            var proportion = (end - from.Y) / (average.End.Y - average.Joint.Y);
            // The ends are narrower or belong to the neighbours.
            var points = vertices[(int)bone].FindAll(point => (point.Y - from.Y) / (end - from.Y) is > 0.15f and < 0.85f);
            if (points.Count < MinimumVertices)
                return new(from, new(from.X, end, from.Z), average.HalfWidth * proportion, average.HalfDepth * proportion);
            // The spine runs along the back, so the middle of the body lies in front of it.
            var middle = new Vector3(from.X, from.Y, (Percentile(points, static (p, _, _) => p.Z, 0.05f) + Percentile(points, static (p, _, _) => p.Z, 0.95f)) * 0.5f);
            return new(middle, new(middle.X, end, middle.Z), TrunkFill * Percentile(points, static (p, c, _) => MathF.Abs(p.X - c.X), 0.95f, middle),
                TrunkFill * Percentile(points, static (p, c, _) => MathF.Abs(p.Z - c.Z), 0.95f, middle));
        }

        RagdollSegment Limb(RagdollBone bone, Vector3 from, Vector3 to)
        {
            var length = Vector3.Distance(from, to);
            var axis = (to - from) / length;
            // The ends belong to the joints, hands and feet.
            var points = vertices[(int)bone].FindAll(point => Vector3.Dot(point - from, axis) / length is > 0.15f and < 0.85f);
            var average = RagdollShape.Average.Segments[(int)bone];
            var radius = points.Count < MinimumVertices ? average.HalfWidth * length / Vector3.Distance(average.Joint, average.End)
                : Percentile(points, static (p, origin, axis) => Vector3.Cross(p - origin, axis).Length(), 0.5f, from, axis);
            return new(from, to, radius);
        }
    }

    private const int MinimumVertices = 8;
    // A box as wide as a round trunk would stick out at its corners.
    private const float TrunkFill = 0.9f;

    /// <summary>The vertices of the rest pose, grouped by the part that moves most of each one.</summary>
    private List<Vector3>[] CollectVertices(SkinnedModelAsset model, Matrix4x4[] rest)
    {
        var palette = new Matrix4x4[rest.Length];
        SkeletonPose.ComputeJointPalette(_skeleton, rest, palette);
        var slots = new int[rest.Length];
        for (var joint = 0; joint < slots.Length; joint++)
            slots[joint] = _binder.TryResolveNearestBodySlot(_skeleton, joint, out var slot, out _) ? slot : -1;
        var result = new List<Vector3>[RagdollRig.BoneCount];
        for (var i = 0; i < result.Length; i++)
            result[i] = [];

        var vertices = model.Mesh.Mesh.Vertices.Span;
        var weights = model.Mesh.Weights.Span;
        Span<float> shares = stackalloc float[RagdollRig.BoneCount];
        for (var i = 0; i < vertices.Length; i++)
        {
            var bind = new Vector3(vertices[i].X, vertices[i].Y, vertices[i].Z);
            ref readonly var influence = ref weights[i];
            var position = Vector3.Zero;
            shares.Clear();
            foreach (var (joint, weight) in (ReadOnlySpan<(ushort, float)>)[(influence.Joint0, influence.Weight0), (influence.Joint1, influence.Weight1),
                (influence.Joint2, influence.Weight2), (influence.Joint3, influence.Weight3)])
            {
                position += Vector3.Transform(bind, palette[joint]) * weight;
                if (slots[joint] >= 0)
                    shares[slots[joint]] += weight;
            }
            for (var slot = 0; slot < shares.Length; slot++)
                if (shares[slot] > 0.5f)
                    result[slot].Add(position);
        }
        return result;
    }

    /// <summary>How far the vertices reach from a joint.</summary>
    private static float Reach(List<Vector3> points, Vector3 joint, Vector3 axis, float fallback) =>
        points.Count < MinimumVertices ? fallback : Percentile(points, static (p, origin, axis) => Vector3.Dot(p - origin, axis), 0.98f, joint, axis);

    private static float Percentile(List<Vector3> points, Func<Vector3, Vector3, Vector3, float> measure, float share, Vector3 origin = default, Vector3 axis = default)
    {
        var values = points.ConvertAll(point => measure(point, origin, axis));
        values.Sort();
        return values[(int)((values.Count - 1) * share)];
    }
}
