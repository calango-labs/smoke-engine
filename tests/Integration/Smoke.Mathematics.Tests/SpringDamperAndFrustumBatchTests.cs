using Smoke.Extensions;
using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class SpringDamperAndFrustumBatchTests
{
    [Theory]
    [InlineData(0.3f)]
    [InlineData(1f)]
    [InlineData(2f)]
    public void VectorOverloadsMatchIndependentScalarSteps(float dampingRatio)
    {
        var p = new Vector3(1, 2, -3);
        var v = new Vector3(-2, 0, 4);
        var target = new Vector3(5, -3, 0);
        var p2 = new Vector2(p.X, p.Y);
        var v2 = new Vector2(v.X, v.Y);
        SpringDamper.Step(ref p2, ref v2, new Vector2(target.X, target.Y), 100, 20 * dampingRatio, 0.02f);
        SpringDamper.StepDampingRatio(ref p, ref v, target, 10, dampingRatio, 0.02f);
        for (int i = 0; i < 3; i++)
        {
            float x = new Vector3(1, 2, -3)[i], speed = new Vector3(-2, 0, 4)[i];
            SpringDamper.StepDampingRatio(ref x, ref speed, target[i], 10, dampingRatio, 0.02f);
            Assert.Equal(x, p[i], 5);
            Assert.Equal(speed, v[i], 5);
            if (i < 2)
            {
                Assert.Equal(x, p2[i], 5);
                Assert.Equal(speed, v2[i], 5);
            }
        }
        SpringDamper.StepCriticallyDamped(ref p, ref v, target, 0, 0.02f);
        Assert.Equal(target, p);
        Assert.Equal(Vector3.Zero, v);
    }

    [Theory]
    [InlineData(200f, 10f)]  // underdamped (zeta < 1)
    [InlineData(100f, 20f)]  // critically damped (zeta == 1)
    [InlineData(100f, 35f)]  // overdamped (zeta > 1)
    public void SpringDamperIsStepSizeInvariantAcrossAllRegimes(float stiffness, float damping)
    {
        var singlePos = 1.5f;
        var singleVel = -2.25f;
        SpringDamper.Step(ref singlePos, ref singleVel, target: 0f, stiffness, damping, dt: 0.1f);

        var multiPos = 1.5f;
        var multiVel = -2.25f;
        for (var i = 0; i < 10; i++)
            SpringDamper.Step(ref multiPos, ref multiVel, target: 0f, stiffness, damping, dt: 0.01f);

        Assert.InRange(MathF.Abs(singlePos - multiPos), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(singleVel - multiVel), 0f, 1e-3f);
    }

    [Fact]
    public void SpringDamperRemainsUnconditionallyStableOnLargeTimeStep()
    {
        var pos = new Vector3(0.4f, -0.8f, 1.2f);
        var vel = new Vector3(12f, -15f, 8f);
        SpringDamper.Step(ref pos, ref vel, Vector3.Zero, stiffness: 5000f, damping: 140f, dt: 2.5f);

        Assert.True(pos.IsAllFinite);
        Assert.True(vel.IsAllFinite);
        Assert.True(pos.Length() < 1e-3f, $"Expected convergence to zero, got {pos}");
        Assert.True(vel.Length() < 1e-2f, $"Expected velocity decay, got {vel}");
    }

    [Fact]
    public void SpringDamperAngleTakesShortestArcAcrossPiWrap()
    {
        var angle = 3.05f; // just below +pi
        var angularVelocity = 0f;
        var target = -3.05f; // just above -pi (0.183 rad away across wrap)

        for (var i = 0; i < 60; i++)
            SpringDamper.StepAngleCriticallyDamped(ref angle, ref angularVelocity, target, smoothTimeSeconds: 0.25f, dt: 1f / 60f);

        var finalError = MathF.Atan2(MathF.Sin(target - angle), MathF.Cos(target - angle));
        Assert.InRange(MathF.Abs(finalError), 0f, 0.02f);
        Assert.True(angle > 3.0f, $"Expected shortest-arc wrap past +pi, got angle {angle}");
    }

    [Fact]
    public void ViewFrustumIntersectsSpheresMatchesScalarAcrossSimdAndTailLanes()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(0f, 2f, 10f), Vector3.Zero, Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.5f, 100f);
        var frustum = new ViewFrustum(view * proj);

        const int count = 37; // intentionally not a multiple of SIMD width
        var cx = new float[count];
        var cy = new float[count];
        var cz = new float[count];
        var r = new float[count];
        var batchVisible = new byte[count];

        for (var i = 0; i < count; i++)
        {
            cx[i] = (i - count / 2) * 3.5f;
            cy[i] = ((i % 5) - 2) * 4f;
            cz[i] = -((i % 9) * 14f) + 18f;
            r[i] = 0.5f + (i % 4) * 0.75f;
        }

        var batchCount = frustum.IntersectsSpheres(cx, cy, cz, r, batchVisible);
        var scalarCount = 0;

        for (var i = 0; i < count; i++)
        {
            var expected = frustum.Intersects(new Vector3(cx[i], cy[i], cz[i]), r[i]) ? (byte)1 : (byte)0;
            Assert.Equal(expected, batchVisible[i]);
            scalarCount += expected;
        }

        Assert.Equal(scalarCount, batchCount);
        Assert.InRange(batchCount, 1, count - 1);
    }

    [Fact]
    public void ViewFrustumIntersectsAxisAlignedBoxesMatchesScalarAcrossSimdAndTailLanes()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(4f, 6f, 16f), new Vector3(0f, 0f, -10f), Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.25f, 120f);
        var frustum = new ViewFrustum(view * proj);

        const int count = 65; // exercises both SIMD loops and scalar tail
        var cx = new float[count];
        var cy = new float[count];
        var cz = new float[count];
        var ex = new float[count];
        var ey = new float[count];
        var ez = new float[count];
        var batchVisible = new byte[count];

        for (var i = 0; i < count; i++)
        {
            cx[i] = ((i % 13) - 6) * 8f;
            cy[i] = ((i % 7) - 3) * 5f;
            cz[i] = 25f - i * 2.4f;
            ex[i] = 0.6f + (i % 3) * 0.8f;
            ey[i] = 0.8f + (i % 4) * 0.5f;
            ez[i] = 0.7f + (i % 5) * 0.4f;
        }

        var batchCount = frustum.IntersectsAxisAlignedBoxes(cx, cy, cz, ex, ey, ez, batchVisible);
        var scalarCount = 0;

        for (var i = 0; i < count; i++)
        {
            var center = new Vector3(cx[i], cy[i], cz[i]);
            var extent = new Vector3(ex[i], ey[i], ez[i]);
            var box = new BoundingBox3(center - extent, center + extent);
            var expected = frustum.Intersects(in box, Transform3.Identity) ? (byte)1 : (byte)0;
            Assert.Equal(expected, batchVisible[i]);
            scalarCount += expected;
        }

        Assert.Equal(scalarCount, batchCount);
        Assert.InRange(batchCount, 1, count - 1);
    }
}
