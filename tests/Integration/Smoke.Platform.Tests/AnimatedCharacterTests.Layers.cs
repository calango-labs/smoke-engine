using Smoke.Animation;
using Smoke.Characters;
using Smoke.Hosting;
using Smoke.Platform.Tests.VisualTesting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed partial class AnimatedCharacterTests
{
    private static LocomotionBlend Toward(string clip) =>
        new(Model.Skeleton, [new(Model.GetClip("Idle"), 0f), new(Model.GetClip(clip), 1.5f)], 1.5f, 0f);

    private static CharacterAnimationSet CreateDirectionalSet(params ReadOnlySpan<CharacterAction> actions) =>
        new(Model, new DirectionalLocomotion(Toward("Walk"), Toward("Walk"), Toward("Run"), Toward("Aim")), actions: actions);

    [Theory]
    [InlineData(0f, 1f, "Walk")]
    [InlineData(0f, -1f, "Walk")]
    [InlineData(1f, 0f, "Run")]
    [InlineData(-1f, 0f, "Aim")]
    public void TheDirectionOfTravelIsRelativeToTheFacing(float left, float forward, string clip)
    {
        var character = new AnimatedCharacter(new GameScene(), CreateDirectionalSet());
        var speed = 1.5f / Model.GetClip(clip).Duration;
        foreach (var yaw in (ReadOnlySpan<float>)[0f, 1.9f, -2.7f])
        {
            character.Restart(default, Vector3.UnitZ);
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
            var state = Grounded() with { Velocity = Vector3.Transform(new Vector3(left, 0f, forward) * speed, turn) };
            for (var i = 0; i < 9; i++)
                character.Advance(Step, state, Vector3.Transform(Vector3.UnitZ, turn));
            AssertPose(Sample(clip, 9 * Step), character.LocalPose);
        }
    }

    [Fact]
    public void PlantedFeetFollowTheGroundInEveryDirection()
    {
        // One joint that moves over the ground for the whole cycle, in clips of different speed and length.
        var skeleton = new Skeleton(["Foot"], [-1], [JointTransform.Identity], [Matrix4x4.Identity]);
        var idle = Slide("Idle", default, 1f);
        var locomotion = new DirectionalLocomotion(Blend(new(0f, 1f), 1.5f, 1f), Blend(new(0f, -1f), 1f, 1.2f), Blend(new(1f, 0f), 1f, 0.8f), Blend(new(-1f, 0f), 0.9f, 0.9f));
        var workspace = new LocomotionWorkspace(1);
        var pose = new JointTransform[1];
        for (var angle = 0; angle < 360; angle += 15)
        {
            var (sine, cosine) = MathF.SinCos(float.DegreesToRadians(angle));
            foreach (var speed in (ReadOnlySpan<float>)[1.5f, 1.8f])
            {
                var velocity = new Vector2(sine, cosine) * speed;
                var state = default(DirectionalLocomotionState);
                locomotion.Advance(ref state, velocity, 0.01f);
                locomotion.EvaluateLocalPose(in state, pose, workspace);
                var before = pose[0].Translation;
                locomotion.Advance(ref state, velocity, 0.01f);
                locomotion.EvaluateLocalPose(in state, pose, workspace);
                var ground = (pose[0].Translation - before) / 0.01f;
                var slide = Vector2.Distance(new(ground.X, ground.Z), -velocity);
                Assert.True(slide < 0.01f * speed, $"{angle} degrees at {speed} m/s slides at {slide:F2} m/s");
            }
        }

        LocomotionBlend Blend(Vector2 direction, float stride, float duration) =>
            new(skeleton, [new(idle, 0f), new(Slide("Move", direction * stride, duration), stride)], 4f, 0f);

        static AnimationClip Slide(string name, Vector2 stride, float duration) =>
            new(name, 1, [new(0, AnimationPath.Translation, AnimationInterpolation.Linear, [0f, duration],
                [new(stride.X / 2f, 0f, stride.Y / 2f, 0f), new(-stride.X / 2f, 0f, -stride.Y / 2f, 0f)])]);
    }

    [Fact]
    public void DirectionsNeedTheSameIdleAndSkeleton()
    {
        var walk = Toward("Walk");
        Assert.Throws<ArgumentException>(() => new DirectionalLocomotion(walk, walk, walk, new(Model.Skeleton, [new(Model.GetClip("Run"), 1f)], 1f, 0f)));
        Assert.Throws<ArgumentException>(() => new DirectionalLocomotion(walk, walk, walk, CreateLocomotion(SkinnedModelAssetTests.LoadColumn())));
        Assert.Throws<ArgumentNullException>(() => new CharacterAnimationSet(Model, (DirectionalLocomotion)null!));
    }

    [Fact]
    public void StrafingAimingAndBeingHitShowTogether()
    {
        var middle = new BoneMask([0f, 0f, 1f]);
        var tip = new BoneMask([1f, 0f, 0f]);
        var character = new AnimatedCharacter(new GameScene(), CreateDirectionalSet());
        var aim = character.AddLayer(middle, fade: 0.1f);
        var hit = character.AddLayer(tip, fade: 0f, overAction: true, isAdditive: true);
        var strafe = Grounded() with { Velocity = new(1.5f / Model.GetClip("Run").Duration, 0f, 0f) };
        aim.Loop(Model.GetClip("Aim"));
        hit.Play(Model.GetClip("Walk"));
        character.Advance(0.05f, strafe, Vector3.UnitZ);

        var legs = Sample("Run", 0.05f);
        Assert.Equal(legs[Root], character.LocalPose[Root]);
        // The aim is half way in.
        Assert.True(Angle(PoseBlend.Lerp(legs[Mid], Sample("Aim", 0.05f)[Mid], 0.5f), character.LocalPose[Mid]) < 2e-3f);
        // The hit adds what its clip moved since its first frame.
        var flinch = Quaternion.Inverse(Sample("Walk", 0f)[Tip].Rotation) * Sample("Walk", 0.05f)[Tip].Rotation;
        Assert.True(Angle(legs[Tip], character.LocalPose[Tip]) > 0.01f);
        Assert.True(Angle(legs[Tip] with { Rotation = legs[Tip].Rotation * flinch }, character.LocalPose[Tip]) < 2e-3f);

        for (var i = 0; i < 90; i++)
            character.Advance(Step, strafe, Vector3.UnitZ);
        Assert.Null(hit.Clip);
        Assert.True(aim.IsPlaying);
        Assert.True(Angle(Sample("Run", (0.05f + 90 * Step) % 0.6f)[Tip], character.LocalPose[Tip]) < 2e-2f);
    }

    [Fact]
    public void LayersAreDrawnUnderOrOverTheAction()
    {
        var character = new AnimatedCharacter(new GameScene(), CreateSet(null, new CharacterAction(Model.GetClip("Walk"), 0f, 0f)));
        var under = character.AddLayer(fade: 0f);
        var over = character.AddLayer(new BoneMask([1f, 0f, 0f]), fade: 0f, overAction: true);
        character.Animator.PlayAction(0);
        under.Loop(Model.GetClip("Aim"));
        over.Loop(Model.GetClip("Run"));
        character.Advance(0.1f, Grounded(), Vector3.UnitZ);
        var walk = Sample("Walk", 0.1f);
        AssertPose([Sample("Run", 0.1f)[Tip], walk[Root], walk[Mid]], character.LocalPose);
        character.Animator.CancelAction();
        over.Stop();
        character.Advance(0.1f, Grounded(), Vector3.UnitZ);
        AssertPose(Sample("Aim", 0.2f), character.LocalPose);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoChangeOfALayerJumps(bool isAdditive)
    {
        var character = new AnimatedCharacter(new GameScene(), CreateSet());
        var layer = character.AddLayer(fade: 0.2f, isAdditive: isAdditive);
        var previous = character.LocalPose.ToArray();
        var largest = 0f;
        for (var frame = 0; frame < 240; frame++)
        {
            switch (frame)
            {
                case 10: layer.Loop(Model.GetClip("Aim")); break;
                case 40: layer.Loop(Model.GetClip("Run")); break;
                case 46: layer.Play(Model.GetClip("Walk")); break;
                case 60: layer.Play(Model.GetClip("Aim")); break;
                case 120: layer.Loop(Model.GetClip("Aim")); break;
                case 140: layer.Weight = 0.3f; break;
                case 170: layer.Stop(); break;
                case 175: layer.Loop(Model.GetClip("Run")); break;
            }
            character.Advance(Step, Grounded(), Vector3.UnitZ);
            for (var joint = 0; joint < previous.Length; joint++)
                largest = MathF.Max(largest, Angle(previous[joint], character.LocalPose[joint]));
            character.LocalPose.CopyTo(previous);
        }
        // The clips differ by up to 90 degrees and turn by up to 0.13 rad in a step themselves.
        Assert.InRange(largest, 0.05f, 0.3f);
    }

    [Fact]
    public void AnActionFollowsTheSimulationToItsContact()
    {
        const int Contact = 42;
        const float ContactTime = 0.3f;
        var swing = Model.GetClip("Run");
        var character = new AnimatedCharacter(new GameScene(), CreateSet(null, new CharacterAction(swing, 0f, 0f,
            Markers: new AnimationMarker<int>[] { new(ContactTime / swing.Duration, Contact) })));
        var layer = character.AddLayer(fade: 0f);
        // The windup of the rules is longer than the one of the clip. Damage happens in its last step.
        const int windup = 30;
        character.Animator.PlayAction(0);
        layer.Play(swing);
        for (var step = 1; step <= windup; step++)
        {
            var time = ContactTime * step / windup;
            character.Animator.SeekAction(time);
            layer.Seek(time);
            character.Advance(Step, Grounded(), Vector3.UnitZ);
            Assert.Equal(step == windup ? [Contact] : [], character.Events.ToArray());
            Assert.Equal(time, layer.Time, 1e-5f);
        }
        AssertPose(Sample("Run", ContactTime), character.LocalPose);

        // Without a new time the follow-through plays on by itself.
        character.Advance(Step, Grounded(), Vector3.UnitZ);
        Assert.True(character.Events.IsEmpty);
        AssertPose(Sample("Run", ContactTime + Step), character.LocalPose);
        Assert.Equal(ContactTime + Step, layer.Time, 1e-5f);
        for (var i = 0; i < 60; i++)
            character.Advance(Step, Grounded(), Vector3.UnitZ);
        Assert.Equal(-1, character.Animator.ActionClip);
        Assert.Null(layer.Clip);
    }

    [Fact]
    public void LayersAndDirectionsAllocateNothingPerStep()
    {
        var scene = new GameScene();
        var character = new AnimatedCharacter(scene, CreateDirectionalSet(new CharacterAction(Model.GetClip("Walk"))));
        var aim = character.AddLayer(new BoneMask([0f, 0f, 1f]));
        var hit = character.AddLayer(fade: 0.05f, overAction: true, isAdditive: true);
        scene.Initialize(new RecordingViewportRenderer());
        var aimClip = Model.GetClip("Aim");
        var hitClip = Model.GetClip("Run");
        for (var i = 0; i < 300; i++)
            Run(i);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 3000; i++)
            Run(i);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Run(int step)
        {
            if (step % 70 == 0)
                hit.Play(hitClip);
            if (step % 130 == 0)
                character.Animator.PlayAction(0);
            if (step % 130 < 20)
                character.Animator.SeekAction(step % 130 * 0.01f);
            if (step % 200 < 150)
                aim.Loop(aimClip);
            else
                aim.Stop();
            var (sine, cosine) = MathF.SinCos(step * 0.05f);
            character.Advance(Step, Grounded() with { Velocity = new(sine * 2f, 0f, cosine * 2f) }, Vector3.UnitZ);
            character.Commit();
        }
    }
}
