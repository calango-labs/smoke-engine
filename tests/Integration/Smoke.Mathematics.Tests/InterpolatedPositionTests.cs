using Smoke.Core;
using System.Numerics;
using Xunit;

namespace Smoke.Mathematics.Tests;

/// <summary>Presentation blending between the last two fixed-step positions of a body.</summary>
public sealed class InterpolatedPositionTests
{
    private const float MaxStep = 1f;

    [Fact]
    public void BlendsBetweenTheLastTwoStepsByAlpha()
    {
        var view = new InterpolatedPosition(Vector3.Zero);
        view.Advance(new Vector3(0.1f, 0f, 0f));

        Assert.Equal(Vector3.Zero, view.Sample(view.Current, 0.0, MaxStep));
        Assert.Equal(new Vector3(0.05f, 0f, 0f), view.Sample(view.Current, 0.5, MaxStep));
        Assert.Equal(new Vector3(0.1f, 0f, 0f), view.Sample(view.Current, 1.0, MaxStep));
    }

    [Fact]
    public void FramesWithoutAStepStillAdvanceTheDrawnPosition()
    {
        // 120 FPS against a 60 Hz simulation: one frame steps, the next does not, and alpha carries the motion.
        var view = new InterpolatedPosition(Vector3.Zero);
        view.Advance(new Vector3(0.1f, 0f, 0f));
        var stepFrame = view.Sample(view.Current, 0.0, MaxStep);
        var emptyFrame = view.Sample(view.Current, 0.5, MaxStep);

        Assert.True(emptyFrame.X > stepFrame.X);
    }

    [Fact]
    public void UsesOnlyTheLastStepWhenAFrameRunsSeveral()
    {
        var view = new InterpolatedPosition(Vector3.Zero);
        view.Advance(new Vector3(0.1f, 0f, 0f));
        view.Advance(new Vector3(0.2f, 0f, 0f));

        Assert.Equal(new Vector3(0.1f, 0f, 0f), view.Previous);
        Assert.Equal(0.15f, view.Sample(view.Current, 0.5, MaxStep).X, 5);
    }

    [Fact]
    public void SnapsWhenTheBodyMovedOutsideTheSteps()
    {
        var view = new InterpolatedPosition(Vector3.Zero);
        view.Advance(new Vector3(0.1f, 0f, 0f));
        var teleported = new Vector3(500f, 2f, 300f);

        Assert.Equal(teleported, view.Sample(teleported, 0.5, MaxStep));
        Assert.Equal(teleported, view.Previous);
        Assert.Equal(teleported, view.Sample(teleported, 0.5, MaxStep));
    }

    [Fact]
    public void SnapsWhenASingleStepJumpsFartherThanTheLimit()
    {
        var view = new InterpolatedPosition(Vector3.Zero);
        var fellAndTeleported = new Vector3(0f, 40f, 0f);
        view.Advance(fellAndTeleported);

        Assert.Equal(fellAndTeleported, view.Sample(fellAndTeleported, 0.25, MaxStep));
    }

    [Theory]
    [InlineData(-1.0)]
    [InlineData(2.0)]
    [InlineData(double.NaN)]
    public void KeepsTheBlendBetweenTheRecordedSteps(double alpha)
    {
        var view = new InterpolatedPosition(Vector3.Zero);
        view.Advance(new Vector3(0.1f, 0f, 0f));
        var drawn = view.Sample(view.Current, alpha, MaxStep);

        Assert.InRange(drawn.X, 0f, 0.1f);
    }
}
