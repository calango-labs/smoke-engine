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
    /// <summary>The constant step duration in seconds, in single precision.</summary>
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
    /// <summary>Time since the previous frame in seconds, after the clock's frame limit. It advances while the simulation is paused.</summary>
    public float RenderDeltaSecondsF => (float)RenderDeltaSeconds;
    /// <summary>The frame time given to the simulation in seconds. Zero while paused.</summary>
    public float SimulationDeltaSecondsF => (float)SimulationDeltaSeconds;
    /// <summary>Progress toward the next fixed step, from 0 to 1. Use it to blend the last two simulation states when rendering.</summary>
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
