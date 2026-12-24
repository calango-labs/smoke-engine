using Smoke.Core;
using Xunit;

namespace Smoke.Mathematics.Tests;

/// <summary>A real-time driver: 120 steps per second, at most eight per frame, and a primed first step.</summary>
public sealed class FixedStepClockTests
{
    private const int MaxStepsPerFrame = 8;

    private static FixedStepClock CreateClock() => new(1.0 / 120.0, MaxStepsPerFrame, primeFirstStep: true);

    [Fact]
    public void FirstFrameRunsOneStepWhateverTheElapsedTime()
    {
        Assert.Equal(1, CreateClock().TakeSteps(0d));
        Assert.Equal(1, CreateClock().TakeSteps(5d));
    }

    [Fact]
    public void ADisplayAtSixtyHertzRunsTwoStepsEachFrame()
    {
        var clock = CreateClock();
        clock.TakeSteps(0d);
        for (var frame = 0; frame < 120; frame++)
            Assert.Equal(2, clock.TakeSteps(1d / 60d));
    }

    [Fact]
    public void ADisplayAtSeventyFiveHertzRunsOneOrTwoStepsAndOneHundredTwentyPerSecond()
    {
        var clock = CreateClock();
        clock.TakeSteps(0d);
        var total = 0;
        for (var frame = 0; frame < 75; frame++)
        {
            var steps = clock.TakeSteps(1d / 75d);
            Assert.InRange(steps, 1, 2);
            total += steps;
        }
        Assert.InRange(total, 119, 121);
    }

    [Fact]
    public void ADisplayAtOneHundredTwentyHertzRunsOneStepEachFrame()
    {
        var clock = CreateClock();
        clock.TakeSteps(0d);
        var total = 0;
        for (var frame = 0; frame < 120; frame++)
            total += clock.TakeSteps(1d / 120d);
        Assert.InRange(total, 119, 120);
    }

    [Fact]
    public void ADisplayAtTwoHundredFortyHertzAlternatesNoneAndOne()
    {
        var clock = CreateClock();
        clock.TakeSteps(0d);
        var total = 0;
        var idle = 0;
        for (var frame = 0; frame < 240; frame++)
        {
            var steps = clock.TakeSteps(1d / 240d);
            Assert.InRange(steps, 0, 1);
            total += steps;
            if (steps == 0)
                idle++;
        }
        Assert.InRange(total, 119, 121);
        Assert.InRange(idle, 119, 121);
    }

    [Fact]
    public void ADisplayAtOneHundredFortyFourHertzStillRunsOneHundredTwentyStepsPerSecond()
    {
        var clock = CreateClock();
        clock.TakeSteps(0d);
        var total = 0;
        for (var frame = 0; frame < 144; frame++)
            total += clock.TakeSteps(1d / 144d);
        Assert.InRange(total, 119, 121);
    }

    [Fact]
    public void AHitchIsCappedAndTheExcessDropped()
    {
        var clock = CreateClock();
        clock.TakeSteps(0d);
        Assert.Equal(MaxStepsPerFrame, clock.TakeSteps(1d));
        // The dropped time does not come back: the next ordinary frame runs its own two steps.
        Assert.Equal(2, clock.TakeSteps(1d / 60d));
    }

    [Fact]
    public void PausingDoesNotAccumulateTime()
    {
        var clock = CreateClock();
        clock.TakeSteps(0d);
        clock.TakeSteps(1d / 60d);

        clock.Reset();

        // Resuming runs one step to pose the scene, then continues at the normal rate with no fast-forward.
        Assert.Equal(1, clock.TakeSteps(30d));
        Assert.Equal(2, clock.TakeSteps(1d / 60d));
        Assert.Equal(2, clock.TakeSteps(1d / 60d));
    }

    [Fact]
    public void PausingDiscardsTheCarriedRemainder()
    {
        var clock = CreateClock();
        clock.TakeSteps(0d);
        // Three quarters of a step carry over, which a following 0.25-step frame would complete.
        Assert.Equal(0, clock.TakeSteps(0.75d / 120d));

        clock.Reset();
        clock.TakeSteps(0d);

        Assert.Equal(0, clock.TakeSteps(0.25d / 120d));
    }

    [Fact]
    public void WithoutPrimingTheFirstCallRunsNoExtraStep()
    {
        Assert.Equal(0, new FixedStepClock(1.0 / 120.0, MaxStepsPerFrame).TakeSteps(0d));
        Assert.Equal(0, new FixedStepClock(1.0 / 120.0, MaxStepsPerFrame).TakeSteps(active: true));
    }

    [Fact]
    public void PrimingAlsoAppliesToTheWallClockOverload()
    {
        var clock = CreateClock();
        Assert.Equal(1, clock.TakeSteps(active: true));
        clock.TakeSteps(active: false);
        Assert.Equal(1, clock.TakeSteps(active: true));
    }
}
