using Smoke.Extensions;
using System.Numerics;

namespace Smoke.GameFramework.Input;

/// <summary>Response curve preset shaping analog stick deflection into gameplay input.</summary>
public enum AnalogCurvePreset : byte
{
    Linear = 0,
    Precision = 1,
    Aggressive = 2,
    SCurve = 3,
    Custom = 4
}

/// <summary>
/// Configurable analog stick response curve supporting inner/outer deadzones, exponential/S-curve shaping,
/// and sensitivity scaling with zero heap allocations.
/// </summary>
public readonly record struct AnalogResponseCurve
{
    public AnalogResponseCurve(
        float innerDeadzone,
        float outerDeadzone,
        float exponent,
        float sensitivityScale,
        AnalogCurvePreset preset = AnalogCurvePreset.Custom)
    {
        ArgumentOutOfRangeException.ThrowIfNotInRange(innerDeadzone, 0f, 0.9f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(outerDeadzone, 0f, 0.9f);
        if (innerDeadzone + outerDeadzone >= 0.98f)
            throw new ArgumentOutOfRangeException(nameof(outerDeadzone), "Combined deadzones must leave a positive active range.");
        ArgumentOutOfRangeException.ThrowIfNotInRange(exponent, 0.2f, 5f);
        ArgumentOutOfRangeException.ThrowIfNotInRange(sensitivityScale, 0.05f, 4f);

        InnerDeadzone = innerDeadzone;
        OuterDeadzone = outerDeadzone;
        Exponent = exponent;
        SensitivityScale = sensitivityScale;
        Preset = preset;
    }

    public float InnerDeadzone { get; }
    public float OuterDeadzone { get; }
    public float Exponent { get; }
    public float SensitivityScale { get; }
    public AnalogCurvePreset Preset { get; }

    public static AnalogResponseCurve Linear => new(0f, 0f, 1f, 1f, AnalogCurvePreset.Linear);
    public static AnalogResponseCurve Precision => new(0.10f, 0.05f, 2.2f, 1f, AnalogCurvePreset.Precision);
    public static AnalogResponseCurve Aggressive => new(0.08f, 0.05f, 1.35f, 1.15f, AnalogCurvePreset.Aggressive);
    public static AnalogResponseCurve SCurve => new(0.10f, 0.05f, 1.6f, 1f, AnalogCurvePreset.SCurve);

    public float EvaluateScalar(float raw)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(raw);

        var abs = MathF.Min(1f, MathF.Abs(raw));
        if (abs <= InnerDeadzone)
            return 0f;

        var activeSpan = 1f - InnerDeadzone - OuterDeadzone;
        var t = Math.Clamp((abs - InnerDeadzone) / activeSpan, 0f, 1f);
        var curved = Preset == AnalogCurvePreset.SCurve
            ? float.Lerp(t * t * (3f - 2f * t), MathF.Pow(t, Exponent), 0.5f)
            : MathF.Pow(t, Exponent);
        return MathF.CopySign(curved * SensitivityScale, raw);
    }

    public Vector2 EvaluateVector2(Vector2 raw)
    {
        ArgumentOutOfRangeException.ThrowIfNotFinite(raw);

        var len = raw.Length();
        if (len <= InnerDeadzone || len < 1e-6f)
            return Vector2.Zero;

        var magnitude = EvaluateScalar(MathF.Min(1f, len));
        return (raw / len) * magnitude;
    }
}
