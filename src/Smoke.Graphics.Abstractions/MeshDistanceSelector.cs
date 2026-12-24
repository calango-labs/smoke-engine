using Smoke.Extensions;
using System.Numerics;

namespace Smoke.Graphics.Abstractions;

/// <summary>Switches several poses together around one anchor, independently of per-model LOD.</summary>
public sealed class MeshDistanceSelector
{
    private readonly MeshDistanceRange _far;
    private readonly Vector3 _origin;

    public MeshDistanceSelector(Vector3 origin, float switchMeters, bool isProxy)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(origin);
        ArgumentOutOfRangeException.ThrowIfNotFinitePositive(switchMeters);
        _far = new MeshDistanceRange(switchMeters);
        _origin = origin;
        IsProxy = isProxy;
    }

    public bool IsProxy { get; }

    public bool Contains(Vector3 eye) => _far.Contains(eye, _origin) == IsProxy;
}
