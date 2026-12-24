using Smoke.Extensions;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Smoke.Characters;

/// <summary>Capsule collider used to deflect secondary cloth/strap bones away from body limbs.</summary>
public readonly record struct SecondaryBoneCapsule(Vector3 PointA, Vector3 PointB, float Radius);

/// <summary>
/// Allocation-free Verlet particle chain for secondary garment hems, backpack straps, and antennas.
/// </summary>
public sealed class SecondaryBoneChain
{
    public const int MaxNodes = 9;

    [InlineArray(MaxNodes)]
    private struct NodeVectorBuffer { private Vector3 _first; }

    private readonly int _nodeCount;
    private readonly float _segmentLength;
    private readonly float _damping;
    private readonly float _gravityScale;
    private NodeVectorBuffer _current;
    private NodeVectorBuffer _previous;
    private bool _initialized;

    public SecondaryBoneChain(int nodeCount, float segmentLengthMeters, float damping = 0.92f, float gravityScale = 1f)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(nodeCount, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(nodeCount, MaxNodes);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(segmentLengthMeters);
        _nodeCount = nodeCount;
        _segmentLength = segmentLengthMeters;
        _damping = Math.Clamp(damping, 0.5f, 0.999f);
        _gravityScale = gravityScale;
    }

    public int NodeCount => _nodeCount;

    public ReadOnlySpan<Vector3> Positions => ((ReadOnlySpan<Vector3>)_current)[.._nodeCount];

    public void Reset(Vector3 rootWorldPosition, Vector3 restDirectionWorld)
    {
        var dir = restDirectionWorld.LengthSquared() > 1e-6f ? Vector3.Normalize(restDirectionWorld) : -Vector3.UnitY;
        for (var i = 0; i < _nodeCount; i++)
        {
            var pos = rootWorldPosition + dir * (_segmentLength * i);
            _current[i] = pos;
            _previous[i] = pos;
        }
        _initialized = true;
    }

    public void Step(Vector3 rootWorldPosition, Vector3 restDirectionWorld, Vector3 externalAccel, float deltaSeconds,
        ReadOnlySpan<SecondaryBoneCapsule> colliders = default)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f)
            return;
        if (!_initialized)
            Reset(rootWorldPosition, restDirectionWorld);

        var accel = new Vector3(0f, -9.81f * _gravityScale, 0f) + externalAccel;
        var dtSq = deltaSeconds * deltaSeconds;
        _current[0] = rootWorldPosition;
        _previous[0] = rootWorldPosition;

        for (var i = 1; i < _nodeCount; i++)
        {
            var cur = _current[i];
            var vel = (cur - _previous[i]) * _damping;
            _previous[i] = cur;
            _current[i] = cur + vel + accel * dtSq;
        }

        const int ConstraintIterations = 3;
        for (var iter = 0; iter < ConstraintIterations; iter++)
        {
            _current[0] = rootWorldPosition;
            for (var i = 1; i < _nodeCount; i++)
            {
                var prev = _current[i - 1];
                var delta = _current[i] - prev;
                var lenSq = delta.LengthSquared();
                if (lenSq > 1e-8f)
                {
                    var len = MathF.Sqrt(lenSq);
                    _current[i] = prev + delta * (_segmentLength / len);
                }
                else
                {
                    _current[i] = prev - Vector3.UnitY * _segmentLength;
                }

                for (var c = 0; c < colliders.Length; c++)
                    PushOutOfCapsule(ref _current[i], in colliders[c]);
            }
        }
    }

    private static void PushOutOfCapsule(ref Vector3 point, in SecondaryBoneCapsule capsule)
    {
        var ab = capsule.PointB - capsule.PointA;
        var abLenSq = ab.LengthSquared();
        var t = abLenSq > 1e-8f ? Math.Clamp(Vector3.Dot(point - capsule.PointA, ab) / abLenSq, 0f, 1f) : 0f;
        var closest = capsule.PointA + ab * t;
        var diff = point - closest;
        var distSq = diff.LengthSquared();
        var minRadius = capsule.Radius;
        if (distSq < minRadius * minRadius)
        {
            var normal = distSq > 1e-8f ? diff / MathF.Sqrt(distSq) : Vector3.UnitY;
            point = closest + normal * minRadius;
        }
    }
}
