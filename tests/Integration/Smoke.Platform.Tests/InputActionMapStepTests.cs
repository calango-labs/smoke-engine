using Xunit;

namespace Smoke.Platform.Tests;

public sealed class InputActionMapStepTests
{
    private enum TestAction : byte
    {
        Flashlight
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void APressIsActedOnExactlyOnceWhateverTheStepsPerFrame(int stepsPerFrame)
    {
        var actions = new InputActionMap<TestAction>();
        actions.BindDefaults(TestAction.Flashlight, InputBinding.FromKey(KeyCode.G));
        var acted = 0;
        actions.Process(new InputEvent(InputEventKind.Key, (int)KeyCode.G, IsDown: true));

        // Frames that run no step (a display faster than the step rate) keep the press until a step runs.
        var frames = stepsPerFrame == 0 ? 3 : 4;
        for (var frame = 0; frame < frames; frame++)
            acted += RunFrame(actions, stepsPerFrame);
        Assert.Equal(stepsPerFrame == 0 ? 0 : 1, acted);
        if (stepsPerFrame == 0)
        {
            Assert.True(actions.WasPressed(TestAction.Flashlight));
            acted += RunFrame(actions, 1);
        }

        Assert.Equal(1, acted);
        Assert.False(actions.WasPressed(TestAction.Flashlight));
    }

    /// <summary>Runs one frame the way a fixed-step game does and returns how many of its steps saw the press.</summary>
    private static int RunFrame(InputActionMap<TestAction> actions, int steps)
    {
        var seen = 0;
        for (var step = 0; step < steps; step++)
        {
            if (actions.WasPressed(TestAction.Flashlight))
                seen++;
            actions.EndStep();
        }
        actions.EndFrame(steps);
        return seen;
    }
}
