namespace Smoke.GameFramework.Input;

/// <summary>Combines time-limited haptic requests for a two-motor controller.</summary>
public struct VibrationPulse
{
    public float Left { get; private set; }
    public float Right { get; private set; }
    public float RemainingSeconds { get; private set; }

    public void Trigger(float leftMotor, float rightMotor, float durationSeconds)
    {
        if (!float.IsFinite(durationSeconds) || durationSeconds <= 0f)
            return;

        var left = float.IsFinite(leftMotor) ? Math.Clamp(leftMotor, 0f, 1f) : 0f;
        var right = float.IsFinite(rightMotor) ? Math.Clamp(rightMotor, 0f, 1f) : 0f;
        if (left <= 0f && right <= 0f)
            return;

        if (durationSeconds >= RemainingSeconds)
        {
            Left = left;
            Right = right;
            RemainingSeconds = durationSeconds;
        }
        else
        {
            Left = MathF.Max(Left, left);
            Right = MathF.Max(Right, right);
        }
    }

    public void Step(float renderDeltaSeconds)
    {
        if (!float.IsFinite(renderDeltaSeconds) || renderDeltaSeconds <= 0f)
            return;

        if (RemainingSeconds > 0f)
        {
            RemainingSeconds = MathF.Max(0f, RemainingSeconds - renderDeltaSeconds);
            if (RemainingSeconds == 0f)
            {
                Left = 0f;
                Right = 0f;
            }
        }
    }
}
