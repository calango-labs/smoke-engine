using System.Numerics;

namespace Smoke.Core;

/// <summary>
/// Position and orientation of one simulated body after its last two fixed steps, blended for presentation with
/// <see cref="SimulationFrameStep.InterpolationAlpha"/>: <see cref="Vector3.Lerp"/> for the position and
/// <see cref="Quaternion.Slerp"/> for the orientation. Like <see cref="InterpolatedPosition"/>, it only feeds drawing;
/// gameplay keeps reading the simulated pose.
/// </summary>
public struct InterpolatedPose
{
    private Vector3 _previousPosition;
    private Vector3 _currentPosition;
    private Quaternion _previousOrientation;
    private Quaternion _currentOrientation;

    public InterpolatedPose(Vector3 position, Quaternion orientation)
    {
        _previousPosition = position;
        _currentPosition = position;
        _previousOrientation = orientation;
        _currentOrientation = orientation;
    }

    public readonly Vector3 CurrentPosition => _currentPosition;
    public readonly Quaternion CurrentOrientation => _currentOrientation;

    /// <summary>Records the authoritative pose after one fixed step. Call once per step, after it ran.</summary>
    public void Advance(Vector3 position, Quaternion orientation)
    {
        _previousPosition = _currentPosition;
        _currentPosition = position;
        _previousOrientation = _currentOrientation;
        _currentOrientation = orientation;
    }

    /// <summary>Discards the history so the next sample shows this pose without blending.</summary>
    public void Snap(Vector3 position, Quaternion orientation)
    {
        _previousPosition = position;
        _currentPosition = position;
        _previousOrientation = orientation;
        _currentOrientation = orientation;
    }

    /// <summary>
    /// Returns the pose to draw this frame. A pose that differs from the last recorded step moved outside the fixed
    /// steps and snaps; so does a step that travels farther than <paramref name="maxStepDistance"/>.
    /// </summary>
    public (Vector3 Position, Quaternion Orientation) Sample(
        Vector3 position, Quaternion orientation, double alpha, float maxStepDistance)
    {
        if (position != _currentPosition || orientation != _currentOrientation ||
            Vector3.DistanceSquared(_previousPosition, _currentPosition) > maxStepDistance * maxStepDistance)
        {
            Snap(position, orientation);
            return (position, orientation);
        }

        var t = double.IsFinite(alpha) ? (float)Math.Clamp(alpha, 0.0, 1.0) : 1f;
        return (Vector3.Lerp(_previousPosition, _currentPosition, t),
            Quaternion.Normalize(Quaternion.Slerp(_previousOrientation, _currentOrientation, t)));
    }
}
