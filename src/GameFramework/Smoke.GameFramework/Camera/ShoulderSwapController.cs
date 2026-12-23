using Smoke.Extensions;

namespace Smoke.GameFramework.Camera;

/// <summary>
/// Smoothly blends the third-person over-shoulder camera offset between right (+1) and left (-1) shoulders.
/// Default-initialized instances start on the right shoulder (+1).
/// </summary>
public struct ShoulderSwapController
{
    private bool _leftShoulder;
    private float _offsetFromRight;

    public readonly bool IsLeftShoulder => _leftShoulder;
    public readonly float TargetSide => _leftShoulder ? -1f : 1f;
    public readonly float CurrentSide => 1f - _offsetFromRight;

    /// <summary>Toggles between right and left shoulder targets.</summary>
    public void Toggle() => _leftShoulder = !_leftShoulder;

    /// <summary>Resets immediately to the default right shoulder (+1).</summary>
    public void Reset()
    {
        _leftShoulder = false;
        _offsetFromRight = 0f;
    }

    /// <summary>Advances the smooth shoulder blend and returns the current signed offset (-1..+1).</summary>
    public float Step(float deltaSeconds, float sharpness = 12f)
    {
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(deltaSeconds);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(sharpness);

        var targetOffset = _leftShoulder ? 2f : 0f;
        if (deltaSeconds > 0f)
        {
            var alpha = 1f - MathF.Exp(-sharpness * deltaSeconds);
            _offsetFromRight += (targetOffset - _offsetFromRight) * alpha;
            if (MathF.Abs(targetOffset - _offsetFromRight) < 0.002f)
                _offsetFromRight = targetOffset;
        }

        return CurrentSide;
    }
}
