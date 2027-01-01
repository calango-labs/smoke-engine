using Smoke.Core;
using Smoke.Input;
using Xunit;

namespace Smoke.GameFramework.Tests;

public sealed class BufferedPressTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void CatchUpTicksConsumeOnePressOnlyOnce(int ticks)
    {
        var clock = new FixedStepClock(1d / 60);
        var press = new BufferedPress();
        press.Capture(true);
        Assert.Equal(0, clock.TakeSteps(0d));
        press.Capture(false);

        int steps = clock.TakeSteps(ticks / 60d);
        Assert.Equal(ticks, steps);
        int distance = 0;
        for (int i = 0; i < steps; i++)
            if (press.Consume())
                distance += 3;

        Assert.Equal(3, distance);
        Assert.False(press.Consume());
        press.Capture(true);
        Assert.True(press.Consume());
    }
}
