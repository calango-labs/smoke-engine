using Smoke.Mathematics;
using System.Numerics;

namespace Smoke.Combat;

/// <summary>
/// Second-order spring-damper driving procedural kickback and muzzle recovery without weapon-specific animations.
/// </summary>
public struct ProceduralRecoilSpring
{
    public float LinearStiffness;
    public float LinearDamping;
    public float AngularStiffness;
    public float AngularDamping;

    public Vector3 LinearOffset { get; private set; }
    public Vector3 LinearVelocity { get; private set; }
    public Vector3 AngularOffsetRadians { get; private set; }
    public Vector3 AngularVelocityRadians { get; private set; }

    public void ApplyImpulse(Vector3 linearKick, Vector3 angularKickRadians)
    {
        LinearVelocity += linearKick;
        AngularVelocityRadians += angularKickRadians;
    }

    public void Step(float simulationDeltaSeconds)
    {
        if (!float.IsFinite(simulationDeltaSeconds) || simulationDeltaSeconds <= 0f)
            return;

        // Exact analytical damped harmonic oscillator: unconditionally stable for any positive dt.
        var linearOffset = LinearOffset;
        var linearVelocity = LinearVelocity;
        SpringDamper.Step(ref linearOffset, ref linearVelocity, Vector3.Zero, LinearStiffness, LinearDamping, simulationDeltaSeconds);
        LinearOffset = linearOffset;
        LinearVelocity = linearVelocity;

        var angularOffset = AngularOffsetRadians;
        var angularVelocity = AngularVelocityRadians;
        SpringDamper.Step(ref angularOffset, ref angularVelocity, Vector3.Zero, AngularStiffness, AngularDamping, simulationDeltaSeconds);
        AngularOffsetRadians = angularOffset;
        AngularVelocityRadians = angularVelocity;
    }

    public void Reset()
    {
        LinearOffset = Vector3.Zero;
        LinearVelocity = Vector3.Zero;
        AngularOffsetRadians = Vector3.Zero;
        AngularVelocityRadians = Vector3.Zero;
    }

    public readonly Transform3 ToLocalTransform() => new(
        LinearOffset,
        Quaternion.CreateFromYawPitchRoll(AngularOffsetRadians.Y, AngularOffsetRadians.X, AngularOffsetRadians.Z),
        Vector3.One);

    /// <summary>
    /// Evaluates organic two-band aim sway (low-frequency breathing + high-frequency fatigue/trauma tremor)
    /// in radians <c>(yawOffset, pitchOffset)</c> using coherent <see cref="Noise2D.Fbm"/>. Zero allocations.
    /// </summary>
    public static Vector2 EvaluateAimSwayRadians(
        float timeSeconds,
        float stamina01,
        float armTraumaSeverity01 = 0f,
        bool isAiming = true,
        float breathSwayMultiplier = 1f,
        float fatigueAttenuation01 = 0f)
    {
        if (!float.IsFinite(timeSeconds))
            return Vector2.Zero;

        var fatigue = 1f - Math.Clamp(stamina01, 0f, 1f);
        var trauma = Math.Clamp(armTraumaSeverity01, 0f, 1f);
        var stanceScale = isAiming ? 1f : 0.45f;
        var breathScale = Math.Clamp(breathSwayMultiplier, 0f, 2f);
        var atten = Math.Clamp(fatigueAttenuation01, 0f, 1f);
        var effectiveFatigue = fatigue * (1f - atten * 0.75f);
        var effectiveTrauma = trauma * (1f - atten * 0.5f);

        // Slow respiratory drift (~0.35 Hz) + higher-frequency muscular tremor driven by fatigue & arm trauma.
        var breathYaw = Noise2D.Fbm(timeSeconds * 0.35f, 0.71f, seed: 941, octaves: 2);
        var breathPitch = Noise2D.Fbm(timeSeconds * 0.42f, 2.13f, seed: 953, octaves: 2);
        var tremorYaw = Noise2D.Sample(timeSeconds * 3.6f, 4.37f, seed: 967);
        var tremorPitch = Noise2D.Sample(timeSeconds * 4.1f, 6.19f, seed: 977);

        var breathAmp = (0.0045f + 0.0085f * effectiveFatigue) * stanceScale * breathScale;
        var tremorAmp = (0.003f * effectiveFatigue + 0.016f * effectiveTrauma) * stanceScale;

        return new Vector2(
            breathYaw * breathAmp + tremorYaw * tremorAmp,
            breathPitch * breathAmp * 1.25f + tremorPitch * tremorAmp);
    }
}
