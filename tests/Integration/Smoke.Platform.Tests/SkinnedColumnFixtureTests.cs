using Smoke.Animation;
using Smoke.Platform.Tests.VisualTesting;
using System.Numerics;
using Xunit;

namespace Smoke.Platform.Tests;

public sealed class SkinnedColumnFixtureTests
{
    private static readonly SkinnedColumnFixture Fixture = SkinnedColumnFixture.Create();

    [Fact]
    public void ImportsJointsParentsInverseBindsAndSocket()
    {
        var skeleton = Fixture.Skeleton;
        Assert.Equal(SkinnedColumnFixture.PaletteJointNames, skeleton.Names.ToArray());
        Assert.Equal([2, -1, 1], skeleton.Parents.ToArray());
        float[] heights = [1.4f, 0f, 0.7f];
        for (var joint = 0; joint < 3; joint++)
        {
            // Every joint origin maps to zero, and the armature rotation is part of the bind.
            AssertNear(Vector3.Zero, Vector3.Transform(new Vector3(0f, heights[joint], 0f), skeleton.InverseBindMatrices[joint]));
            AssertNear(Vector3.UnitZ, Vector3.TransformNormal(Vector3.UnitY, skeleton.InverseBindMatrices[joint]));
        }
        foreach (var matrix in Fixture.RestPalette())
            for (var row = 0; row < 4; row++)
                for (var column = 0; column < 4; column++)
                    Assert.Equal(Matrix4x4.Identity[row, column], matrix[row, column], 1e-5f);

        Assert.True(Fixture.Socket.IsPresent);
        Assert.Equal(0, Fixture.Socket.ParentJointIndex);
        AssertNear(new Vector3(0f, SkinnedColumnFixture.Height, 0f), Fixture.Socket.BindModelTransform.Position);
    }

    [Fact]
    public void ImportsNormalizedRigidAndBlendedWeights()
    {
        var weights = Fixture.Mesh.Weights.Span;
        var vertices = Fixture.Mesh.Mesh.Vertices.Span;
        Assert.Equal(3, Fixture.Mesh.JointCount);
        Assert.Equal(3, Fixture.Mesh.Mesh.Primitives.Length);
        int rigid = 0, blended = 0;
        for (var i = 0; i < weights.Length; i++)
        {
            var w = weights[i];
            Assert.Equal(1f, w.Weight0 + w.Weight1 + w.Weight2 + w.Weight3, 1e-5f);
            var largest = MathF.Max(w.Weight0, MathF.Max(w.Weight1, w.Weight2));
            if (largest > 0.9999f)
                rigid++;
            else
                blended++;
            if (vertices[i].Y < 0.45f)
                Assert.Equal(1f, w.Weight0);
        }
        Assert.True(rigid > 50 && blended > 50, $"rigid={rigid} blended={blended}");
    }

    [Fact]
    public void ImportsInPlaceClipsWithLargeBends()
    {
        Assert.Equal(SkinnedColumnFixture.ClipSpecs.Length, Fixture.Scene.Animations.Length);
        var local = new JointTransform[3];
        var model = new Matrix4x4[3];
        foreach (var (name, duration) in SkinnedColumnFixture.ClipSpecs)
        {
            var clip = Fixture.Clip(name);
            Assert.Equal(duration, clip.Duration, 1e-5f);
            Assert.Equal(3, clip.Tracks.Length);
            var reach = 0f;
            for (var step = 0; step < 16; step++)
            {
                SkeletonPose.CopyRestPose(Fixture.Skeleton, local);
                clip.Sample(duration * step / 16f, local);
                SkeletonPose.ComputeModelTransforms(Fixture.Skeleton, local, model);
                AssertNear(Vector3.Zero, model[1].Translation);
                reach = MathF.Max(reach, MathF.Abs(Fixture.Socket.EvaluateModelMatrix(model).Translation.X));
            }
            Assert.True(reach > (name == "Idle" ? 0.15f : 0.8f), $"{name} moves the socket {reach:F2} m sideways");
        }
    }

    [Fact]
    public void AimLeavesTheBindPoseBox()
    {
        Assert.True(Fixture.AnimatedMax.X > SkinnedColumnFixture.BindMax.X + 1f);
        var skinned = Fixture.SkinOnCpu(Fixture.SamplePalette("Aim", 0.25f));
        var farthest = 0f;
        foreach (ref readonly var vertex in skinned.Vertices.Span)
            farthest = MathF.Max(farthest, vertex.X);
        Assert.InRange(farthest, 1.3f, 1.6f);
    }

    private static void AssertNear(Vector3 expected, Vector3 actual) =>
        Assert.True(Vector3.Distance(expected, actual) < 1e-4f, $"Expected {expected}, got {actual}");
}
