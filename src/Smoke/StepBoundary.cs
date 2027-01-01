using Smoke.Hosting;

namespace Smoke;

/// <summary>Runs before every other subsystem, so changes in fixed updates are blended and changes in frame updates are not.</summary>
internal sealed class StepBoundary(Game game) : GameSubsystem
{
    public override int ExecutionOrder => int.MinValue;

    protected override void OnFixedUpdate(in FixedStepContext step) => game.BeginStep();

    protected override void OnUpdate(in FrameStepContext frame)
    {
        // The clock drops its partial step on a pause, so the current state becomes the start of the next one.
        if (frame.IsSimulationPaused)
            game.BeginStep();
        game.EndSteps(frame.IsSimulationPaused || frame.FixedStepsExecuted > 0);
    }
}
