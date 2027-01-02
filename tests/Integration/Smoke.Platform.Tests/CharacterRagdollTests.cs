using Smoke.Animation;
using Smoke.Assets;
using Smoke.Characters;
using Smoke.Graphics.Abstractions;
using Smoke.Hosting;
using Smoke.Physics;
using Smoke.Platform.Tests.VisualTesting;
using System.Numerics;
using Xunit;
using static Smoke.Platform.Tests.VisualTesting.HumanoidFixture;

namespace Smoke.Platform.Tests;

public sealed class CharacterRagdollTests
{
    private const float Step = 1f / 60f;

    /// <summary>Short, tall, thin and wide bodies, and the combinations that are hardest to simulate.</summary>
    public static TheoryData<float, float> Bodies => new()
    {
        { 1.78f, 1f }, { 1.1f, 1f }, { 2.3f, 1f }, { 1.78f, 0.55f }, { 1.78f, 1.7f }, { 1.1f, 1.7f }, { 2.3f, 0.55f }
    };

    internal static (AnimatedCharacter Character, CharacterRagdoll Ragdoll) Create(GameScene scene, float height, float girth, Vector3 position = default)
    {
        (string, Quaternion[])[] arms = [("UpperArm.L", [Turn(0f, 0f, -70f)]), ("UpperArm.R", [Turn(0f, 0f, 70f)]), ("LowerArm.L", [Turn(0f, -35f)]), ("LowerArm.R", [Turn(0f, 35f)])];
        var model = new HumanoidFixture(height, girth).CreateModel(Clip("Idle", 1f, arms),
            Clip("Walk", 1f, [.. arms, ("UpperLeg.L", [Turn(-28f), Turn(25f), Turn(-28f)]), ("LowerLeg.L", [Turn(5f), Turn(20f), Turn(5f)]),
                ("UpperLeg.R", [Turn(25f), Turn(-28f), Turn(25f)]), ("LowerLeg.R", [Turn(20f), Turn(5f), Turn(20f)])]));
        var set = new CharacterAnimationSet(model, new LocomotionBlend(model.Skeleton, [new(model.GetClip("Idle"), 0f), new(model.GetClip("Walk"), 1.3f)], 1.5f, 0f));
        return (new(scene, set, position), new(model));
    }

    private static float LowestVertex(AnimatedCharacter character, SkinnedModelAsset model)
    {
        var mesh = model.Mesh;
        var skeleton = model.Skeleton;
        var palette = new Matrix4x4[skeleton.JointCount];
        SkeletonPose.ComputeJointPalette(skeleton, character.ModelTransforms, palette);
        var world = character.World;
        return Enumerable.Range(0, mesh.Mesh.Vertices.Length).Select(i =>
        {
            var v = mesh.Mesh.Vertices.Span[i];
            var joint = mesh.Weights.Span[i].Joint0;
            return Vector3.Transform(new(v.X, v.Y, v.Z), palette[joint] * world).Y;
        }).Min();
    }

    private static Vector3[] Joints(AnimatedCharacter character)
    {
        var world = character.World;
        return [.. character.ModelTransforms.ToArray().Select(joint => Vector3.Transform(joint.Translation, world))];
    }

    private static PhysicsWorld CreateWorld()
    {
        var world = new PhysicsWorld(new Vector3(0f, -9.81f, 0f));
        world.AddStaticBox(new(40f, 1f, 40f), new(0f, -0.5f, 0f));
        return world;
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void TheBodyIsMeasuredFromTheSkeletonAndMesh(float height, float girth)
    {
        var (_, ragdoll) = Create(new GameScene(), height, girth);
        var shape = ragdoll.Shape;
        Assert.InRange(shape.Height, height * 0.96f, height * 1.01f);
        var thigh = shape.Segments[(int)RagdollBone.LeftThigh];
        Assert.Equal(0.225f * height, Vector3.Distance(thigh.Joint, thigh.End), 1e-3f);
        Assert.Equal(0.11f * height, shape.Segments[(int)RagdollBone.LeftShin].FootLength, 0.012f * height);
        Assert.InRange(thigh.HalfWidth, 0.9f * 0.046f * height * girth, 1.01f * 0.046f * height * girth);
        var chest = shape.Segments[(int)RagdollBone.Chest];
        Assert.InRange(chest.HalfWidth, 0.85f * 0.1f * height * girth, 1.01f * 0.1f * height * girth);
        Assert.InRange(chest.HalfDepth, 0.85f * 0.062f * height * girth, 1.01f * 0.062f * height * girth);
        // Volume grows with the height and about the square of the girth.
        var average = Create(new GameScene(), 1.78f, 1f).Ragdoll.Shape;
        Assert.InRange(average.Mass, 60f, 95f);
        Assert.InRange(shape.Mass / average.Mass, 0.8f * MathF.Pow(height / 1.78f, 3f) * girth * girth, 1.25f * MathF.Pow(height / 1.78f, 3f) * girth * girth);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void AnyBodyFallsFromItsAnimationAndComesToRestOnTheFloor(float height, float girth)
    {
        using var world = CreateWorld();
        var (character, ragdoll) = Create(new GameScene(), height, girth);
        var model = new HumanoidFixture(height, girth).CreateModel();
        using var rig = new RagdollRig(world, 1);
        foreach (var (push, facing) in (ReadOnlySpan<(Vector3, Vector3)>)[(new(0f, 0f, -1f), Vector3.UnitZ), (new(0f, 0f, 1f), Vector3.UnitX), (new(1f, 0f, 0f), Vector3.UnitZ)])
        {
            var velocity = Vector3.Transform(new(0f, 0f, 1.3f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(facing.X, facing.Z)));
            character.Restart(default, facing);
            for (var i = 0; i < 20; i++)
                character.Advance(Step, new(velocity * (i * Step), velocity, true, Vector3.UnitY), facing);
            character.Commit();

            // Nothing moves when physics takes over, and the first step moves no joint farther than the body travels.
            var before = Joints(character);
            ragdoll.Activate(rig, character, velocity);
            ragdoll.Apply(rig, character);
            character.Commit();
            AssertClose(before, Joints(character), 1e-3f);
            rig.BeginStumbleToDeath(0.4f);
            rig.ApplyHitImpulse(RagdollBone.Chest, push * (ragdoll.Shape.Mass * 1.2f), rig.GetBoneState(RagdollBone.Chest).Position);
            var previous = Joints(character);

            for (var step = 0; step < 360; step++)
            {
                world.Step(Step);
                rig.StepReflexes(Step);
                ragdoll.Apply(rig, character);
                character.Commit();
                var joints = Joints(character);
                // About 10 m/s. A solver that explodes passes this at once.
                AssertClose(previous, joints, step == 0 ? 0.08f : 0.17f, $"step {step}");
                previous = joints;
                AssertIntact(rig, ragdoll.Shape, $"{height} m, girth {girth}, push {push}, step {step}");
            }
            Assert.True(rig.IsSettled, $"{height} m, girth {girth}, push {push}: still moving");
            for (var step = 0; step < 300 && rig.IsAwake; step++)
            {
                world.Step(Step);
                rig.StepReflexes(Step);
            }
            Assert.False(rig.IsAwake, "A body at rest must sleep.");
            Assert.True(rig.CenterOfMass.Y < 0.3f * height, $"The body did not fall. Its center is at {rig.CenterOfMass.Y} m.");
            AssertIntact(rig, ragdoll.Shape, $"{height} m, girth {girth}, push {push}, at rest", 0.005f);
            // The mesh may sink a little where it is not as round as the body: the nose, the fingertips and the heels.
            Assert.True(LowestVertex(character, model) > -0.05f * height, $"The mesh is {-LowestVertex(character, model)} m under the floor. {height} m, girth {girth}, push {push}");
            // The culling box follows the body.
            Assert.True(Vector3.Distance(character.Entity.Position + new Vector3(0f, 0.53f * height, 0f), rig.GetBoneState(RagdollBone.Pelvis).Position) < 0.1f * height);
        }
    }

    [Fact]
    public void ACharacterWithItsOwnAnimationFallsLikeAnAnimatedOne()
    {
        var joints = new List<Vector3[]>();
        foreach (var own in (ReadOnlySpan<bool>)[false, true])
        {
            using var physics = CreateWorld();
            using var rig = new RagdollRig(physics, 1);
            var (character, ragdoll) = Create(new GameScene(), 1.78f, 1f, new(2f, 0f, 1f));
            var world = character.World;
            var local = character.LocalPose.ToArray();
            var model = character.ModelTransforms.ToArray();
            if (own)
                ragdoll.Activate(rig, model, world, Vector3.UnitZ);
            else
                ragdoll.Activate(rig, character, Vector3.UnitZ);
            rig.BeginStumbleToDeath();
            var before = 0L;
            for (var step = 0; step < 90; step++)
            {
                physics.Step(Step);
                rig.StepReflexes(Step);
                before = GC.GetAllocatedBytesForCurrentThread();
                if (own)
                    ragdoll.Apply(rig, local, model, world);
                else
                    ragdoll.Apply(rig, character);
                Assert.True(step == 0 || GC.GetAllocatedBytesForCurrentThread() == before);
                if (!own)
                    character.Commit();
            }
            joints.Add(own ? [.. model.Select(joint => Vector3.Transform(joint.Translation, world))] : Joints(character));
            if (own)
            {
                // The local pose describes the same body.
                var again = new Matrix4x4[model.Length];
                SkeletonPose.ComputeModelTransforms(new HumanoidFixture(1.78f, 1f).CreateModel().Skeleton, local, again);
                AssertClose([.. model.Select(static joint => joint.Translation)], [.. again.Select(static joint => joint.Translation)], 2e-3f);
                Assert.Throws<ArgumentException>(() => ragdoll.Apply(rig, local, model, Matrix4x4.CreateScale(2f)));
                Assert.Throws<ArgumentException>(() => ragdoll.Apply(rig, local, new Matrix4x4[2], world));
            }
        }
        AssertClose(joints[0], joints[1], 0.02f);
    }

    private static void AssertClose(Vector3[] expected, Vector3[] actual, float tolerance, string? message = null)
    {
        for (var i = 0; i < expected.Length; i++)
            Assert.True(Vector3.Distance(expected[i], actual[i]) <= tolerance, $"{JointNames[i]} moved {Vector3.Distance(expected[i], actual[i])} m. {message}");
    }

    /// <summary>No part is under the floor, and no joint came apart.</summary>
    private static void AssertIntact(RagdollRig rig, RagdollShape shape, string message, float depth = 0.025f)
    {
        ReadOnlySpan<int> parents = [-1, 0, 1, 1, 3, 1, 5, 0, 7, 0, 9];
        for (var i = 0; i < parents.Length; i++)
        {
            var bone = (RagdollBone)i;
            var state = rig.GetBoneState(bone);
            var segment = shape.Segments[i];
            var half = Vector3.Distance(segment.Joint, segment.End) * 0.5f;
            var up = MathF.Abs(Vector3.Transform(Vector3.UnitY, state.Orientation).Y);
            var low = i <= 1
                ? up * half + MathF.Abs(Vector3.Transform(Vector3.UnitX, state.Orientation).Y) * segment.HalfWidth + MathF.Abs(Vector3.Transform(Vector3.UnitZ, state.Orientation).Y) * segment.HalfDepth
                : up * (half - segment.HalfWidth) + segment.HalfWidth;
            Assert.True(state.Position.Y - low > -depth * shape.Height, $"{bone} is {low - state.Position.Y} m under the floor. {message}");
            if (parents[i] < 0)
                continue;
            var parent = rig.GetBoneState((RagdollBone)parents[i]);
            var gap = Vector3.Distance(Place(segment.Joint, shape, i, state), Place(segment.Joint, shape, parents[i], parent));
            // Joints give way for a few steps when a limb is caught between the body and the floor.
            Assert.True(gap < 0.04f * shape.Height, $"{bone} is {gap} m from its joint. {message}");
        }

        static Vector3 Place(Vector3 point, RagdollShape shape, int bone, in PhysicsBodyState state)
        {
            Matrix4x4.Invert(shape.GetBoneFrame((RagdollBone)bone), out var toBone);
            return state.Position + Vector3.Transform(Vector3.Transform(point, toBone), state.Orientation);
        }
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void TheFloorDoesNotThrowTheBodyUp(float height, float girth)
    {
        foreach (var phase in (ReadOnlySpan<int>)[1, 10, 20, 30, 40, 50])
        {
            using var world = CreateWorld();
            using var rig = new RagdollRig(world, 1);
            var (character, ragdoll) = Create(new GameScene(), height, girth);
            for (var i = 0; i < phase; i++)
                character.Advance(Step, new(default, new(0f, 0f, 1.3f), true, Vector3.UnitY), Vector3.UnitZ);
            ragdoll.Activate(rig, character, default);
            rig.BeginStumbleToDeath();
            var start = rig.CenterOfMass.Y;
            var highest = start;
            for (var step = 0; step < 60; step++)
            {
                world.Step(Step);
                rig.StepReflexes(Step);
                highest = MathF.Max(highest, rig.CenterOfMass.Y);
            }
            Assert.True(highest - start < 0.01f * height, $"The body rises {highest - start} m from phase {phase}.");
        }
    }

    [Fact]
    public void TheCallerCanAdjustTheBody()
    {
        var model = new HumanoidFixture().CreateModel();
        var measured = new CharacterRagdoll(model).Shape;
        var heavy = new CharacterRagdoll(model, mass: 130f, adjust: static segments => segments[(int)RagdollBone.Chest] = segments[(int)RagdollBone.Chest] with { HalfDepth = 0.25f }).Shape;
        Assert.Equal(130f, heavy.Mass, 1e-3f);
        Assert.Equal(0.25f, heavy.Segments[(int)RagdollBone.Chest].HalfDepth);
        Assert.Equal(measured.Segments[(int)RagdollBone.Head], heavy.Segments[(int)RagdollBone.Head]);

        var doubled = new CharacterRagdoll(model, scale: 2f).Shape;
        Assert.Equal(2f * measured.Height, doubled.Height, 1e-3f);
        Assert.Equal(8f * measured.Mass, doubled.Mass, 0.1f);
    }

    [Fact]
    public void AScaledCharacterNeedsARagdollOfItsScale()
    {
        using var world = CreateWorld();
        using var rig = new RagdollRig(world, 1);
        var (character, ragdoll) = Create(new GameScene(), 1.78f, 1f);
        var entity = character.Entity;
        entity.Scale = new(0.5f);
        Assert.Throws<ArgumentException>(() => ragdoll.Activate(rig, character, default));
        character.Restart(new(1f, 0f, 2f), Vector3.UnitX);
        var before = Joints(character);
        var model = new HumanoidFixture().CreateModel();
        var small = new CharacterRagdoll(model, scale: 0.5f);
        small.Activate(rig, character, default);
        small.Apply(rig, character);
        AssertClose(before, Joints(character), 1e-3f);
    }

    [Fact]
    public void APoseBeyondTheLimitsOfTheJointsDoesNotSnap()
    {
        using var world = CreateWorld();
        using var rig = new RagdollRig(world, 1);
        var (_, ragdoll) = Create(new GameScene(), 1.78f, 1f);
        // Arms up, a leg to the side, the head turned far and a knee that bends forward.
        var pose = new HumanoidFixture().CreateModel(Clip("Pose", 1f, ("UpperArm.L", [Turn(0f, 0f, 80f)]), ("UpperArm.R", [Turn(0f, 30f, -80f)]), ("LowerArm.L", [Turn(0f, 60f)]),
            ("UpperLeg.L", [Turn(0f, 0f, 75f)]), ("LowerLeg.R", [Turn(-50f)]), ("Neck", [Turn(0f, 88f)])));
        var character = new AnimatedCharacter(new GameScene(), new CharacterAnimationSet(pose, new LocomotionBlend(pose.Skeleton, [new(pose.GetClip("Pose"), 0f)], 1f, 0f)), new(0f, 0.5f, 0f));
        character.Commit();
        ragdoll.Activate(rig, character, default);
        var previous = Joints(character);
        for (var step = 0; step < 300; step++)
        {
            world.Step(Step);
            rig.StepReflexes(Step);
            ragdoll.Apply(rig, character);
            if (step == 30)
                rig.BeginStumbleToDeath();
            var joints = Joints(character);
            AssertClose(previous, joints, step == 0 ? 0.01f : 0.17f, $"step {step}");
            previous = joints;
        }
        AssertIntact(rig, ragdoll.Shape, "at rest", 0.005f);
        // The joints are back inside their limits.
        var neck = Quaternion.Conjugate(rig.GetBoneState(RagdollBone.Chest).Orientation) * rig.GetBoneState(RagdollBone.Head).Orientation;
        Assert.True(2f * MathF.Atan2(MathF.Abs(neck.Y), MathF.Abs(neck.W)) < 1.15f, $"The neck is still twisted: {neck}");
    }

    [Fact]
    public void AModelThatLooksBackwardIsRefused()
    {
        string[] names = [.. JointNames.Select(static name => name.EndsWith(".L") ? name[..^1] + "R" : name.EndsWith(".R") ? name[..^1] + "L" : name)];
        var source = new HumanoidFixture().CreateModel();
        var model = new SkinnedModelAsset(source.Mesh, new HumanoidFixture().CreateSkeleton(names: names), [], [], [], []);
        Assert.Contains("looks along +Z", Assert.Throws<ArgumentException>(() => new CharacterRagdoll(model)).Message);
    }

    [Fact]
    public void AModelWithoutTheJointsIsRefused()
    {
        var error = Assert.Throws<ArgumentException>(() => new CharacterRagdoll(SkinnedModelAssetTests.LoadColumn()));
        Assert.Contains("no Hips joint", error.Message);
    }

    [Fact]
    public void FallingAllocatesNothingPerStep()
    {
        using var world = CreateWorld();
        var scene = new GameScene();
        var (character, ragdoll) = Create(scene, 1.78f, 1f);
        scene.Initialize(new RecordingViewportRenderer());
        using var rig = new RagdollRig(world, 1);
        ragdoll.Activate(rig, character, default);
        for (var i = 0; i < 10; i++)
            Show();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
            Show();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Show()
        {
            rig.StepReflexes(Step);
            ragdoll.Apply(rig, character);
            character.Commit();
        }
    }
}
