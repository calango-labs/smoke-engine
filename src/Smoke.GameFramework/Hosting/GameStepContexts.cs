using Smoke.Graphics.Abstractions;
using System.Numerics;

namespace Smoke.Hosting;

/// <summary>Timing slice passed to <see cref="GameSubsystem.OnFixedUpdate"/> for one deterministic simulation step.</summary>
public readonly record struct FixedStepContext(
    double StepSeconds,
    double TotalSimulationTimeSeconds,
    ulong SimulationTick,
    int StepIndexInFrame,
    int TotalStepsInFrame)
{
    public float StepSecondsF => (float)StepSeconds;
}

/// <summary>Timing slice passed to <see cref="GameSubsystem.OnUpdate"/> and <see cref="GameSubsystem.OnLateUpdate"/>.</summary>
public readonly record struct FrameStepContext(
    double RenderDeltaSeconds,
    double SimulationDeltaSeconds,
    double InterpolationAlpha,
    double TotalRenderTimeSeconds,
    double TotalSimulationTimeSeconds,
    ulong FrameIndex,
    ulong SimulationTick,
    int FixedStepsExecuted,
    bool IsSimulationPaused)
{
    public float RenderDeltaSecondsF => (float)RenderDeltaSeconds;
    public float SimulationDeltaSecondsF => (float)SimulationDeltaSeconds;
    public float InterpolationAlphaF => (float)InterpolationAlpha;
}

/// <summary>Per-frame rendering slice passed to <see cref="IRenderSubsystem.OnRender"/> via <see cref="GameHost.RenderFrame"/>.</summary>
public readonly record struct RenderStepContext(
    IViewportRenderer Renderer,
    Vector3 CameraEye,
    float RenderDeltaSeconds,
    float InterpolationAlpha,
    bool IsSimulationPaused,
    float CameraSubmersionMeters = 0f,
    uint DrawableWidth = 0,
    uint DrawableHeight = 0);
