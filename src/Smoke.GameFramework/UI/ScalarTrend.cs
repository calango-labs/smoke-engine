namespace Smoke.UI;

/// <summary>Smoothed rate of change per minute from simulation samples.</summary>
public struct ScalarTrend
{
    private bool _hasPrevious;
    private float _previous;
    private float _rate;

    public bool Sample(float value, float deltaSeconds, float smoothingSeconds)
    {
        var updated = _hasPrevious && !(deltaSeconds <= 0f);
        if (updated)
        {
            var toPerMinute = 60f / deltaSeconds;
            var blend = 1f - MathF.Exp(-deltaSeconds / smoothingSeconds);
            _rate += ((value - _previous) * toPerMinute - _rate) * blend;
        }

        _previous = value;
        _hasPrevious = true;
        return updated;
    }

    public readonly sbyte Level(float low, float medium, float high)
    {
        var magnitude = MathF.Abs(_rate);
        var level = magnitude >= high ? 3 : magnitude >= medium ? 2 : magnitude >= low ? 1 : 0;
        return (sbyte)(_rate < 0f ? -level : level);
    }
}
