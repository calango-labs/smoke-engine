using System.Numerics;

namespace Smoke.Platform;

/// <summary>
/// Zero-allocation 2D analog stick/axis stepper that converts sustained deflection into discrete grid/menu steps
/// with an initial edge and a configurable repeat interval.
/// Uses UI-grid Y-down convention for <c>stepY</c>: positive stick Y (+1 up) yields <c>stepY = -1</c>.
/// </summary>
public struct AnalogAxisStepper
{
    public const float DefaultStepThreshold = 0.55f;
    public const float DefaultResetThreshold = 0.30f;
    public const float DefaultRepeatIntervalSeconds = 0.22f;

    private float _repeatTimer;
    private sbyte _lastX;
    private sbyte _lastY;

    public void Reset()
    {
        _repeatTimer = 0f;
        _lastX = 0;
        _lastY = 0;
    }

    public void Step(
        Vector2 axis,
        float deltaSeconds,
        out int stepX,
        out int stepY,
        float stepThreshold = DefaultStepThreshold,
        float resetThreshold = DefaultResetThreshold,
        float repeatIntervalSeconds = DefaultRepeatIntervalSeconds)
    {
        stepX = 0;
        stepY = 0;

        var absX = MathF.Abs(axis.X);
        var absY = MathF.Abs(axis.Y);
        if (MathF.Max(absX, absY) < resetThreshold)
        {
            Reset();
            return;
        }

        sbyte dirX = 0;
        sbyte dirY = 0;
        if (absX >= stepThreshold && absX >= absY)
            dirX = axis.X > 0f ? (sbyte)1 : (sbyte)-1;
        else if (absY >= stepThreshold)
            dirY = axis.Y > 0f ? (sbyte)-1 : (sbyte)1;

        if (dirX == 0 && dirY == 0)
            return;

        if (dirX != _lastX || dirY != _lastY)
        {
            _lastX = dirX;
            _lastY = dirY;
            _repeatTimer = repeatIntervalSeconds;
            stepX = dirX;
            stepY = dirY;
            return;
        }

        if (float.IsFinite(deltaSeconds) && deltaSeconds > 0f)
        {
            _repeatTimer -= deltaSeconds;
            if (_repeatTimer <= 0f)
            {
                _repeatTimer += repeatIntervalSeconds;
                stepX = dirX;
                stepY = dirY;
            }
        }
    }
}

/// <summary>
/// Zero-allocation Schmitt-trigger hysteresis latch for converting an analog axis/trigger into clean digital press edges.
/// </summary>
public struct AnalogTriggerLatch
{
    public const float DefaultPressThreshold = 0.35f;
    public const float DefaultReleaseThreshold = 0.20f;

    public bool IsDown { get; private set; }

    public void Reset() => IsDown = false;

    public bool Update(
        float value,
        float pressThreshold = DefaultPressThreshold,
        float releaseThreshold = DefaultReleaseThreshold)
    {
        if (!float.IsFinite(value))
            value = 0f;

        if (!IsDown && value >= pressThreshold)
        {
            IsDown = true;
            return true;
        }

        if (IsDown && value <= releaseThreshold)
        {
            IsDown = false;
        }

        return false;
    }
}
