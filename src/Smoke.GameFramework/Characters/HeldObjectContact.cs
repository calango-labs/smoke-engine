using Smoke.Extensions;
using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Characters;

/// <summary>Independent per-actor contact state. The caller supplies a stable attachment key and rates per second.</summary>
public struct HeldObjectContact
{
    private int? _attachment;
    public float SupportWeight { get; private set; }

    public void Reset() => this = default;

    public float Update(int attachment, bool useSupport, bool blend, float elapsed, float acquireRate, float releaseRate)
    {
        if (_attachment != attachment || !blend)
        {
            _attachment = attachment;
            SupportWeight = useSupport ? 1f : 0f;
        }
        else
        {
            SupportWeight = Advance(SupportWeight, useSupport, elapsed, acquireRate, releaseRate);
        }
        return SupportWeight;
    }

    public static float Advance(float weight, bool useSupport, float elapsed, float acquireRate, float releaseRate)
    {
        if (!float.IsFinite(elapsed) || elapsed < 0f) throw new ArgumentOutOfRangeException(nameof(elapsed));
        if (!float.IsFinite(acquireRate) || acquireRate < 0f) throw new ArgumentOutOfRangeException(nameof(acquireRate));
        if (!float.IsFinite(releaseRate) || releaseRate < 0f) throw new ArgumentOutOfRangeException(nameof(releaseRate));
        ArgumentOutOfRangeException.ThrowIfNotNormalized(weight);
        return Math.Clamp(weight + elapsed * (useSupport ? acquireRate : -releaseRate), 0f, 1f);
    }

    /// <summary>Place the local anchor at the primary hand. Assumes rigid or uniformly scaled frames.</summary>
    public static Transform3 Place(in Transform3 localAnchor, in Transform3 hand) =>
        InvertRigid(localAnchor).CombineWithParent(hand);

    private static Transform3 InvertRigid(in Transform3 t)
    {
        var invScale = new Vector3(
            MathF.Abs(t.Scale.X) > 1e-6f ? 1f / t.Scale.X : 1f,
            MathF.Abs(t.Scale.Y) > 1e-6f ? 1f / t.Scale.Y : 1f,
            MathF.Abs(t.Scale.Z) > 1e-6f ? 1f / t.Scale.Z : 1f);
        var invRotation = Quaternion.Inverse(t.Orientation);
        var invPosition = Vector3.Transform(-t.Position, invRotation) * invScale;
        return new Transform3(invPosition, invRotation, invScale);
    }
}
