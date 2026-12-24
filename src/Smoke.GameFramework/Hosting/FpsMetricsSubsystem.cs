namespace Smoke.Hosting;

/// <summary>
/// Tracks smoothed FPS and frame time in milliseconds as a reusable <see cref="GameSubsystem"/>.
/// </summary>
public sealed partial class FpsMetricsSubsystem : GameSubsystem
{
    private float _accumSeconds;
    private int _accumFrames;

    public override int ExecutionOrder => -200;
    public int DisplayedFps { get; private set; }
    public float DisplayedFrameMs { get; private set; }

    protected override void OnUpdate(in FrameStepContext frame)
    {
        var dt = frame.RenderDeltaSecondsF;
        _accumSeconds += dt;
        _accumFrames++;
        if (_accumSeconds >= 0.25f)
        {
            DisplayedFps = (int)MathF.Round(_accumFrames / _accumSeconds);
            DisplayedFrameMs = (_accumSeconds / _accumFrames) * 1000f;
            _accumSeconds = 0f;
            _accumFrames = 0;
        }
    }
}
