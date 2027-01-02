using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Smoke.Graphics.Abstractions;

/// <summary>3D debug line vertex with world position and packed sRGB color.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct DebugLineVertex(Vector3 Position, UIColorRgba Color);

/// <summary>
/// Fixed-capacity, zero-allocation 3D wireframe debug draw buffer supporting both depth-tested
/// world lines and always-on-top X-ray overlay lines.
/// </summary>
public sealed class DebugDrawList
{
    private static readonly UIColorRgba AxisColorX = new(225, 64, 64);
    private static readonly UIColorRgba AxisColorY = new(72, 215, 96);
    private static readonly UIColorRgba AxisColorZ = new(64, 144, 240);

    private readonly DebugLineVertex[] _depthTestedVertices;
    private readonly DebugLineVertex[] _overlayVertices;
    private int _depthTestedLineCount;
    private int _overlayLineCount;

    /// <summary>Creates a debug draw list with pre-allocated depth-tested and overlay line capacities.</summary>
    public DebugDrawList(int maxDepthTestedLines = 4096, int maxOverlayLines = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDepthTestedLines);
        ArgumentOutOfRangeException.ThrowIfNegative(maxOverlayLines);

        _depthTestedVertices = maxDepthTestedLines == 0 ? [] : new DebugLineVertex[maxDepthTestedLines * 2];
        _overlayVertices = maxOverlayLines == 0 ? [] : new DebugLineVertex[maxOverlayLines * 2];
        MaxDepthTestedLines = maxDepthTestedLines;
        MaxOverlayLines = maxOverlayLines;
    }

    /// <summary>Maximum number of depth-tested lines that fit without dropping.</summary>
    public int MaxDepthTestedLines { get; }

    /// <summary>Maximum number of overlay (X-ray) lines that fit without dropping.</summary>
    public int MaxOverlayLines { get; }

    /// <summary>Number of depth-tested line segments recorded since the last <see cref="Clear"/>.</summary>
    public int DepthTestedLineCount => _depthTestedLineCount;

    /// <summary>Number of overlay line segments recorded since the last <see cref="Clear"/>.</summary>
    public int OverlayLineCount => _overlayLineCount;

    /// <summary>Number of line segments that did not fit since the last <see cref="Clear"/>.</summary>
    public int DroppedLineCount { get; private set; }

    /// <summary>Active depth-tested line-list vertices (2 per segment).</summary>
    public ReadOnlySpan<DebugLineVertex> DepthTestedVertices =>
        _depthTestedVertices.AsSpan(0, _depthTestedLineCount * 2);

    /// <summary>Active overlay line-list vertices (2 per segment).</summary>
    public ReadOnlySpan<DebugLineVertex> OverlayVertices =>
        _overlayVertices.AsSpan(0, _overlayLineCount * 2);

    /// <summary>Clears all recorded segments in O(1) without allocating.</summary>
    public void Clear()
    {
        _depthTestedLineCount = 0;
        _overlayLineCount = 0;
        DroppedLineCount = 0;
    }

    /// <summary>Appends a single 3D line segment, returning <c>false</c> when the target buffer is full.</summary>
    public bool AddLine(Vector3 start, Vector3 end, UIColorRgba color, bool depthTested = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(start);
        ArgumentOutOfRangeException.ThrowIfNotFinite(end);

        if (depthTested)
        {
            if (_depthTestedLineCount >= MaxDepthTestedLines)
            {
                DroppedLineCount++;
                return false;
            }

            var offset = _depthTestedLineCount * 2;
            _depthTestedVertices[offset] = new DebugLineVertex(start, color);
            _depthTestedVertices[offset + 1] = new DebugLineVertex(end, color);
            _depthTestedLineCount++;
            return true;
        }

        if (_overlayLineCount >= MaxOverlayLines)
        {
            DroppedLineCount++;
            return false;
        }

        var overlayOffset = _overlayLineCount * 2;
        _overlayVertices[overlayOffset] = new DebugLineVertex(start, color);
        _overlayVertices[overlayOffset + 1] = new DebugLineVertex(end, color);
        _overlayLineCount++;
        return true;
    }

    /// <summary>Appends the 12 wireframe edges of an axis-aligned bounding box.</summary>
    public void AddBox(BoundingBox3 bounds, UIColorRgba color, bool depthTested = true)
    {
        var min = bounds.Min;
        var max = bounds.Max;

        var c000 = new Vector3(min.X, min.Y, min.Z);
        var c100 = new Vector3(max.X, min.Y, min.Z);
        var c110 = new Vector3(max.X, max.Y, min.Z);
        var c010 = new Vector3(min.X, max.Y, min.Z);
        var c001 = new Vector3(min.X, min.Y, max.Z);
        var c101 = new Vector3(max.X, min.Y, max.Z);
        var c111 = new Vector3(max.X, max.Y, max.Z);
        var c011 = new Vector3(min.X, max.Y, max.Z);

        AddBoxCorners(c000, c100, c110, c010, c001, c101, c111, c011, color, depthTested);
    }

    /// <summary>Appends the 12 wireframe edges of an oriented bounding box.</summary>
    public void AddOrientedBox(
        Vector3 center,
        Vector3 halfExtents,
        Quaternion rotation,
        UIColorRgba color,
        bool depthTested = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(center);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(halfExtents);
        ArgumentOutOfRangeException.ThrowIfNotFinite(rotation);

        var q = Quaternion.Normalize(rotation);
        var ax = Vector3.Transform(Vector3.UnitX * halfExtents.X, q);
        var ay = Vector3.Transform(Vector3.UnitY * halfExtents.Y, q);
        var az = Vector3.Transform(Vector3.UnitZ * halfExtents.Z, q);

        var c000 = center - ax - ay - az;
        var c100 = center + ax - ay - az;
        var c110 = center + ax + ay - az;
        var c010 = center - ax + ay - az;
        var c001 = center - ax - ay + az;
        var c101 = center + ax - ay + az;
        var c111 = center + ax + ay + az;
        var c011 = center - ax + ay + az;

        AddBoxCorners(c000, c100, c110, c010, c001, c101, c111, c011, color, depthTested);
    }

    /// <summary>Appends 3 orthogonal great circles approximating a wireframe sphere.</summary>
    public void AddWireSphere(
        Vector3 center,
        float radius,
        UIColorRgba color,
        int segments = 16,
        bool depthTested = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(center);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radius);
        ArgumentOutOfRangeException.ThrowIfLessThan(segments, 3);

        AddCircle(center, Vector3.UnitX * radius, Vector3.UnitY * radius, color, segments, depthTested);
        AddCircle(center, Vector3.UnitX * radius, Vector3.UnitZ * radius, color, segments, depthTested);
        AddCircle(center, Vector3.UnitY * radius, Vector3.UnitZ * radius, color, segments, depthTested);
    }

    /// <summary>Appends a wireframe capsule between <paramref name="bottom"/> and <paramref name="top"/> hemisphere centers.</summary>
    public void AddCapsule(
        Vector3 bottom,
        Vector3 top,
        float radius,
        UIColorRgba color,
        int segments = 12,
        bool depthTested = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(bottom);
        ArgumentOutOfRangeException.ThrowIfNotFinite(top);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(radius);
        ArgumentOutOfRangeException.ThrowIfLessThan(segments, 4);

        var delta = top - bottom;
        var axis = delta.LengthSquared() > 1e-8f ? Vector3.Normalize(delta) : Vector3.UnitY;
        BuildOrthonormalBasis(axis, out var tangent, out var bitangent);

        var tR = tangent * radius;
        var bR = bitangent * radius;
        var aR = axis * radius;

        AddCircle(bottom, tR, bR, color, segments, depthTested);
        AddCircle(top, tR, bR, color, segments, depthTested);

        AddLine(bottom + tR, top + tR, color, depthTested);
        AddLine(bottom - tR, top - tR, color, depthTested);
        AddLine(bottom + bR, top + bR, color, depthTested);
        AddLine(bottom - bR, top - bR, color, depthTested);

        var halfSegments = Math.Max(4, segments / 2);
        AddSemiCircle(top, tR, aR, color, halfSegments, depthTested);
        AddSemiCircle(top, bR, aR, color, halfSegments, depthTested);
        AddSemiCircle(bottom, tR, -aR, color, halfSegments, depthTested);
        AddSemiCircle(bottom, bR, -aR, color, halfSegments, depthTested);
    }

    /// <summary>Appends a wireframe cone from <paramref name="apex"/> along <paramref name="direction"/>.</summary>
    public void AddCone(
        Vector3 apex,
        Vector3 direction,
        float length,
        float halfAngleRadians,
        UIColorRgba color,
        int segments = 12,
        bool depthTested = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(apex);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonZero(direction);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(length);
        ArgumentOutOfRangeException.ThrowIfNotInRange(halfAngleRadians, 1e-4f, MathF.PI * 0.499f);
        ArgumentOutOfRangeException.ThrowIfLessThan(segments, 4);

        var forward = Vector3.Normalize(direction);
        BuildOrthonormalBasis(forward, out var right, out var up);

        var baseCenter = apex + forward * length;
        var baseRadius = length * MathF.Tan(halfAngleRadians);
        var rVec = right * baseRadius;
        var uVec = up * baseRadius;

        AddCircle(baseCenter, rVec, uVec, color, segments, depthTested);
        AddLine(apex, baseCenter + rVec, color, depthTested);
        AddLine(apex, baseCenter - rVec, color, depthTested);
        AddLine(apex, baseCenter + uVec, color, depthTested);
        AddLine(apex, baseCenter - uVec, color, depthTested);
    }

    /// <summary>Appends a directional arrow with a 4-fin head.</summary>
    public void AddArrow(
        Vector3 start,
        Vector3 end,
        UIColorRgba color,
        float headLength = 0.25f,
        bool depthTested = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(start);
        ArgumentOutOfRangeException.ThrowIfNotFinite(end);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(headLength);

        var delta = end - start;
        var length = delta.Length();
        if (length <= 1e-6f)
            return;

        AddLine(start, end, color, depthTested);

        var forward = delta / length;
        BuildOrthonormalBasis(forward, out var right, out var up);
        var finLen = MathF.Min(headLength, length * 0.5f);
        var finWidth = finLen * 0.4f;
        var headBase = end - forward * finLen;

        AddLine(end, headBase + right * finWidth, color, depthTested);
        AddLine(end, headBase - right * finWidth, color, depthTested);
        AddLine(end, headBase + up * finWidth, color, depthTested);
        AddLine(end, headBase - up * finWidth, color, depthTested);
    }

    /// <summary>Appends RGB coordinate axes at <paramref name="origin"/> oriented by <paramref name="rotation"/>.</summary>
    public void AddAxes(Vector3 origin, Quaternion rotation, float length = 1f, bool depthTested = true)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(origin);
        ArgumentOutOfRangeException.ThrowIfNotFinite(rotation);
        ArgumentOutOfRangeException.ThrowIfNotFiniteNonNegative(length);

        var q = Quaternion.Normalize(rotation);
        AddLine(origin, origin + Vector3.Transform(Vector3.UnitX * length, q), AxisColorX, depthTested);
        AddLine(origin, origin + Vector3.Transform(Vector3.UnitY * length, q), AxisColorY, depthTested);
        AddLine(origin, origin + Vector3.Transform(Vector3.UnitZ * length, q), AxisColorZ, depthTested);
    }

    private void AddBoxCorners(
        Vector3 c000, Vector3 c100, Vector3 c110, Vector3 c010,
        Vector3 c001, Vector3 c101, Vector3 c111, Vector3 c011,
        UIColorRgba color,
        bool depthTested)
    {
        AddLine(c000, c100, color, depthTested);
        AddLine(c100, c110, color, depthTested);
        AddLine(c110, c010, color, depthTested);
        AddLine(c010, c000, color, depthTested);

        AddLine(c001, c101, color, depthTested);
        AddLine(c101, c111, color, depthTested);
        AddLine(c111, c011, color, depthTested);
        AddLine(c011, c001, color, depthTested);

        AddLine(c000, c001, color, depthTested);
        AddLine(c100, c101, color, depthTested);
        AddLine(c110, c111, color, depthTested);
        AddLine(c010, c011, color, depthTested);
    }

    private void AddCircle(
        Vector3 center,
        Vector3 axisU,
        Vector3 axisV,
        UIColorRgba color,
        int segments,
        bool depthTested)
    {
        var step = MathF.Tau / segments;
        var prev = center + axisU;
        for (var i = 1; i <= segments; i++)
        {
            var angle = i * step;
            var (sin, cos) = MathF.SinCos(angle);
            var next = center + axisU * cos + axisV * sin;
            AddLine(prev, next, color, depthTested);
            prev = next;
        }
    }

    private void AddSemiCircle(
        Vector3 center,
        Vector3 axisU,
        Vector3 poleAxis,
        UIColorRgba color,
        int segments,
        bool depthTested)
    {
        var step = MathF.PI / segments;
        var prev = center + axisU;
        for (var i = 1; i <= segments; i++)
        {
            var angle = i * step;
            var (sin, cos) = MathF.SinCos(angle);
            var next = center + axisU * cos + poleAxis * sin;
            AddLine(prev, next, color, depthTested);
            prev = next;
        }
    }

    private static void BuildOrthonormalBasis(Vector3 normal, out Vector3 tangent, out Vector3 bitangent)
    {
        var reference = MathF.Abs(normal.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
        tangent = Vector3.Normalize(Vector3.Cross(reference, normal));
        bitangent = Vector3.Cross(normal, tangent);
    }
}
