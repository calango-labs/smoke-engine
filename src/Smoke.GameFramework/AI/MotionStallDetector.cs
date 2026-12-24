using System.Numerics;

namespace Smoke.AI;

/// <summary>Detects sustained lack of progress in the requested direction.</summary>
public struct MotionStallDetector
{
    private float _stalledSeconds;

    public bool Observe(Vector2 requested, Vector2 actual, float deltaSeconds,
        float minimumRequestSquared, float minimumProgressRatio, float timeoutSeconds)
    {
        var requestLengthSquared = requested.LengthSquared();
        if (requestLengthSquared < minimumRequestSquared || Vector2.Dot(actual, requested) >= requestLengthSquared * minimumProgressRatio)
        {
            _stalledSeconds = 0f;
            return false;
        }

        _stalledSeconds += deltaSeconds;
        if (_stalledSeconds < timeoutSeconds)
            return false;

        _stalledSeconds = 0f;
        return true;
    }
}
