using System.Numerics;

namespace Smoke.Core;

/// <summary>
/// Keeps the positions of one simulated body after its last two fixed steps and blends them for presentation with
/// <see cref="SimulationFrameStep.InterpolationAlpha"/>. The simulation stays authoritative: callers read the blended
/// value only to draw, never to decide gameplay. The presented position trails the simulation by at most one step.
/// </summary>
public struct InterpolatedPosition
{
    private Vector3 _previous;
    private Vector3 _current;

    public InterpolatedPosition(Vector3 position)
    {
        _previous = position;
        _current = position;
    }

    public readonly Vector3 Previous => _previous;
    public readonly Vector3 Current => _current;

    /// <summary>Records the authoritative position after one fixed step. Call once per step, after it ran.</summary>
    public void Advance(Vector3 stepped)
    {
        _previous = _current;
        _current = stepped;
    }

    /// <summary>Discards the history so the next sample shows <paramref name="position"/> without blending.</summary>
    public void Snap(Vector3 position)
    {
        _previous = position;
        _current = position;
    }

    /// <summary>
    /// Returns the position to draw this frame. When <paramref name="authoritative"/> differs from the last recorded
    /// step, the body moved outside the fixed steps (teleport, load, harness) and the history snaps to it. A step
    /// longer than <paramref name="maxStepDistance"/> is treated the same way, so a teleport inside a step never
    /// renders as a sweep across the world.
    /// </summary>
    public Vector3 Sample(Vector3 authoritative, double alpha, float maxStepDistance)
    {
        if (authoritative != _current || Vector3.DistanceSquared(_previous, _current) > maxStepDistance * maxStepDistance)
        {
            Snap(authoritative);
            return authoritative;
        }

        var t = double.IsFinite(alpha) ? (float)Math.Clamp(alpha, 0.0, 1.0) : 1f;
        return Vector3.Lerp(_previous, _current, t);
    }
}
